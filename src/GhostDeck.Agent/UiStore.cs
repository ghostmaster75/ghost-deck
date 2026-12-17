using System.Collections.Concurrent;
using System.Text.Json;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class UiStore
{
    private readonly string _layoutFile;
    private readonly ConcurrentDictionary<string, UiPageManifest> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, object?>> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _clientDeliveredVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();          // page order as shown on the deck (the status page is appended by the firmware)
    private readonly object _orderLock = new();

    public UiStore(string baseDir)
    {
        var dataDir = DeckPaths.ResolveLocalDataDir(baseDir);
        _layoutFile = Path.Combine(dataDir, "layout.json");
        LoadOrCreateLayout();
    }

    private void LoadOrCreateLayout()
    {
        if (File.Exists(_layoutFile))
        {
            try
            {
                var pages = JsonSerializer.Deserialize<List<UiPageManifest>>(File.ReadAllText(_layoutFile), JsonLineCodec.Options);
                if (pages is { Count: > 0 })
                {
                    foreach (var p in pages)
                    {
                        _manifests[p.PageId] = p;
                        _state.GetOrAdd(p.PageId, _ => new ConcurrentDictionary<string, object?>());
                    }
                    lock (_orderLock)
                    {
                        _order.Clear();
                        _order.AddRange(pages.Select(p => p.PageId));
                    }
                    return;
                }
            }
            catch { }
        }

        var mainPage = new UiPageManifest(
            PageId: "main",
            Title: "Ghost Deck Main",
            Version: "1.0.0",
            Cols: 4,
            Rows: 3,
            Tiles:
            [
                new UiTileSpec("t_play", 0, 0, 1, 1, "", "lv_btn", "#064e3b", "#10b981", "#ffffff", 12, "tile:media_play", null, null, "play", null, 34, "center", "center", "PLAY", 13, "center", "bottom", 0, 100),
                new UiTileSpec("t_next", 1, 0, 1, 1, "", "lv_btn", "#065f46", "#34d399", "#ffffff", 12, "tile:media_next", null, null, "next", null, 34, "center", "center", "NEXT", 13, "center", "bottom", 0, 100),
                new UiTileSpec("t_mute", 2, 0, 1, 1, "", "lv_btn", "#7f1d1d", "#f87171", "#ffffff", 12, "tile:vol_mute", null, null, "mute", null, 34, "center", "center", "MUTE", 13, "center", "bottom", 0, 100),
                new UiTileSpec("t_calc", 3, 0, 1, 1, "", "lv_btn", "#1d4ed8", "#60a5fa", "#ffffff", 12, "tile:open_calc", null, null, "app", null, 34, "center", "center", "CALC", 13, "center", "bottom", 0, 100),
                new UiTileSpec("t_cpu", 0, 1, 1, 1, "CPU", "lv_bar", "#0f172a", "#38bdf8", "#f8fafc", 10, null, "cpu_load_pct", "%", null, null, 28, "center", "top", null, 18, "center", "center", 0, 100),
                new UiTileSpec("t_gpu", 1, 1, 1, 1, "GPU", "lv_arc", "#1e1b4b", "#818cf8", "#f8fafc", 10, null, "gpu_util", "%", null, null, 28, "center", "top", null, 15, "center", "center", 0, 100),
                new UiTileSpec("t_gputemp", 2, 1, 1, 1, "GPU °C", "lv_arc", "#31102f", "#f472b6", "#f8fafc", 10, null, "gpu_temp", "°C", null, null, 28, "center", "top", null, 15, "center", "center", 0, 110),
                new UiTileSpec("t_vram", 3, 1, 1, 1, "VRAM", "lv_bar", "#1e293b", "#22d3ee", "#f8fafc", 10, null, "gpu_vram_mb", "MB", null, null, 28, "center", "top", null, 16, "center", "center", 0, 32768),
                new UiTileSpec("t_clock", 0, 2, 2, 1, "", "lv_label", "#0f172a", "#38bdf8", "#f8fafc", 10, null, "clock", "", null, null, 28, "center", "center", null, 24, "center", "center", 0, 24),
                new UiTileSpec("t_ram", 2, 2, 1, 1, "RAM", "lv_label", "#111827", "#38bdf8", "#f8fafc", 10, null, "ram_used_gb", "GB", null, null, 28, "center", "center", null, 18, "center", "center", 0, 256),
                new UiTileSpec("t_ping", 3, 2, 1, 1, "", "lv_btn", "#4338ca", "#a5b4fc", "#ffffff", 12, "tile:demo_ping", null, null, "bolt", null, 34, "center", "center", "PING", 13, "center", "bottom", 0, 100)
            ]);

        _manifests[mainPage.PageId] = mainPage;
        _state[mainPage.PageId] = new ConcurrentDictionary<string, object?>();
        _order.Add(mainPage.PageId);
        PersistLayout();
    }

    /// <summary>Keys actually shown on the deck: nothing else is sent to the device.</summary>
    public HashSet<string> GetTileKeys()
    {
        var keys = _manifests.Values.SelectMany(m => m.Tiles)
            .Select(t => t.StateKey).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        keys.Add("last_event");
        return keys;
    }

    /// <summary>Pages in deck order; any manifest missing from the order list is appended (self-healing).</summary>
    private List<UiPageManifest> OrderedPages()
    {
        lock (_orderLock)
        {
            var known = new HashSet<string>(_order, StringComparer.OrdinalIgnoreCase);
            foreach (var id in _manifests.Keys)
                if (known.Add(id)) _order.Add(id);
            var list = new List<UiPageManifest>(_order.Count);
            foreach (var id in _order)
                if (_manifests.TryGetValue(id, out var m)) list.Add(m);
            return list;
        }
    }

    public void PersistLayout()
    {
        File.WriteAllText(_layoutFile, JsonSerializer.Serialize(OrderedPages(), new JsonSerializerOptions(JsonLineCodec.Options) { WriteIndented = true }));
    }

    public IReadOnlyCollection<UiPageManifest> GetAllPages() => OrderedPages();

    /// <summary>Where the routes live (agent config): used to resolve route icons for the deck.</summary>
    public Func<IReadOnlyDictionary<string, RouteActionConfig>>? RoutesProvider { get; set; }

    /// <summary>
    /// What the deck gets: a tile still showing the default bolt takes the icon chosen on its
    /// route. The stored layout is not touched, so the editor still shows the tile as saved.
    /// </summary>
    public static UiPageManifest WithRouteIcons(UiPageManifest page, IReadOnlyDictionary<string, RouteActionConfig> routes) =>
        page with { Tiles = page.Tiles.Select(t => WithRouteIcon(t, routes)).ToList() };

    private static UiTileSpec WithRouteIcon(UiTileSpec t, IReadOnlyDictionary<string, RouteActionConfig> routes)
    {
        if (t.Kind != "lv_btn" || t.RouteKey is null || !routes.TryGetValue(t.RouteKey, out var route)) return t;
        if (!string.IsNullOrEmpty(t.IconDataUri)) return t;                          // own icon wins
        if (!string.IsNullOrEmpty(t.IconKey) && t.IconKey != "bolt") return t;       // own preset wins
        if (!string.IsNullOrEmpty(route.IconDataUri)) return t with { IconDataUri = route.IconDataUri, IconKey = null };
        if (!string.IsNullOrEmpty(route.Icon)) return t with { IconKey = route.Icon };
        return t;
    }

    private IReadOnlyDictionary<string, RouteActionConfig> CurrentRoutes() =>
        RoutesProvider?.Invoke() ?? new Dictionary<string, RouteActionConfig>();

    public IReadOnlyCollection<UiPageManifest> GetPagesForDeck()
    {
        var routes = CurrentRoutes();
        return OrderedPages().Select(p => WithRouteIcons(p, routes)).ToList();
    }

    /// <summary>New version for every page, so decks reload layouts after a route icon changed.</summary>
    public List<UiPageManifest> TouchAllVersions()
    {
        var next = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        foreach (var page in OrderedPages())
            _manifests[page.PageId] = page with { Version = next };
        PersistLayout();
        return OrderedPages();
    }

    public UiPageManifest SavePageManifest(UiPageManifest manifest)
    {
        var nextVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var updated = manifest with { Version = nextVersion };
        _manifests[updated.PageId] = updated;
        _state.GetOrAdd(updated.PageId, _ => new ConcurrentDictionary<string, object?>());
        lock (_orderLock)
            if (!_order.Any(id => string.Equals(id, updated.PageId, StringComparison.OrdinalIgnoreCase)))
                _order.Add(updated.PageId);   // new pages go to the end
        PersistLayout();
        return updated;
    }

    public bool DeletePage(string pageId)
    {
        if (string.Equals(pageId, "main", StringComparison.OrdinalIgnoreCase))
            return false;
        var removed = _manifests.TryRemove(pageId, out _);
        _state.TryRemove(pageId, out _);
        if (removed)
        {
            lock (_orderLock)
                _order.RemoveAll(id => string.Equals(id, pageId, StringComparison.OrdinalIgnoreCase));
            PersistLayout();
        }
        return removed;
    }

    /// <summary>
    /// Applies a new page order. The list must contain every known page exactly once;
    /// the deck shows pages in this order and the firmware always appends the status page last.
    /// </summary>
    public bool ReorderPages(IReadOnlyList<string> orderedIds)
    {
        if (orderedIds is null || orderedIds.Count == 0) return false;
        lock (_orderLock)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in orderedIds)
            {
                if (!_manifests.ContainsKey(id) || !seen.Add(id)) return false;
            }
            if (seen.Count != _manifests.Count) return false;   // must be the exact same set of pages
            _order.Clear();
            _order.AddRange(orderedIds);
        }
        PersistLayout();
        return true;
    }

    public object GetSyncPayload(string clientId, string pageId, string? knownVersion)
    {
        if (!_manifests.TryGetValue(pageId, out var manifest))
            return new { ok = false, error = $"unknown pageId: {pageId}" };

        var clientKey = $"{clientId}:{pageId}";
        var alreadyDelivered = knownVersion == manifest.Version
            || (_clientDeliveredVersions.TryGetValue(clientKey, out var delivered) && delivered == manifest.Version);

        var values = _state.TryGetValue(pageId, out var pageState)
            ? new Dictionary<string, object?>(pageState)
            : new Dictionary<string, object?>();

        if (clientId != "webui")
        {
            var used = GetTileKeys();
            foreach (var key in values.Keys.Where(k => !used.Contains(k)).ToList())
                values.Remove(key);
        }

        if (clientId != "webui") manifest = WithRouteIcons(manifest, CurrentRoutes());

        if (alreadyDelivered)
        {
            return new
            {
                ok = true,
                manifestChanged = false,
                version = manifest.Version,
                patch = new UiStatePatch(pageId, values)
            };
        }

        _clientDeliveredVersions[clientKey] = manifest.Version;
        return new
        {
            ok = true,
            manifestChanged = true,
            manifest,
            patch = new UiStatePatch(pageId, values)
        };
    }

    public void PatchAllPages(Dictionary<string, object?> updates)
    {
        foreach (var pageId in _manifests.Keys)
        {
            var pageState = _state.GetOrAdd(pageId, _ => new ConcurrentDictionary<string, object?>());
            foreach (var (k, v) in updates)
                pageState[k] = v;
        }
    }
}
