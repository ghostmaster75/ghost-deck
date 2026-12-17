# GhostDeck

**Turn an ESP32-S3 touchscreen into a live control deck for your Windows PC.**

GhostDeck is a two-part system:

- **GhostDeck Agent** — a lightweight Windows service (.NET 10) that reads hardware
  sensors, hosts a web-based dashboard / deck builder, and routes actions (volume,
  media keys, hotkeys, app launches, URLs…) to your PC.
- **GhostDeck Firmware** — an LVGL-based UI for the **WT32-SC01 Plus** (ESP32-S3)
  that connects to the agent over WebSocket and renders your deck: gauges, bars,
  buttons, knobs, swipeable pages.

What you build in the agent's **Deck Builder** (pages, tiles, layouts, action
routers) is rendered **exactly** on the device screen — WYSIWYG.

> ⚠️ **Alpha software.** The project is functional and daily-drivable, but APIs,
> config format and the firmware protocol may still change. See
> [Known limitations](#known-limitations-alpha).

---

## Screenshots

| Deck Builder (design pages & tiles) | Settings (knobs, device, routes) |
|---|---|
| ![Deck Builder](docs/images/01-deck-builder.jpeg) | ![Settings](docs/images/02-settings.jpeg) |

| Installed Apps & Icons (one-click deck keys) |
|---|
| ![Apps](docs/images/03-apps.jpeg) |

---

## What it does

- **Live telemetry on-device**: CPU, RAM, GPU, temperatures (CPU package/Tctl,
  GPU core/hotspot/VRAM, motherboard/VRM, chipset, NVMe/SSD), power draw (CPU,
  GPU, system) and fan/pump RPM — streamed to the deck in real time.
- **Deck Builder**: a browser UI (`http://localhost:5189/`) to design pages and
  tiles (bars, arcs, gauges, labels, buttons), arrange them on a grid, and
  preview them before flashing anything.
- **Action routers**: map deck buttons / knob turns / knob presses to real PC
  actions — system volume, media keys, **recorded hotkeys** (e.g. `Ctrl+Shift+S`),
  launching apps, opening URLs, running shell commands, writing log lines.
- **Hotkey recorder**: press a key combo in the browser, it gets captured and
  replayed on the PC when you tap the deck button.
- **External telemetry push**: `POST /api/telemetry` lets scripts or tools
  (LibreHardwareMonitor, HWiNFO bridges, custom monitors) feed extra values.
- **Plugin system**: Commands and Telemetry plugins are built in; third-party
  plugins can be dropped into the `plugins\` folder — see
  [Plugin development](#plugin-development).
- **On-device WiFi setup**: the deck connects to your network from its own
  touchscreen — no reflash needed to change WiFi.

## Architecture

```
┌─────────────────────────┐        WebSocket + HTTP         ┌──────────────────────┐
│  WT32-SC01 Plus (ESP32) │ ◄────────────────────────────► │  GhostDeck Agent     │
│  LVGL deck UI (firmware)│        (token auth, :5189)     │  (.NET 10, Windows)  │
└─────────────────────────┘                                 │  ├─ Web UI / Builder │
                                                             │  ├─ Plugin host      │
                                                             │  └─ ghost-deck-helper│──► sensors
                                                             │     (LibreHardware-  │    (CPU/GPU/
                                                             │      Monitor +       │     RAM/temp/
                                                             │      BlackSharp)     │     RPM/W)
                                                             └──────────────────────┘
```

- The **agent** binds `0.0.0.0:5189` and serves the dashboard, the settings /
  deck-builder UI, the REST API and the WebSocket the deck connects to.
- A separate **helper** process (`ghost-deck-helper.exe`) does the hardware
  polling and streams telemetry to the agent over a named pipe.
- The **firmware** is a plain LVGL app: it fetches the page manifest from the
  agent, renders tiles, and sends input events back.

## Supported devices

| Component | Supported |
|---|---|
| Handheld / screen | **WT32-SC01 Plus** (ESP32-S3-WROVER-N16R2, 16 MB flash, 2 MB PSRAM, ST7796U 480×320 i80 panel, FT6336U capacitive touch) |
| Host OS | **Windows 10 / 11, x64** (agent runs as a normal user; sensors in a LocalSystem service) |

The firmware pin mapping is hardcoded for the WT32-SC01 Plus
(`firmware/wt32-sc01-plus/src/hal.cpp`). Other ESP32-S3 boards with a similar
i80 + I2C-touch layout can be ported by editing the pin definitions, but nothing
else is tested yet.

---

## Prerequisites

**For the Windows agent (prebuilt installer):** nothing — the installer bundles
the .NET 10 runtime (self-contained). You only need Windows 10/11 x64 and an
administrator account to install.

**For building from source:**

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (agent, helper, plugins).
- [PlatformIO](https://platformio.org/) (VS Code extension or CLI) for the firmware.
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) to build the installer.
- A USB cable; the board flashes on **COM3** by default (adjust if different).

## Installation (Windows agent)

1. Download `GhostDeck-Setup-1.0.0.exe` (or build it yourself — see
   [Building the installer](#building-the-installer)).
2. Run the installer **as administrator**. It installs to
   `C:\Program Files\GhostDeck` and, after install:
   - installs and starts the **`GhostDeckSensors`** service, reserves the HTTP URL
    and adds the firewall rules; the agent starts at every logon.
3. Open the dashboard: `http://localhost:5189/` — settings / deck builder:
   `http://localhost:5189/settings`.

Administrator rights are asked **only by the installer**. Hardware sensors are
read by the `GhostDeckSensors` service (LocalSystem), which publishes them on a
read-only named pipe; the agent starts at logon as a normal user.

For development run `GhostDeck.Sensors.exe --console` from an elevated terminal
(or install the service) and start the agent normally.

Hardware tuning is data, not code: see `profiles\*.json` next to the service.
Single sensors can be re-mapped from the Settings tab of the dashboard.

### Sensors show up a couple of minutes after boot

This is expected. The `GhostDeckSensors` service uses **delayed automatic start**,
because reading the motherboard chip too early can leave every fan at 0 RPM.

If you prefer not to wait, run this from an **administrator** PowerShell and reboot:

```powershell
sc.exe config GhostDeckSensors start= auto
```

If the fans then read 0, the service tries to reopen the sensors by itself (up to
5 times, see `sensors.log`). If they stay at 0, restore the default:

```powershell
sc.exe config GhostDeckSensors start= delayed-auto
```

Running the installer again restores the delayed start.

### The deck does not connect

Check that the Windows network is set to **Private**, and that third-party
antivirus or firewall software (Avast, for instance) treats it as trusted: their
firewall ignores the Windows rules added by the installer. The agent uses port
5189, TCP and UDP.

If the screen is off, the deck cannot reach the agent: touch it to wake it up.

### Several Windows accounts on the same PC

Each account runs its own agent with its own list of paired decks, and only one agent
at a time can own port 5189. A second one waits and takes over as soon as the first is
closed (sign out, or "Exit" from its tray icon). With fast user switching the first
agent stays alive, so quit it before using the deck from the other account.

The deck remembers up to 4 pairings. When the answering agent does not know it, it shows
the PIN screen: pair it from that account's dashboard (Settings, "Associa dispositivo").
The older pairings are kept, and the deck returns to them by itself.

**Uninstall** removes the agent, helper and sensor service; configuration data
(`data\`) is kept unless you tick the "delete configuration data" option.

## Firmware (WT32-SC01 Plus)

### Configure

Nothing to configure — the deck **auto-discovers** the agent on the LAN and is
then **paired with a PIN**.

On boot the deck broadcasts a UDP discovery message; the agent (listening on
UDP port 5189) replies with its IP and port, never with a token. A deck that is
not paired shows a PIN screen: on the PC open the dashboard, Settings, "Associa
dispositivo", and type the 6-digit PIN on the deck (valid 2 minutes, 5 attempts).
The agent then issues a token for that deck alone, which can be revoked from the
same page. The deck keeps its pairings in NVS, so subsequent boots connect
immediately, and it verifies the agent's identity at every discovery. If the
WebSocket drops for more than 20 s (e.g. the PC got a new DHCP address), the deck
re-discovers automatically.

If discovery fails (e.g. agent not running yet), the deck shows an
"Agent not found" screen with a **Retry** button.

### Build & flash

```bash
pio run -d firmware/wt32-sc01-plus            # build
pio run -d firmware/wt32-sc01-plus -t upload  # build + flash
```

Upload does **not** erase NVS, so your WiFi credentials survive reflash.

### First boot / WiFi

On first boot (or with no stored credentials) the deck shows an on-screen WiFi
setup: pick your network, type the password with the on-screen keyboard,
connect. Credentials are stored in NVS. To reconfigure WiFi later, use the
**WiFi Setup** button in the deck UI.

> Note: the ESP32-S3 is **2.4 GHz only** — make sure the agent's PC and the deck
> are on the same LAN (the deck cannot join a 5 GHz-only SSID).

---

## Web UI & Settings reference

The agent serves a single-page web UI at `http://localhost:5189/` with three
tabs. Everything you configure here is what the deck renders — there is no
separate device-side config.

### Tab 1 — Deck Builder

Design the pages and tiles that appear on the device.

![Deck Builder](docs/images/01-deck-builder.jpeg)

- **Deck Page** — dropdown listing all pages. Use **`+ Page`** to add, **`Del`**
  to remove the current page, **`Save Layout`** to persist the current page to
  the agent (the deck picks it up immediately). The **↑ / ↓** buttons next to the
  dropdown reorder the pages: the deck shows them in this order (the status page
  is always last).
- **Stage (grid canvas)** — the live preview of the selected page, laid out on an
  8-column grid.
  - **Drag a card** to move it, or drop it on another card to **swap** them.
  - **Drag the bottom-right corner** to resize a tile.
  - **Click an `lv_btn`** to test its bound action route.
  - **Arrow keys** `← ↑ → ↓` nudge the selected widget.
  - **`Ctrl+Z` / `Ctrl+Y`** undo / redo.
- **Widget Inspector (LVGL)** — edits the selected widget. Changes apply **live**
  (no Apply button). Sections:
  - **Identity** — `Widget ID`, `LVGL Widget` type (`lv_btn` Deck Key, `lv_bar`
    Progress Bar, `lv_arc` Radial Gauge, `lv_label` Value/Clock, `lv_led` Status
    Indicator), and `Header Label` (empty = hidden).
  - **Aspetto (Appearance)** — background color, accent color, text color (with
    an **Auto-contrasto** toggle), and corner radius (px).
  - **Palette Semantica** — semantic color palette; **Applica a tutti i widget**
    pushes it to every widget on the page.
  - **Testo & Font** — `Testo / Caption` (buttons), `Sensore` + `Unità` (for
    sensor-bound widgets), `Dimensione Font`, and text X/Y alignment.
  - **Icona & Azione** (buttons only) — `Icona Preset` (Play, Next, Mute, Bolt,
    App, Terminal, or none/custom), `Icona Size`, icon X/Y alignment, and
    `Route Azione` (the action route this button fires).
  - **Sensor range** — `Min` / `Max` bounds for bar/arc/gauge widgets.
  - **Posizione & Dimensione** — grid `Col`, `Row`, `ColSpan`, `RowSpan`.
  - **Toolbar** — `+ New Widget`, `Duplica`, `Undo`, `Redo`, `Remove`.

### Tab 2 — Installed Apps & Icons

Scan installed Windows programs and turn any of them into a deck key with its
real icon, in one click.

![Apps](docs/images/03-apps.jpeg)

- **Filter apps…** — live search box.
- **Rescan Programs** — re-scan the registry / Start Menu for installed apps and
  re-extract their icons.
- **Table** — `Icon`, `Program`, `Executable`, and an **`+ Add Deck Key`** action
  that creates an `lv_btn` tile (with launch route + extracted icon) on the
  current page.

### Tab 3 — Settings (Knobs, Device, Routes)

![Settings](docs/images/02-settings.jpeg)

#### Physical Knobs (Off by default)

- **Enable Physical Knobs** — master switch for knob support.
- **Enable Knob 1** / **Enable Knob 2** — enable each physical rotary encoder
  individually. When enabled, knob **turns** and knob **presses** emit events
  (`knob_1:rotate`, `knob_1:press`, …) that you bind to routes below.

#### Associate WT32-SC01 Device

Identifies and connects the deck device.

- **Device ID** — unique device identifier (e.g. `wt32-sc01-main`).
- **Device Name** — friendly name (e.g. `WT32-SC01 Ghost Deck`).
- **Transport** — how the agent talks to the device: `auto` (default), `serial`,
  `websocket`, or `http`.
- **Serial Port** — COM port for serial transport (e.g. `COM3`).
- **Baud** — serial baud rate (default `115200`).
- **Device IP** — the deck's IP address (used for `http`/direct transport).
- **Poll (ms)** — polling interval in milliseconds (default `1000`).

#### Action Routes

The routing table that maps device events to PC actions. Each row is
`source:action → kind`.

- **`+ Aggiungi rotta`** — open the route editor (see below).
- **Table columns** — `ON` (enable/disable the route), `Event Key`
  (`source:action`), `Kind`, `Target`, `Args`, and `Modifica` / `Elimina`
  (edit / delete).
- **Save Settings** — persist all settings on this tab.

**Route editor** (opened by `+ Aggiungi rotta` or `Modifica`):

- **Event Key (`sorgente:azione`)** — the event this route reacts to. The source
  is free-form but must match what the device sends: use **`tile`** for deck
  tiles, **`knob_1` / `knob_2`** for knobs. The firmware sends `source:action`
  separated by a colon (e.g. `tile:media_play`).
- **Kind** — what the route does:
  | Kind | Effect | Example Target |
  |---|---|---|
  | `volume` | System volume control | `master`, `mute` |
  | `media` | Media key | `play_pause`, `next`, `prev` |
  | `hotkey` | Replay a recorded key combo | `CTRL+SHIFT+S` |
  | `launch` | Launch an executable | `calc.exe`, `C:\Program Files\...` |
  | `url` | Open a URL in the default browser | `https://example.com` |
  | `shell` | Run a shell command | `notepad C:\temp\note.txt` |
  | `log` | Write a line to the agent log | `ping_from_sc01` |
  | `telemetry_refresh` | Force an immediate telemetry refresh | `now` |
- **Target** — the action's target (see table above). For `hotkey`, click
  **Registra tasti…** to open the recorder.
- **Args (opzionale)** — extra arguments passed to the action.
- **Rotta abilitata** — enable/disable this route.
- **OK / Annulla** — save or discard.

**Hotkey recorder** (opened by **Registra tasti…**): press a key combination in
the browser; it is captured automatically (modifiers alone are not enough — a
main key is required). **OK** saves it, **Annulla** discards. Note: Windows
global shortcuts (e.g. `Win+S`) are handled by the OS and can interrupt a
recording — the browser cannot block them.

---

### Tab 4 — Languages

The dashboard is available in Italian, English, French, German and Spanish. Until you pick a language it follows the browser (English if it is not available).

**Using a language.** Choose it in *Dashboard language* (or select it in the list and press *Use this language*). The dashboard reloads.

**Editing or creating a translation.** Select a language in the list, or press *+ New language* (you can start from an existing one). Each text is shown next to its English reference:

- `{name}`-style placeholders are highlighted and must be kept: the editor warns when one is lost or unknown.
- Texts you leave empty fall back to English, so a translation can be partial.
- Filters show the missing texts, the ones with warnings, the ones you changed, and the deck screen texts.
- *Save translation* writes a JSON file to `%LOCALAPPDATA%\GhostDeck\data\lang\<code>.json`. A file with the code of a built-in language replaces it (*Restore built-in* removes your copy). The built-in files are in `Ui\lang` next to the agent and are never modified.
- *Export JSON* / *Import JSON…* move translations between PCs. A file you write by hand only needs this shape (the order of the keys does not matter):

```json
{
  "_meta": { "code": "pt-BR", "name": "Português (Brasil)", "author": "you" },
  "strings": { "tab.settings": "Configurações", "msg.scanned": "{n} programas escaneados." }
}
```

HTML in a text is limited to `<b>`, `<strong>`, `<i>`, `<em>`, `<code>` and `<br>`; anything else is shown as plain text.

**Deck screen texts (`deck.*`).** The deck draws text with the fonts compiled into its firmware, which currently contain only plain ASCII (no accents, Cyrillic, Greek or CJK). The editor warns when such a text contains other characters; the deck will then show the English text instead of empty boxes. The current firmware does not read these texts yet. The labels of your own deck tiles are not translated: they stay as you type them.

## Building from source

### Agent / helper / plugins

Requires the **.NET 10 SDK**.

```powershell
dotnet build GhostDeck.sln -c Release
```

### Building the installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
# 1) self-contained publish (bundles the .NET runtime — no runtime needed on target)
dotnet publish src\GhostDeck.Agent\GhostDeck.Agent.csproj -c Release -r win-x64 --self-contained -o installer\publish

# 2) compile the installer (adjust the ISCC path to your Inno Setup install)
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\GhostDeck.iss
# → installer\output\GhostDeck-Setup-1.0.0.exe
```

### Firmware

See [Firmware](#firmware-wt32-sc01-plus) above.

## Plugin development

GhostDeck's built-in features (Commands, Telemetry) are themselves plugins. You
can write your own in C# and drop the compiled DLL into the `plugins\` folder —
no agent recompile needed. The agent scans that folder at startup and loads every
type implementing `IDeckPlugin`.

A plugin is a class with a **parameterless constructor**:

```csharp
public sealed class MyPlugin : IDeckPlugin
{
    public string Id => "myplugin";                 // unique, stable
    public string Name => "My Plugin";
    public IReadOnlyCollection<string> SupportedKinds { get; } = ["myplugin"];

    public Task InitializeAsync(IPluginHostContext ctx, CancellationToken ct) => Task.CompletedTask;
    public Task StartBackgroundAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest req, CancellationToken ct)
        => Task.FromResult(ActionExecutionResult.Success("ok"));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
```

- Each string in `SupportedKinds` becomes a route **kind** you can bind to deck
  buttons / knobs in the Settings UI.
- `IPluginHostContext` is the whole API surface: `PublishState` (push values to
  the deck/UI), `Log`, `InvokeHelperAsync` (delegate to the helper for app
  launches, hotkeys, volume, media keys…), and `DataDir` / `BaseDir`.
- Optionally implement `ISensorSource` to add entries to the sensor catalog.

**Start from the template** — a fully-commented, buildable skeleton with a
step-by-step build / install / test guide and a list of gotchas:
[`plugins-src/GhostDeck.Plugin.Template/README.md`](plugins-src/GhostDeck.Plugin.Template/README.md).

> Plugins run **in-process inside the (non-elevated) agent**. Anything needing the
> interactive user session (launching apps, sending hotkeys) must go through
> `InvokeHelperAsync`. Do **not** bundle `GhostDeck.Contracts.dll` with your
> plugin — the agent's copy is used for dependency resolution.

## Project layout

```
src/GhostDeck.Agent/        Windows agent: HTTP/WS server, web UI, plugin host, tray
src/GhostDeck.Helper/       Sensor poller (LibreHardwareMonitor + BlackSharp)
src/GhostDeck.Contracts/    Shared DTOs / constants
plugins-src/                Built-in plugins (Commands, Telemetry) + Plugin.Template (third-party skeleton)
firmware/wt32-sc01-plus/    PlatformIO project (LVGL 9.6 + LovyanGFX)
installer/                  Inno Setup script + post-install PowerShell
tools/GhostDeck.SimClient/  Simulated deck client for testing without hardware
assets/                     Icons
docs/images/                README screenshots
```

## Known limitations (alpha)

- Firmware targets **only** the WT32-SC01 Plus; pins are hardcoded.
- On a full power cycle the deck shows the splash **twice** (hardware power-ramp
  artifact); a reset shows it once. Cosmetic, accepted for now.
- Windows global shortcuts (e.g. `Shift+Win+S`) can interrupt a hotkey
  recording — the recorder hint warns about this.
- The agent is Windows-only; the deck needs the agent on the same LAN.
- Config format and the WS/HTTP protocol may change between alpha versions.

## License

GhostDeck is source-available under the [PolyForm Noncommercial License 1.0.0](LICENSE):

- **Free** for personal, hobby, educational, charitable, and government use — including modifying and distributing it, with or without changes.
- **Commercial use** (e.g. by a company, or inside a commercial product/service) requires a commercial license. Contact: **ghostmaster75@gmail.com**