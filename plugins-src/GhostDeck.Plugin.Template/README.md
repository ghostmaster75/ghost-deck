# GhostDeck Plugin Template

A minimal, fully-commented template for third-party GhostDeck plugins.
Copy this folder, rename the project, and implement your plugin.

## How plugins work

- At startup the agent scans `{app}\plugins\*.dll` (`PluginHostManager.LoadAllAsync`).
- Every non-abstract type implementing `IDeckPlugin` is instantiated with its
  **parameterless constructor**.
- Each string in `SupportedKinds` becomes a dispatch target: a route in the
  Settings UI whose `kind` matches is routed to your plugin's `ExecuteAsync`.
- `IPluginHostContext` is the only API surface:

| Member | Purpose |
|---|---|
| `PublishState(key, value)` | Push a value to the UI. The deck only receives keys used as a tile `stateKey`; web/studio clients receive everything. |
| `Log(source, message)` | Write to `agent.log`. |
| `InvokeHelperAsync(request, ct)` | Delegate to the helper process (user session): app launch, hotkeys, volume, media keys. |
| `DataDir` | `%LOCALAPPDATA%\GhostDeck\data` — read/write plugin settings here. |
| `BaseDir` | Install folder — treat as read-only (agent is not elevated). |

Optional: implement `ISensorSource` to contribute entries to the sensor catalog
(`GET /api/sensors`, Settings tab bindings). See the commented block at the
bottom of `TemplatePlugin.cs`.

## Build

```powershell
dotnet build plugins-src\GhostDeck.Plugin.Template -c Release
```

Output: `bin\Release\net10.0\GhostDeck.Plugin.Template.dll`

## Install

1. Copy the DLL into `C:\Program Files\GhostDeck\plugins\` (admin rights required).
2. Restart the agent (it starts at logon; or run `GhostDeck.Agent.exe`).
3. Verify: `agent.log` contains
   `[plugin-host] loaded plugin 'template' (Template Plugin (guide))`.

## Test

1. Settings → add a route with kind `template` and any target (e.g. `hello`).
2. Bind the route to a deck button and press it.
3. The action result appears in the dashboard; the log line appears in `agent.log`.
4. The background loop publishes `template_counter` every 5 s — bind a tile's
   `stateKey` to it to see it on the deck.

## Rules and gotchas

- **`Id` must be unique and stable** — never change it after release.
- **Kinds are global**: if two plugins declare the same kind, the last registered
  wins (built-ins first, then DLLs alphabetically). An external plugin CAN
  override a built-in kind — pick a unique prefix.
- **Do NOT bundle `GhostDeck.Contracts.dll`** in the plugins folder: the agent's
  copy is used for dependency resolution. Build against the same repo version
  as the installed agent, or you risk `MissingMethodException`.
- **Honor the `CancellationToken`** in `StartBackgroundAsync` and catch
  `OperationCanceledException`.
- Plugins run **in-process inside the agent** (non-elevated). Anything needing
  the user session (launching apps, sending hotkeys) goes through
  `InvokeHelperAsync`.
- Keep `ExecuteAsync` fast; the deck is waiting for the result.

## Built-in plugins (for reference)

- `plugins-src\GhostDeck.Plugin.Commands` — small example: kind dispatch +
  helper delegation.
- `plugins-src\GhostDeck.Plugin.Telemetry` — large example: sensor ingestion,
  bindings, catalog, background loops.