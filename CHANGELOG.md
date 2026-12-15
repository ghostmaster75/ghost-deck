# Changelog

## [Unreleased]

## [1.0.1] - 2026-12-15

### Added
- Firmware: the deck turns its backlight off when the agent is unreachable for 30 s.
- PIN pairing: start it from the Settings tab, type the PIN on the deck. Each deck gets its own revocable token, limited to the deck endpoints; the token is kept in the deck's flash. A revoked deck returns to the PIN screen.
- The deck verifies the agent (HMAC proof in the discovery reply) before trusting its address.
- "Associa" button on the deck status page to pair again.
- A deck can hold up to 4 pairings (for instance one per Windows account on the same PC) and picks the one the answering agent knows. A rejected token never deletes a pairing.
- While the PIN screen is shown, the deck rejoins by itself when an agent that knows it comes back.
- `GhostDeck.Plugin.Template`: a commented, buildable skeleton and step-by-step guide for third-party plugin developers, plus a "Plugin development" section in the README.

### Security
- The installer no longer writes a fixed API token, and an agent whose token is the one that was once published replaces it with a random one at start-up.
- Requests from foreign web origins to the local API are rejected.
- The API token is no longer written to `agent.log`.

### Fixed
- Pairing the same deck twice listed it twice: the old entry is now replaced.
- A second agent (another Windows account) no longer gives up when port 5189 is taken: it waits and takes over once it is free.
- Motherboard fan speeds could read as zero (and fan controls stuck at 100%) when the GhostDeck Sensors service started before the SuperIO chip was ready. The service now starts as *delayed-automatic*, and if all board fans still read zero it re-opens the hardware driver with a bounded retry backoff (10/30/60/120/300 s).

## [1.0.0] - 2026-12-14

### ⚠️ Breaking changes
- Telemetry now requires the new **GhostDeck Sensors** Windows service. Reinstall with the new setup.
- The agent no longer runs elevated. Configuration, layout and logs moved from `<app>\data` to `%LOCALAPPDATA%\GhostDeck\data`. JSON files are copied once from the old folder next to the executable; if they are not found there, copy them manually.
- Removed the `system_power_w` and `system_current_a` sensors. `psu_*` sensors appear only with a supported digital PSU.
- Removed the Linux sensor path and the `nvidia-smi` fallback.
- Per-user installation is no longer offered.

### Added
- `GhostDeck.Sensors` service (LocalSystem) publishing readings on a read-only named pipe.
- Per-category sensor providers (CPU, GPU, motherboard, memory, storage, PSU).
- JSON hardware profiles (`profiles\*.json`).
- Dynamic sensor catalog, including every raw LibreHardwareMonitor sensor.
- Manual sensor binding from the Settings tab.
- RAM/DIMM temperatures, VRM temperature, per-disk and secondary GPU readings.
- `GET /api/sensors` and `POST /api/bindings` endpoints.
- Sensor service status in the dashboard header.
- Installer setup log (`setup.log`) and service health check at the end of installation.
- Build check for missing or outdated assemblies.

### Changed
- Administrator rights are requested only by the installer; the agent starts at logon as a normal user.
- Only the state keys used by tiles are sent to the deck.
- The installer reserves the HTTP URL and adds firewall rules (private and domain networks, local subnet only).

### Fixed
- Case fan, VRAM and CPU temperature values freezing after the first reading.
- GPU hot spot overwriting the GPU temperature.
- CPU clock reporting only the last core.
- Programs launched from the deck inheriting administrator rights.
- `/api/state` failing with HTTP 500 because of a mismatched `System.IO.Ports` version.
- HTTP 500 errors not being written to `agent.log`.
- Default Windows icon shown in the system tray.

### Known issues
- Motherboard fan speeds may read as zero.
