using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Serilog;
using static ChaoDesk.Host.Desktop.NativeMethods;

namespace ChaoDesk.Host.Input;

/// <summary>
/// <c>ChaoDesk.exe --input</c>, started elevated through the "Input" scheduled task. Windows keeps keys and the mouse
/// of a window running as administrator away from normal apps, hotkeys and hooks included; an elevated listener
/// still hears them. This one registers the app's hotkeys and runs its mouse hook (panel gesture, volume on the
/// screen edge), and writes to the app's pipe what was pressed. It reads nothing from the app but the input config
/// file, and exits as soon as the app goes away.
/// </summary>
public static class InputHelper
{
    public static int Run()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Log.Error("The input helper must run elevated");
            return 2;
        }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { /* not important */ }

        using var pipe = new NamedPipeClientStream(".", InputProtocol.PipeName(Process.GetCurrentProcess().SessionId), PipeDirection.Out);
        try { pipe.Connect(15_000); }
        catch (TimeoutException)
        {
            Log.Warning("The app's input pipe did not answer");
            return 3;
        }
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint appPid) ||
            !string.Equals(GetProcessPath(appPid), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            Log.Error("Refusing to report input to an unknown process ({Pid})", appPid);
            return 4;
        }

        using var writer = new InputWriter(pipe);
        using var hotkeys = new HotkeyThread(writer, (int)appPid);
        PanelMouseHook? mouse = null;
        writer.Hello();
        Log.Information("Input helper started for process {Pid}", appPid);
        try
        {
            int applied = -1;
            DateTime seen = default;
            int self = Environment.ProcessId;
            while (!writer.Failed)
            {
                // The app writes the config after it has let go of its own hotkeys; only one addressed to this process
                // counts, so an old file never makes the helper grab keys the app still holds.
                var stamp = File.Exists(InputConfig.DefaultPath) ? File.GetLastWriteTimeUtc(InputConfig.DefaultPath) : default;
                if (stamp != seen && InputConfig.Read(InputConfig.DefaultPath) is { } config)
                {
                    seen = stamp;
                    if (config.HelperPid == self && config.Generation != applied)
                    {
                        applied = config.Generation;
                        string mode = config.Paused ? "none" : config.PanelMouse;
                        if (mode == "none" && !config.EdgeVolume) { mouse?.Dispose(); mouse = null; }
                        else
                        {
                            if (mouse == null) mouse = new PanelMouseHook(mode, () => { AllowSetForegroundWindow((int)appPid); writer.Panel(); });
                            else mouse.SetMode(mode);
                            mouse.SetEdgeVolume(config.EdgeVolume);
                        }
                        hotkeys.Apply(config.Paused ? new() : config.Hotkeys);
                        writer.Applied(config.Generation);
                        Log.Information("Listening for {Count} hotkeys (panel mouse {Mode}, edge volume {Edge})", config.Paused ? 0 : config.Hotkeys.Count, mode, config.EdgeVolume);
                    }
                }
                Thread.Sleep(250);
                writer.Ping();
            }
            Log.Information("The app closed the input pipe; helper exiting");
            return 0;
        }
        finally { mouse?.Dispose(); }
    }

    /// <summary>Hotkeys registered to a thread of their own (no window); each press is reported by name.</summary>
    private sealed class HotkeyThread : IDisposable
    {
        private const uint WM_APPLY = 0x8000 + 0x41;
        private readonly InputWriter _writer;
        private readonly int _appPid;
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private readonly Dictionary<int, string> _ids = new();
        private volatile Dictionary<string, string> _wanted = new();
        private uint _threadId;

        public HotkeyThread(InputWriter writer, int appPid)
        {
            _writer = writer; _appPid = appPid;
            _thread = new Thread(Run) { IsBackground = true, Name = "ChaoDesk.InputHotkeys" };
            _thread.Start();
            _ready.Wait(5000);
        }

        public void Apply(Dictionary<string, string> hotkeys)
        {
            _wanted = new(hotkeys);
            PostThreadMessage(_threadId, WM_APPLY, IntPtr.Zero, IntPtr.Zero);
        }

        private void Run()
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // create the message queue before anyone posts to it
            _ready.Set();
            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APPLY) Register();
                else if (msg.message == WM_HOTKEY && _ids.TryGetValue((int)msg.wParam, out var name))
                {
                    // The helper received the key, so it may hand the foreground to the app's window.
                    AllowSetForegroundWindow(_appPid);
                    _writer.Hotkey(name);
                }
            }
            Unregister();
        }

        private void Register()
        {
            Unregister();
            int id = 1;
            foreach (var (name, text) in _wanted)
            {
                var key = Input.Hotkey.Parse(text);
                if (!key.IsUsable) continue;
                bool ok = RegisterHotKey(IntPtr.Zero, id, key.NativeModifiers | MOD_NOREPEAT, key.VirtualKey);
                if (ok) _ids[id++] = name;
                else Log.Warning("Could not register hotkey {Hotkey} (error {Error})", key, Marshal.GetLastWin32Error());
                _writer.Registered(name, ok);
            }
        }

        private void Unregister()
        {
            foreach (int id in _ids.Keys) UnregisterHotKey(IntPtr.Zero, id);
            _ids.Clear();
        }

        public void Dispose()
        {
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1000);
        }
    }
}
