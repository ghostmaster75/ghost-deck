using System.Diagnostics;
using GhostDeck.Contracts;

namespace GhostDeck.Plugin.Commands;

public sealed class CommandsPlugin : IDeckPlugin
{
    private IPluginHostContext? _ctx;

    public string Id => "commands";
    public string Name => "Ghost Deck Commands, App Launchers, Hotkeys & Media";
    public IReadOnlyCollection<string> SupportedKinds { get; } = ["volume", "media", "hotkey", "launch", "url", "shell", "log"];

    public Task InitializeAsync(IPluginHostContext context, CancellationToken ct)
    {
        _ctx = context;
        return Task.CompletedTask;
    }

    public Task StartBackgroundAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest request, CancellationToken ct)
    {
        if (_ctx is null) return ActionExecutionResult.Fail("plugin not initialized");

        switch (request.Kind.ToLowerInvariant())
        {
            case "log":
                _ctx.Log("commands", $"target={request.Target} delta={request.Delta}");
                return ActionExecutionResult.Success($"logged {request.Target}");

            case "url":
                if (!Uri.TryCreate(request.Target, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return ActionExecutionResult.Fail("invalid http/https url");
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
                return ActionExecutionResult.Success($"opened {uri}");

            case "volume":
            case "media":
            case "hotkey":
            case "launch":
            case "shell":
                return await _ctx.InvokeHelperAsync(request, ct).ConfigureAwait(false);

            default:
                return ActionExecutionResult.Fail($"unsupported action kind: {request.Kind}");
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
