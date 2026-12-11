using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChaoDesk.Host.Input;

/// <summary>
/// The elevated input helper and the app. Like the file index helper, the helper connects to the app's pipe and only
/// writes: what was pressed, and whether each hotkey could be registered. What to listen for it reads from
/// <see cref="InputConfig"/>, a file the app writes; nothing in it can make the helper do more than listen for other
/// keys, report them and change the volume.
/// </summary>
internal static class InputProtocol
{
    public const int Version = 1;

    public const byte Hello = 1;      // int version
    public const byte Ping = 2;
    public const byte Hotkey = 3;     // string name
    public const byte Panel = 4;      // the panel's mouse gesture
    public const byte Registered = 5; // string name, bool ok
    public const byte Applied = 6;    // int generation — the helper now listens as that config says

    public static string PipeName(int sessionId) => $"ChaoDesk.Input.{sessionId}";
}

/// <summary>What the helper listens for. It applies only a config addressed to its own process id.</summary>
internal sealed record InputConfig
{
    public int Generation { get; init; }
    public int HelperPid { get; init; }
    public bool Paused { get; init; }
    public bool EdgeVolume { get; init; }
    public string PanelMouse { get; init; } = "none";
    public Dictionary<string, string> Hotkeys { get; init; } = new();

    public static string DefaultPath => Path.Combine(AppPaths.DataRoot, "input.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public void Write(string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The config, or null if the file is missing, being replaced, or not valid.</summary>
    public static InputConfig? Read(string path)
    {
        try { return JsonSerializer.Deserialize<InputConfig>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

/// <summary>Helper side: one writer thread, so hooks and hotkeys only enqueue. Any I/O error means the app has gone.</summary>
internal sealed class InputWriter : IDisposable
{
    private readonly BinaryWriter _w;
    private readonly System.Collections.Concurrent.BlockingCollection<Action<BinaryWriter>> _queue = new();
    private readonly Thread _thread;
    private volatile bool _failed;

    public InputWriter(Stream pipe)
    {
        _w = new BinaryWriter(pipe);
        _thread = new Thread(Run) { IsBackground = true, Name = "ChaoDesk.InputWriter" };
        _thread.Start();
    }

    /// <summary>True once a write failed: the app closed the pipe.</summary>
    public bool Failed => _failed;

    public void Hello() => Enqueue(w => { w.Write(InputProtocol.Hello); w.Write(InputProtocol.Version); });
    public void Ping() => Enqueue(w => w.Write(InputProtocol.Ping));
    public void Hotkey(string name) => Enqueue(w => { w.Write(InputProtocol.Hotkey); w.Write(name); });
    public void Panel() => Enqueue(w => w.Write(InputProtocol.Panel));
    public void Registered(string name, bool ok) => Enqueue(w => { w.Write(InputProtocol.Registered); w.Write(name); w.Write(ok); });
    public void Applied(int generation) => Enqueue(w => { w.Write(InputProtocol.Applied); w.Write(generation); });

    private void Enqueue(Action<BinaryWriter> message)
    {
        if (!_failed && !_queue.IsAddingCompleted) _queue.Add(message);
    }

    private void Run()
    {
        try
        {
            foreach (var message in _queue.GetConsumingEnumerable())
            {
                message(_w);
                _w.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _failed = true; }
    }

    public void Dispose() => _queue.CompleteAdding();
}
