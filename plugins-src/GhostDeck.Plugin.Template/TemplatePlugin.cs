using GhostDeck.Contracts;

namespace GhostDeck.Plugin.Template;

/// <summary>
/// Minimal, fully-commented template for a GhostDeck third-party plugin.
///
/// HOW LOADING WORKS (see src\GhostDeck.Agent\PluginHostManager.cs):
///   - At startup the agent scans {app}\plugins\*.dll and loads every assembly.
///   - Every non-abstract type implementing <see cref="IDeckPlugin"/> is
///     instantiated with its PARAMETERLESS constructor (Activator.CreateInstance).
///   - Each string in <see cref="SupportedKinds"/> becomes a route target:
///     a route in the Settings UI with kind="template" is dispatched to this plugin.
///
/// HOW TO BUILD / INSTALL / TEST: see README.md in this folder.
/// </summary>
public sealed class TemplatePlugin : IDeckPlugin
{
    // The host context is the ONLY API surface a plugin gets. It is provided in
    // InitializeAsync and must be stored for later use.
    private IPluginHostContext? _ctx;

    // Demo state for the background loop below.
    private int _counter;

    /// <summary>
    /// Unique, stable identifier. Used in logs and as the plugin dictionary key.
    /// Never change it after release: users may have per-plugin settings keyed by it.
    /// </summary>
    public string Id => "template";

    /// <summary>Human-readable name shown in the dashboard / plugin list.</summary>
    public string Name => "Template Plugin (guide)";

    /// <summary>
    /// Action kinds this plugin handles. A route in the Settings UI whose "kind"
    /// matches one of these is dispatched here.
    ///
    /// WARNING: kinds are global. If two plugins declare the same kind, the LAST
    /// registered one wins (built-ins first, then DLLs in alphabetical order), so
    /// an external plugin CAN override a built-in kind. Pick a unique prefix.
    /// </summary>
    public IReadOnlyCollection<string> SupportedKinds { get; } = ["template"];

    /// <summary>
    /// Called once at startup, before anything else. Store the context; do heavy
    /// work here only if it is fast (it blocks agent startup).
    /// </summary>
    public Task InitializeAsync(IPluginHostContext context, CancellationToken ct)
    {
        _ctx = context;

        // context.DataDir  -> %LOCALAPPDATA%\GhostDeck\data (read/write, per user)
        // context.BaseDir  -> install folder (read-only for a non-elevated agent)
        //
        // Example: persist plugin settings next to the agent config:
        //   var file = Path.Combine(context.DataDir, "template.json");
        //   if (File.Exists(file)) _settings = JsonSerializer.Deserialize<TemplateSettings>(File.ReadAllText(file));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Called once at startup on a background task. Run long-lived work here
    /// (polling, timers, listeners). ALWAYS honor the cancellation token and
    /// swallow OperationCanceledException so shutdown is clean.
    /// </summary>
    public async Task StartBackgroundAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);

                // PublishState pushes a value to every page.
                // NOTE: the deck only receives keys that a tile actually uses as
                // its "stateKey" (the agent filters deck traffic); studio/web
                // clients receive everything. So bind a tile to "template_counter"
                // to see this value on the hardware.
                _ctx?.PublishState("template_counter", Interlocked.Increment(ref _counter));
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on agent shutdown.
        }
    }

    /// <summary>
    /// Executes one action. Called when the user presses a deck button (or a
    /// route is triggered) whose kind is in <see cref="SupportedKinds"/>.
    ///
    /// The request carries: Kind, Target, Args, Delta (knob/encoder steps),
    /// Value (analog input). Return Success(...) or Fail(message); the result
    /// is sent back to the deck and logged.
    /// </summary>
    public async Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest request, CancellationToken ct)
    {
        if (_ctx is null) return ActionExecutionResult.Fail("plugin not initialized");

        switch (request.Kind.ToLowerInvariant())
        {
            case "template":
                // Log goes to agent.log (mirrors the console).
                _ctx.Log("template", $"executed: target={request.Target} args={request.Args} delta={request.Delta}");

                // Demo: push an immediate value to the UI as well.
                _ctx.PublishState("template_last", $"hit {DateTime.Now:HH:mm:ss}");

                // If you need OS-level work (launch apps, hotkeys, volume, media
                // keys...), delegate to the helper process instead of doing it
                // in-process — the helper runs in the user session:
                //   return await _ctx.InvokeHelperAsync(request, ct).ConfigureAwait(false);

                return ActionExecutionResult.Success($"template plugin handled '{request.Target}'");

            default:
                return ActionExecutionResult.Fail($"unsupported action kind: {request.Kind}");
        }
    }

    /// <summary>
    /// Called at agent shutdown. Release timers, files, sockets, event handlers.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------------
    // OPTIONAL: contribute sensors to the editor catalog.
    // Implement ISensorSource in addition to IDeckPlugin and the host will
    // merge your Catalog into GET /api/sensors and broadcast "catalog_updated".
    //
    // public sealed class TemplatePlugin : IDeckPlugin, ISensorSource
    // {
    //     public IReadOnlyList<SensorDefinition> Catalog { get; } =
    //     [
    //         new SensorDefinition(
    //             Key: "template_demo",          // unique key, bindable from Settings
    //             Label: "Template Demo",        // label shown in the UI
    //             Unit: "%",
    //             Min: 0, Max: 100,
    //             Category: "template"),
    //     ];
    //
    //     public event Action? CatalogChanged;   // raise it when Catalog changes
    // }
    // ---------------------------------------------------------------------
}