using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostDeck.Contracts;

namespace GhostDeck.Plugin.Telemetry;

/// <summary>
/// Unprivileged side of the telemetry: reads the frames of the GhostDeck.Sensors
/// service, applies the user bindings and adds the metrics that need no rights.
/// </summary>
public sealed class TelemetryPlugin : IDeckPlugin, ISensorSource
{
    private const string NoValue = "--";

    private static readonly SensorDefinition[] Local =
    [
        new("clock", "System Clock", "", 0, 24, "Time", "system"),
        new("uptime_hours", "System Uptime", "h", 0, 1000, "System", "system"),
        new("sensor_service", "Sensor Service (1 = online)", "", 0, 1, "System", "agent"),
        new("agent_mem_mb", "Agent RAM", "MB", 0, 4096, "System", "process"),
        new("agent_cpu_pct", "Agent CPU", "%", 0, 100, "CPU", "process"),
        new("ram_used_pct", "RAM Usage", "%", 0, 100, "Memory", "os"),
        new("ram_used_gb", "RAM Used", "GB", 0, 256, "Memory", "os"),
        new("ram_total_gb", "Total RAM", "GB", 0, 256, "Memory", "os"),
    ];

    private readonly ConcurrentDictionary<string, object?> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _bindingLock = new();
    private Dictionary<string, string> _bindings = new(StringComparer.OrdinalIgnoreCase);
    private IPluginHostContext? _ctx;
    private volatile SensorFrame? _frame;
    private HashSet<string> _sensorKeys = new(StringComparer.OrdinalIgnoreCase);
    private string _catalogSignature = "";
    private TimeSpan _prevCpu;
    private DateTime _prevSample;

    public string Id => "telemetry";
    public string Name => "Telemetry (GhostDeck.Sensors service + Windows API)";
    public IReadOnlyCollection<string> SupportedKinds { get; } = ["telemetry_refresh"];
    public event Action? CatalogChanged;

    private string BindingsFile => Path.Combine(_ctx!.DataDir, "sensor-bindings.json");

