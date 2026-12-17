using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhostDeck.Contracts;

public static class DeckPaths
{
    public static string GetPipeName(string baseDir)
    {
        var full = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, '/');
        if (OperatingSystem.IsWindows())
            full = full.ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        return $"ghost-deck-ipc-{hash}";
    }

    /// <summary>
    /// Per-user data folder: the agent is not elevated, so it cannot write next to the
    /// executable in Program Files. Existing files in &lt;app&gt;\data are copied once.
    /// </summary>
    public static string ResolveLocalDataDir(string baseDir)
    {
        var legacy = Path.Combine(Path.GetFullPath(baseDir), "data");
        if (!OperatingSystem.IsWindows())
            return Directory.CreateDirectory(legacy).FullName;

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GhostDeck", "data");
        Directory.CreateDirectory(dir);
        if (!File.Exists(Path.Combine(dir, "agent.config.json")) && Directory.Exists(legacy))
        {
            foreach (var file in Directory.GetFiles(legacy, "*.json"))
            {
                try { File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: false); }
                catch (IOException) { }
            }
        }
        return dir;
    }

    public static string ResolveLocalPluginsDir(string baseDir) =>
        Path.Combine(Path.GetFullPath(baseDir), "plugins");
}

public sealed record InstalledAppItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("executablePath")] string ExecutablePath,
    [property: JsonPropertyName("iconDataUri")] string? IconDataUri = null,
    [property: JsonPropertyName("source")] string Source = "scan"
);

public sealed record HwInputEvent(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("delta")] int Delta = 0,
    [property: JsonPropertyName("value")] double? Value = null,
    [property: JsonPropertyName("clientId")] string? ClientId = null,
    [property: JsonPropertyName("timestampMs")] long TimestampMs = 0
);

public sealed record RouteActionConfig(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("args")] string? Args = null,
    [property: JsonPropertyName("enabled")] bool Enabled = true,
    // Optional icon for the deck tile bound to this route (replaces the default bolt):
    // a built-in preset name, or a BMP data URI (icon extracted from an installed app).
    [property: JsonPropertyName("icon")] string? Icon = null,
    [property: JsonPropertyName("iconDataUri")] string? IconDataUri = null
);

public sealed record KnobsConfig(
    [property: JsonPropertyName("knobsEnabled")] bool KnobsEnabled = false,
    [property: JsonPropertyName("knob1Enabled")] bool Knob1Enabled = false,
    [property: JsonPropertyName("knob2Enabled")] bool Knob2Enabled = false
);

public sealed record DeviceBindingConfig(
    [property: JsonPropertyName("deviceId")] string DeviceId = "wt32-sc01-main",
    [property: JsonPropertyName("deviceName")] string DeviceName = "WT32-SC01 Ghost Deck",
    [property: JsonPropertyName("transport")] string Transport = "auto",
    [property: JsonPropertyName("serialPort")] string SerialPort = "",
    [property: JsonPropertyName("serialBaudRate")] int SerialBaudRate = 115200,
    [property: JsonPropertyName("deviceIp")] string DeviceIp = "",
    [property: JsonPropertyName("pollIntervalMs")] int PollIntervalMs = 1000
);

public sealed record ActionExecutionRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("args")] string? Args = null,
    [property: JsonPropertyName("delta")] int Delta = 0,
    [property: JsonPropertyName("value")] double? Value = null
);

public sealed record ActionExecutionResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] object? Data = null
)
{
    public static ActionExecutionResult Success(string? message = null, object? data = null) => new(true, message, data);
    public static ActionExecutionResult Fail(string message) => new(false, message);
}

public sealed record UiPageManifest(
    [property: JsonPropertyName("pageId")] string PageId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("cols")] int Cols,
    [property: JsonPropertyName("rows")] int Rows,
    [property: JsonPropertyName("tiles")] List<UiTileSpec> Tiles
);

public sealed record UiTileSpec(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("col")] int Col,
    [property: JsonPropertyName("row")] int Row,
    [property: JsonPropertyName("colSpan")] int ColSpan,
    [property: JsonPropertyName("rowSpan")] int RowSpan,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("color")] string Color = "#1e293b",
    [property: JsonPropertyName("accentColor")] string AccentColor = "#38bdf8",
    [property: JsonPropertyName("textColor")] string TextColor = "#f8fafc",
    [property: JsonPropertyName("borderRadius")] int BorderRadius = 10,
    [property: JsonPropertyName("routeKey")] string? RouteKey = null,
    [property: JsonPropertyName("stateKey")] string? StateKey = null,
    [property: JsonPropertyName("unit")] string? Unit = null,
    [property: JsonPropertyName("iconKey")] string? IconKey = null,
    [property: JsonPropertyName("iconDataUri")] string? IconDataUri = null,
    [property: JsonPropertyName("iconSize")] int IconSize = 32,
    [property: JsonPropertyName("iconAlignX")] string IconAlignX = "center",
    [property: JsonPropertyName("iconAlignY")] string IconAlignY = "center",
    [property: JsonPropertyName("caption")] string? Caption = null,
    [property: JsonPropertyName("fontSize")] int FontSize = 15,
    [property: JsonPropertyName("textAlignX")] string TextAlignX = "center",
    [property: JsonPropertyName("textAlignY")] string TextAlignY = "bottom",
    [property: JsonPropertyName("minVal")] double MinVal = 0,
    [property: JsonPropertyName("maxVal")] double MaxVal = 100
);

public sealed record UiStatePatch(
    [property: JsonPropertyName("pageId")] string PageId,
    [property: JsonPropertyName("values")] Dictionary<string, object?> Values
);

public sealed record IpcMessage(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("payload")] JsonElement? Payload = null
);

public interface IPluginHostContext
{
    string BaseDir { get; }
    string DataDir { get; }
    void PublishState(string key, object? value);
    void Log(string source, string message);
    Task<ActionExecutionResult> InvokeHelperAsync(ActionExecutionRequest request, CancellationToken ct = default);
}

public interface IDeckPlugin : IAsyncDisposable
{
    string Id { get; }
    string Name { get; }
    IReadOnlyCollection<string> SupportedKinds { get; }
    Task InitializeAsync(IPluginHostContext context, CancellationToken ct);
    Task StartBackgroundAsync(CancellationToken ct);
    Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest request, CancellationToken ct);
}

public static class JsonLineCodec
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Decode<T>(string line) => JsonSerializer.Deserialize<T>(line, Options);
}

public sealed class ThreadSafeLineWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ThreadSafeLineWriter(Stream stream)
    {
        _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true
        };
    }

    public async Task WriteAsync<T>(T message, CancellationToken ct = default)
    {
        var json = JsonLineCodec.Encode(message);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        _writer.Dispose();
    }
}
