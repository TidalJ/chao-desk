using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using ChaoDesk.Host.Desktop;
using ChaoDesk.Host.Health;
using Serilog;
using static ChaoDesk.Host.Desktop.NativeMethods;

namespace ChaoDesk.Host.Input;

/// <summary>
/// The app's end of the elevated input helper. While the helper is connected, <see cref="Active"/> is true: the app
/// lets go of its hotkeys and publishes them for the helper instead. The moment the helper goes quiet or away,
/// <see cref="Active"/> turns false so the app registers them itself again, and a new helper is started. Without the
/// scheduled task this does nothing.
/// Events are raised on a background thread.
/// </summary>
public sealed class InputHelperService : IDisposable
{
    /// <summary>The helper has not written for this long (it pings four times a second): treat it as gone.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(3);

    public event Action<string>? HotkeyPressed;
    public event Action? PanelGesture;
    public event Action<string, bool>? HotkeyRegistered;
    public event Action? ActiveChanged;

    private readonly RecoveryBudget _restarts = new(5, TimeSpan.FromMinutes(10));
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private InputConfig _config = new();
    private int _helperPid, _generation;
    private volatile bool _active;

    public bool Active => _active;
    public HelperTask.TaskState TaskState { get; private set; } = HelperTask.TaskState.Missing;

    /// <summary>Checks the task and, if it is set up, keeps a helper running until <see cref="Stop"/>.</summary>
    public void Start()
    {
        if (_cts != null) return;
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        SetActive(false);
    }

    /// <summary>Creates the scheduled task (one UAC prompt) and starts the helper. False if the user declined.</summary>
    public async Task<bool> SetUpAsync()
    {
        bool ok = await HelperTask.Input.SetUpAsync();
        Log.Information("Input helper setup {Result}", ok ? "succeeded" : "was declined or failed");
        if (!ok) return false;
        Stop();
        Start();
        return true;
    }

    public async Task<bool> RemoveAsync()
    {
        Stop();
        bool ok = await HelperTask.Input.RemoveAsync();
        TaskState = HelperTask.TaskState.Missing;
        ActiveChanged?.Invoke();
        return ok;
    }

    /// <summary>What the helper should listen for; written for the connected helper straight away.</summary>
    public void Publish(bool paused, bool edgeVolume, string panelMouse, Dictionary<string, string> hotkeys)
    {
        lock (_gate)
        {
            _config = new InputConfig { Paused = paused, EdgeVolume = edgeVolume, PanelMouse = panelMouse, Hotkeys = hotkeys };
            if (_helperPid != 0) WriteConfig();
        }
    }

    private void WriteConfig()
    {
        try { (_config with { HelperPid = _helperPid, Generation = ++_generation }).Write(InputConfig.DefaultPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "Could not write the input config"); }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TaskState = HelperTask.Input.Query();
            if (TaskState != HelperTask.TaskState.Ready)
            {
                if (TaskState == HelperTask.TaskState.WrongPath) Log.Warning("The input task starts another copy of Chao Desk; set it up again");
                ActiveChanged?.Invoke();
                return;
            }
            try { await ServeOnceAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or TimeoutException
                                           or UnauthorizedAccessException or OperationCanceledException)
            {
                Log.Warning("Input helper connection ended: {Message}", ex.Message);
            }
            finally
            {
                lock (_gate) _helperPid = 0;
                SetActive(false); // the app takes its hotkeys back at once
            }
            if (token.IsCancellationRequested) return;
            if (!_restarts.TryTake(DateTime.UtcNow))
            {
                Log.Error("The input helper keeps failing; hotkeys stay with the app until it restarts");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), token).ContinueWith(_ => { });
        }
    }

    /// <summary>One helper session: listen, start the task, verify the client, hand over, then read until it ends.</summary>
    private async Task ServeOnceAsync(CancellationToken token)
    {
        string name = InputProtocol.PipeName(Process.GetCurrentProcess().SessionId);
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 4096);
        var connect = pipe.WaitForConnectionAsync(token);
        if (!HelperTask.Input.Start()) throw new IOException("the input task could not be started");
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await connect.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ||
            !string.Equals(GetProcessPath(pid), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"unexpected input client (process {pid})");
        Log.Information("Input helper connected (process {Pid})", pid);

        using var reader = new BinaryReader(pipe, Encoding.UTF8);
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(token);
        silence.CancelAfter(Silence);
        // A helper that hangs is as good as gone: closing the pipe ends the blocked read below.
        await using var _ = silence.Token.Register(() => pipe.Dispose());

        await Task.Run(() =>
        {
            if (reader.ReadByte() != InputProtocol.Hello || reader.ReadInt32() != InputProtocol.Version)
                throw new InvalidDataException("input protocol mismatch");
            // Handover: the app lets go of its own hotkeys first (on ActiveChanged) and then publishes the config,
            // which is written for this helper only now, so the two never try to hold the same key.
            lock (_gate) _helperPid = (int)pid;
            SetActive(true);
            while (true)
            {
                byte type = reader.ReadByte();
                silence.CancelAfter(Silence);
                switch (type)
                {
                    case InputProtocol.Ping: break;
                    case InputProtocol.Hotkey: HotkeyPressed?.Invoke(reader.ReadString()); break;
                    case InputProtocol.Panel: PanelGesture?.Invoke(); break;
                    case InputProtocol.Registered: HotkeyRegistered?.Invoke(reader.ReadString(), reader.ReadBoolean()); break;
                    case InputProtocol.Applied: Log.Debug("Input helper applied config {Generation}", reader.ReadInt32()); break;
                    default: throw new InvalidDataException($"unknown input message {type}");
                }
            }
        }, CancellationToken.None);
    }

    private void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        Log.Information(active ? "Hotkeys and the mouse hook now run in the input helper" : "Hotkeys and the mouse hook are back in the app");
        ActiveChanged?.Invoke();
    }

    public void Dispose() => Stop();
}