    public IReadOnlyList<SensorDefinition> Catalog
    {
        get
        {
            var frame = _frame;
            var list = new List<SensorDefinition>(Local);
            if (frame is not null)
            {
                list.AddRange(frame.Catalog);
                // every raw sensor is selectable too, keyed by its LHM identifier
                list.AddRange(frame.Raw.Select(r => new SensorDefinition(
                    r.Id, $"{r.Name} ({r.Type})", UnitOf(r.Type), 0, MaxOf(r.Type), $"Raw: {r.Hardware}", "raw", true)));
            }
            var known = list.Select(d => d.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            list.AddRange(GetBindings().Keys.Where(k => !known.Contains(k))
                .Select(k => new SensorDefinition(k, k, "", 0, 100, "Custom", "binding", true)));
            return list;
        }
    }

    public Task InitializeAsync(IPluginHostContext context, CancellationToken ct)
    {
        _ctx = context;
        using var proc = Process.GetCurrentProcess();
        _prevCpu = proc.TotalProcessorTime;
        _prevSample = DateTime.UtcNow;
        LoadBindings();
        Publish("sensor_service", 0);
        PublishLocal();
        return Task.CompletedTask;
    }

    public async Task StartBackgroundAsync(CancellationToken ct)
    {
        var pipeLoop = ReadPipeAsync(ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try { PublishLocal(); }
            catch (Exception ex) { _ctx?.Log(Id, ex.Message); }
        }
        await pipeLoop.ConfigureAwait(false);
    }

    private async Task ReadPipeAsync(CancellationToken ct)
    {
        var warned = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", SensorPipe.Name, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                warned = false;
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (JsonLineCodec.Decode<SensorFrame>(line) is { } frame) Apply(frame);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (!warned) _ctx?.Log(Id, $"sensor service unavailable: {ex.Message}");
                warned = true;
            }

            GoOffline();
            try { await Task.Delay(3000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Apply(SensorFrame frame)
    {
        _frame = frame;
        var values = new Dictionary<string, double>(frame.Values, StringComparer.OrdinalIgnoreCase);
        var raw = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in frame.Raw) raw[r.Id] = r.Value;
        foreach (var (id, v) in raw) values[id] = v;

        // user choice wins over the service rules
        foreach (var (key, id) in GetBindings())
        {
            if (raw.TryGetValue(id, out var v)) values[key] = v;
            else values.Remove(key);
        }

        foreach (var gone in _sensorKeys.Where(k => !values.ContainsKey(k))) Publish(gone, NoValue);
        _sensorKeys = values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in values) Publish(k, v);
        Publish("sensor_service", 1);
        NotifyIfCatalogChanged();
    }

    private void GoOffline()
    {
        _frame = null;
        foreach (var key in _sensorKeys) Publish(key, NoValue);
        _sensorKeys.Clear();
        Publish("sensor_service", 0);
        NotifyIfCatalogChanged();
    }

    private void NotifyIfCatalogChanged()
    {
        var signature = string.Join('|', Catalog.Select(d => d.Key));
        if (signature == _catalogSignature) return;
        _catalogSignature = signature;
        CatalogChanged?.Invoke();
    }

    public IReadOnlyList<SensorReading> GetRawSensors() => _frame?.Raw ?? [];

    public Dictionary<string, string> GetBindings()
    {
        lock (_bindingLock) return new(_bindings, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Binds a key to a raw sensor; an empty sensor id removes the binding.</summary>
    public bool SetBinding(string key, string? sensorId)
    {
        if (!Regex.IsMatch(key ?? "", "^[a-z0-9_]{1,40}$")) return false;
        lock (_bindingLock)
        {
            if (string.IsNullOrWhiteSpace(sensorId)) _bindings.Remove(key!);
            else _bindings[key!] = sensorId;
            File.WriteAllText(BindingsFile, JsonSerializer.Serialize(_bindings));
        }
        NotifyIfCatalogChanged();
        return true;
    }

    private void LoadBindings()
    {
        try
        {
            if (!File.Exists(BindingsFile)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(BindingsFile));
            if (saved is not null) _bindings = new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { _ctx?.Log(Id, $"bindings ignored: {ex.Message}"); }
    }

    public Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest request, CancellationToken ct)
    {
        PublishLocal();
        return Task.FromResult(ActionExecutionResult.Success("telemetry refreshed"));
    }

    public void IngestExternalValues(IDictionary<string, object?> values)
    {
        foreach (var (k, v) in values)
        {
            if (!string.IsNullOrWhiteSpace(k)) Publish(k, v);
        }
    }

    private void Publish(string key, object? value)
    {
        _latest[key] = value;
        _ctx?.PublishState(key, value);
    }

    private void PublishLocal()
    {
        var now = DateTime.UtcNow;
        using var proc = Process.GetCurrentProcess();
        var cpu = proc.TotalProcessorTime;
        var elapsed = (now - _prevSample).TotalMilliseconds;
        var pct = elapsed > 0 ? (cpu - _prevCpu).TotalMilliseconds / (elapsed * Environment.ProcessorCount) * 100 : 0;
        (_prevCpu, _prevSample) = (cpu, now);

        Publish("clock", DateTime.Now.ToString("HH:mm:ss"));
        Publish("uptime_hours", Math.Round(Environment.TickCount64 / 3600000.0, 1));
        Publish("agent_mem_mb", Math.Round(Environment.WorkingSet / 1048576.0, 1));
        Publish("agent_cpu_pct", Math.Round(Math.Clamp(pct, 0, 100), 1));

        if (!OperatingSystem.IsWindows()) return;
        var mem = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.TotalPhys == 0) return;
        var used = mem.TotalPhys - mem.AvailPhys;
        Publish("ram_total_gb", Math.Round(mem.TotalPhys / 1073741824.0, 1));
        Publish("ram_used_gb", Math.Round(used / 1073741824.0, 1));
        Publish("ram_used_pct", Math.Round(used * 100.0 / mem.TotalPhys, 1));
    }

    private static string UnitOf(string type) => type switch
    {
        "Temperature" => "°C", "Load" or "Control" or "Level" => "%", "Fan" => "RPM", "Power" => "W",
        "Clock" => "MHz", "Voltage" => "V", "Current" => "A", _ => ""
    };

    private static double MaxOf(string type) => type switch
    {
        "Fan" => 5000, "Power" => 1000, "Clock" => 6200, "Voltage" => 15, _ => 100
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
