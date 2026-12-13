using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class InputRouter
{
    private readonly AgentConfig _config;
    private readonly PluginHostManager _plugins;
    private readonly UiStore _uiStore;
    private readonly WebSocketHub _wsHub;

    public InputRouter(AgentConfig config, PluginHostManager plugins, UiStore uiStore, WebSocketHub wsHub)
    {
        _config = config;
        _plugins = plugins;
        _uiStore = uiStore;
        _wsHub = wsHub;
    }

    public async Task<object> RouteAsync(HwInputEvent ev, CancellationToken ct)
    {
        var srcLower = ev.Source.ToLowerInvariant();
        if (srcLower == "knob_1" && (!_config.Knobs.KnobsEnabled || !_config.Knobs.Knob1Enabled))
            return new { ok = false, routed = false, reason = "knob_1_disabled" };
        if (srcLower == "knob_2" && (!_config.Knobs.KnobsEnabled || !_config.Knobs.Knob2Enabled))
            return new { ok = false, routed = false, reason = "knob_2_disabled" };

        var routeKey = $"{ev.Source}:{ev.Action}";
        var summary = ev.Delta != 0 ? $"{routeKey} ({ev.Delta:+#;-#;0})" : routeKey;

        _uiStore.PatchAllPages(new Dictionary<string, object?> { ["last_event"] = summary });
        _ = _wsHub.BroadcastAsync(new
        {
            type = "state_patch",
            values = new Dictionary<string, object?> { ["last_event"] = summary }
        });

        if (!_config.Routes.TryGetValue(routeKey, out var route) || !route.Enabled)
            return new { ok = false, routed = false, routeKey, reason = "route_disabled_or_missing" };

        var req = new ActionExecutionRequest(route.Kind, route.Target, route.Args, ev.Delta, ev.Value);
        var execResult = await _plugins.ExecuteActionAsync(req, ct).ConfigureAwait(false);

        return new
        {
            ok = execResult.Ok,
            routed = true,
            routeKey,
            action = route,
            result = execResult
        };
    }
}
