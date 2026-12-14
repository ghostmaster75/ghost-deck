using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using GhostDeck.Contracts;
using GhostDeck.Plugin.Commands;
using GhostDeck.Plugin.Telemetry;

namespace GhostDeck.Agent;

public sealed class PluginHostManager : IPluginHostContext, IAsyncDisposable
{
    private readonly HelperBridge _bridge;
    private readonly UiStore _uiStore;
    private readonly WebSocketHub _wsHub;
    private readonly ConcurrentDictionary<string, IDeckPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IDeckPlugin> _kindHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _bgTasks = new();
    private TelemetryPlugin? _telemetryPlugin;
    private readonly object _pendingLock = new();
    private readonly Dictionary<string, object?> _pending = new();
    private System.Threading.Timer? _flushTimer;

    public string BaseDir { get; }
    public string DataDir { get; }

    public PluginHostManager(string baseDir, HelperBridge bridge, UiStore uiStore, WebSocketHub wsHub)
    {
        BaseDir = Path.GetFullPath(baseDir);
        DataDir = DeckPaths.ResolveLocalDataDir(BaseDir);
        _bridge = bridge;
        _uiStore = uiStore;
        _wsHub = wsHub;
    }

    public async Task LoadAllAsync(CancellationToken ct)
    {
        await RegisterPluginAsync(new CommandsPlugin(), ct).ConfigureAwait(false);
        var tel = new TelemetryPlugin();
        _telemetryPlugin = tel;
        await RegisterPluginAsync(tel, ct).ConfigureAwait(false);

        var pluginsDir = DeckPaths.ResolveLocalPluginsDir(BaseDir);
        var dlls = Directory.Exists(pluginsDir) ? Directory.GetFiles(pluginsDir, "*.dll") : [];
        foreach (var dll in dlls)
        {
            try
            {
                var asm = Assembly.LoadFrom(dll);
                foreach (var type in asm.GetTypes().Where(t => !t.IsAbstract && typeof(IDeckPlugin).IsAssignableFrom(t)))
                {
                    if (Activator.CreateInstance(type) is IDeckPlugin extPlugin)
                        await RegisterPluginAsync(extPlugin, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log("plugin-host", $"failed loading {Path.GetFileName(dll)}: {ex.Message}");
            }
        }
    }

    private async Task RegisterPluginAsync(IDeckPlugin plugin, CancellationToken ct)
    {
        await plugin.InitializeAsync(this, ct).ConfigureAwait(false);
        if (plugin is ISensorSource source)
            source.CatalogChanged += () => _ = _wsHub.BroadcastAsync(new { type = "catalog_updated" });
        _plugins[plugin.Id] = plugin;
        foreach (var kind in plugin.SupportedKinds)
            _kindHandlers[kind] = plugin;

        _bgTasks.Add(Task.Run(() => plugin.StartBackgroundAsync(ct), ct));
        Log("plugin-host", $"loaded plugin '{plugin.Id}' ({plugin.Name})");
    }

    public async Task<ActionExecutionResult> ExecuteActionAsync(ActionExecutionRequest req, CancellationToken ct)
    {
        if (!_kindHandlers.TryGetValue(req.Kind, out var plugin))
            return ActionExecutionResult.Fail($"no plugin registered for kind '{req.Kind}'");

        return await plugin.ExecuteAsync(req, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<SensorDefinition> GetSensorCatalog() =>
        _plugins.Values.OfType<ISensorSource>().SelectMany(s => s.Catalog)
            .DistinctBy(d => d.Key, StringComparer.OrdinalIgnoreCase).ToList();

    public TelemetryPlugin? Telemetry => _telemetryPlugin;

    public void IngestTelemetry(IDictionary<string, object?> values)
    {
        _telemetryPlugin?.IngestExternalValues(values);
    }

    public void PublishState(string key, object? value)
    {
        _uiStore.PatchAllPages(new Dictionary<string, object?> { [key] = value });
        // Coalesce: ~30 one-key frames per tick kept the ESP32 busy redrawing.
        lock (_pendingLock)
        {
            _pending[key] = value;
            _flushTimer ??= new System.Threading.Timer(_ => FlushState(), null, 300, 300);
        }
    }

    private void FlushState()
    {
        Dictionary<string, object?> batch;
        lock (_pendingLock)
        {
            if (_pending.Count == 0) return;
            batch = new Dictionary<string, object?>(_pending);
            _pending.Clear();
        }
        _ = _wsHub.BroadcastStateAsync(batch, _uiStore.GetTileKeys());
    }

    public void Log(string source, string message)
    {
        Console.WriteLine($"[{source}] {message}");
    }

    public async Task<ActionExecutionResult> InvokeHelperAsync(ActionExecutionRequest request, CancellationToken ct = default)
    {
        var msg = await _bridge.SendRequestAsync("exec", request, ct: ct).ConfigureAwait(false);
        if (msg.Payload.HasValue)
        {
            var res = msg.Payload.Value.Deserialize<ActionExecutionResult>(JsonLineCodec.Options);
            if (res is not null) return res;
        }
        return ActionExecutionResult.Fail("empty helper response");
    }

    public IEnumerable<object> DescribePlugins() =>
        _plugins.Values.Select(p => new { id = p.Id, name = p.Name, kinds = p.SupportedKinds });

    public async ValueTask DisposeAsync()
    {
        _flushTimer?.Dispose();
        foreach (var p in _plugins.Values)
        {
            try { await p.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
