using Tmds.DBus.Protocol;

namespace ClipboardSync.Linux.Clipboard;

/// <summary>
/// Monolith's clipboard on the session bus (dev.mohammad.Clipboard, interface in monolith-clipboard.xml).
/// GNOME has no data-control protocol, so a background app can't watch or set the clipboard reliably; Monolith's
/// shell part can, instantly. While it is on the bus this replaces the xclip monitor and writer: copies arrive as
/// <see cref="Copied"/>, and phone items are put on the clipboard with <see cref="SetContentAsync"/>.
/// When it goes away, <see cref="ActiveChanged"/> fires false and the app falls back to xclip.
/// </summary>
public sealed class MonolithClipboardBridge : IAsyncDisposable
{
    private const string Name = "dev.mohammad.Clipboard";
    private const string ObjectPath = "/dev/mohammad/Clipboard";
    private const string Interface = "dev.mohammad.Clipboard";

    private readonly Action<string> _log;
    private Connection? _connection;
    private string? _owner;
    private readonly List<IDisposable> _subscriptions = [];

    public MonolithClipboardBridge(Action<string> log) => _log = log;

    /// <summary>Whether Monolith's clipboard is on the bus and we are registered with it.</summary>
    public bool IsActive => _owner is not null;

    public event EventHandler<bool>? ActiveChanged;

    /// <summary>A copy made on this computer or elsewhere: (id, origin, recorded). Only "local" ones go to the phone.</summary>
    public event Func<string, string, bool, Task>? Copied;

    /// <summary>The popup's "send to phone" key, for an entry id.</summary>
    public event Func<string, Task>? SendRequested;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _connection = new Connection(Address.Session!);
        await _connection.ConnectAsync();

        _subscriptions.Add(await _connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged" },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (reader.ReadString(), reader.ReadString(), reader.ReadString());
            },
            (exception, change, _, _) =>
            {
                if (exception is null && change.Item1 == Name)
                {
                    _ = OnOwnerAsync(string.IsNullOrEmpty(change.Item3) ? null : change.Item3);
                }
            },
            null, null, emitOnCapturedContext: false, ObserverFlags.None));

        _subscriptions.Add(await _connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Interface = Interface, Path = ObjectPath },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var member = message.MemberAsString ?? "";
                return member switch
                {
                    "Copied" => (message.SenderAsString, member, reader.ReadString(), reader.ReadString(), reader.ReadBool()),
                    "SendRequested" => (message.SenderAsString, member, reader.ReadString(), "", false),
                    _ => (message.SenderAsString, member, "", "", false),
                };
            },
            (exception, signal, _, _) =>
            {
                // Only Monolith's own messages count; anyone can send a signal that looks like one.
                if (exception is not null || signal.Item1 != _owner)
                {
                    return;
                }

                _ = signal.Item2 switch
                {
                    "Copied" => Copied?.Invoke(signal.Item3, signal.Item4, signal.Item5) ?? Task.CompletedTask,
                    "SendRequested" => SendRequested?.Invoke(signal.Item3) ?? Task.CompletedTask,
                    _ => Task.CompletedTask,
                };
            },
            null, null, emitOnCapturedContext: false, ObserverFlags.None));

        await OnOwnerAsync(await GetOwnerAsync());
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> GetEntryAsync(string id)
    {
        var connection = RequireConnection();
        return await connection.CallMethodAsync(StringCall(connection, Name, ObjectPath, Interface, "GetEntry", id),
            static (message, _) => ReadFormats(message), null);
    }

    public Task<string> SetContentAsync(IReadOnlyDictionary<string, byte[]> formats, string origin) =>
        CallWithFormatsAsync("SetContent", formats, origin);

    public Task<string> RecordAsync(IReadOnlyDictionary<string, byte[]> formats, string origin) =>
        CallWithFormatsAsync("Record", formats, origin);

    public ValueTask DisposeAsync()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        _connection?.Dispose();
        _connection = null;
        return ValueTask.CompletedTask;
    }

    private async Task<string> CallWithFormatsAsync(string method, IReadOnlyDictionary<string, byte[]> formats, string origin)
    {
        var connection = RequireConnection();
        return await connection.CallMethodAsync(FormatsCall(connection, method, formats, origin),
            static (message, _) => message.GetBodyReader().ReadString(), null);
    }

    // Monolith appeared (a new unique name), went away (null), or was reloaded.
    private async Task OnOwnerAsync(string? owner)
    {
        var wasActive = IsActive;
        _owner = null;
        if (owner is not null)
        {
            try
            {
                var connection = RequireConnection();
                await connection.CallMethodAsync(RegisterCall(connection));
                _owner = owner;
            }
            catch (Exception exception)
            {
                _log($"Monolith clipboard: registering failed: {exception.Message}");
            }
        }

        if (wasActive != IsActive || IsActive)
        {
            ActiveChanged?.Invoke(this, IsActive);
        }
    }

    private async Task<string?> GetOwnerAsync()
    {
        var connection = RequireConnection();
        try
        {
            return await connection.CallMethodAsync(
                StringCall(connection, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                    "GetNameOwner", Name),
                static (message, _) => message.GetBodyReader().ReadString(), null);
        }
        catch (DBusException)
        {
            return null; // not on the bus
        }
    }

    // Messages are built in plain methods: a MessageWriter can't be held across an await.
    private static MessageBuffer RegisterCall(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Name, ObjectPath, Interface, "Register");
        return writer.CreateMessage();
    }

    private static MessageBuffer StringCall(Connection connection, string destination, string path, string iface,
        string member, string argument)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(destination, path, iface, member, "s");
        writer.WriteString(argument);
        return writer.CreateMessage();
    }

    private static MessageBuffer FormatsCall(Connection connection, string method,
        IReadOnlyDictionary<string, byte[]> formats, string origin)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Name, ObjectPath, Interface, method, "a{say}s");
        var dictionary = writer.WriteDictionaryStart();
        foreach (var (mime, bytes) in formats)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(mime);
            writer.WriteArray(bytes);
        }

        writer.WriteDictionaryEnd(dictionary);
        writer.WriteString(origin);
        return writer.CreateMessage();
    }

    private static Dictionary<string, byte[]> ReadFormats(Message message)
    {
        var reader = message.GetBodyReader();
        var formats = new Dictionary<string, byte[]>();
        var end = reader.ReadDictionaryStart();
        while (reader.HasNext(end))
        {
            var mime = reader.ReadString();
            formats[mime] = reader.ReadArrayOfByte();
        }

        return formats;
    }

    private Connection RequireConnection() => _connection ?? throw new InvalidOperationException("Bridge not started");
}
