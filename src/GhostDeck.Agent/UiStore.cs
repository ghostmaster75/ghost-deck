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

    public void PersistLayout()
    {
        File.WriteAllText(_layoutFile, JsonSerializer.Serialize(_manifests.Values.ToList(), new JsonSerializerOptions(JsonLineCodec.Options) { WriteIndented = true }));
    }

    public IReadOnlyCollection<UiPageManifest> GetAllPages() => _manifests.Values.ToList();

    public UiPageManifest SavePageManifest(UiPageManifest manifest)
    {
        var nextVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var updated = manifest with { Version = nextVersion };
        _manifests[updated.PageId] = updated;
        _state.GetOrAdd(updated.PageId, _ => new ConcurrentDictionary<string, object?>());
        PersistLayout();
        return updated;
    }

    public bool DeletePage(string pageId)
    {
        if (string.Equals(pageId, "main", StringComparison.OrdinalIgnoreCase))
            return false;
        var removed = _manifests.TryRemove(pageId, out _);
        _state.TryRemove(pageId, out _);
        if (removed) PersistLayout();
        return removed;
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
