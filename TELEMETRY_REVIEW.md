# GhostDeck Telemetry Plugin — Code Review + Real-Hardware LHM Dump

Handoff document for Claude Code. Verdicts below were produced by reading
`plugins-src/GhostDeck.Plugin.Telemetry/TelemetryPlugin.cs` (1039 lines) and
cross-checking every claim against a **one-shot LibreHardwareMonitor dump captured
on the actual target machine**.

## Context

- **LHM version:** LibreHardwareMonitorLib `0.9.7-pre794`.
- **Test hardware:**
  - CPU: AMD Ryzen 9 9950X3D (`/amdcpu/0`, 123 sensors)
  - Board: ASUS ROG CROSSHAIR X870E HERO — `Sensors=0`, data lives in two sub-hardware:
    - SuperIO `Nuvoton NCT6701D` (`/lpc/nct6701d/0`, 25 sensors: fans, voltages, "Motherboard" temp)
    - EmbeddedController (`/lpc/ec`, 6 sensors: CPU / CPU Package / Motherboard / VRM / T Sensor temps + "CPU Optional Fan")
  - dGPU: NVIDIA GeForce RTX 5090 (`/gpu-nvidia/0`, 84 sensors)
  - iGPU: AMD Radeon(TM) Graphics (`/gpu-amd/0`, 31 sensors) — **two GPUs present**
  - RAM: 64 GB DDR2, 2 DIMMs populated (slots #1 and #3), each with a temperature sensor
  - Storage: 6 drives (2 NVMe + 4 SATA), each exposing a `Temperature` sensor
- **Locale warning:** LHM sensor names are **partially localized in Italian** on this
  machine. DIMM sensors read `Potenza totale`, `Capacità`, `Risoluzione del sensore di
  temperatura`, Italian timing names, etc. Any English-only `name.Contains(...)` matching
  is locale-fragile (see New Finding F).
- The dump is **raw LHM data** (hardware / sensor type / name / id / raw value). It is
  independent of the plugin's mapping logic, so it is valid evidence even though the
  currently-installed agent DLL is stale (see New Finding K).

---

## Verdicts on the original 10 claims

### 1. "No RAM temperature in catalog" — CONFIRMED (gap), data exists
Catalog (lines 74–131) has no `ram_temp_c`. The dump shows the data **is** available:
`[Memory] 'CMH64GX5M2B6000Z30'` → `Temperature | 'DIMM #1' | Raw=43.5` and
`'DIMM #3' | Raw=42.25`. Opportunity: add `ram_temp_c = max(DIMM temps)`.

### 2. "CPU fan matched by name only" — CONFIRMED + a real overwrite bug
Fan mapping (lines 706–721). Dump fans: SuperIO `CPU Fan`=1430, `Chassis Fan #1..#4`=443/1258/1095/767,
`Water Pump`=0, `AIO Pump`=2777; EC `CPU Optional Fan`=0.
- `CPU Fan` contains "cpu" → `fan_cpu_rpm=1430` (SuperIO visited first).
- **EC `CPU Optional Fan` (0 RPM, empty header) also contains "cpu" → overwrites `fan_cpu_rpm=0`**
  (EC is visited after SuperIO, lines 569–574). Final `fan_cpu_rpm=0`.
  This corrects the earlier belief that "fan_cpu_rpm=0 is genuine zero-RPM" — it is a mapping bug.
- `Water Pump`(0) and `AIO Pump`(2777) both hit `pump/aio → pump_rpm`; last wins = 2777 (works, but order-fragile).

### 3. "PSU/system power + GPU ratchet" — PARTIALLY CONFIRMED
- **No `Psu` hardware exists** in the dump → `psu_power_w` (line 683) is never set (dead key).
- **`system_power_w` is set to a nonsense value** by the Italian DIMM sensor `Potenza totale`
  (1.375 W / 1.25 W): `"potenza totale".Contains("total")` is true → line 685 fires → `system_power_w≈1.25`.
  There is no real system-power sensor on this board.
- GPU ratchet (lines 676–681): `GPU Package`=57.4 W wins via the `Contains("package")` unconditional
  override, even though `12VHPWR Connector`=59.1 W is higher. Works as intended.

### 4. "ContainsKey freeze" — CONFIRMED (mechanism), low impact here
`_latestValues` (line 30) is never cleared. Case fans (lines 717–720) and the nvidia-smi fallbacks
(846–861) are guarded by `!ContainsKey` → frozen after first cycle. On this machine case fans are
stable anyway, so impact is low, but the freeze is real.

### 5. "Tctl fallback sticks" — mechanism CONFIRMED, but it never fires here
- EC `CPU Package`=61 sets `cpu_temp_c` (line 657–661) → the Tctl fallback (578–582) is skipped. Good.
- `cpu_tctl_c`: `Core (Tctl/Tdie)`=61.6 is **overwritten** by later `CCD1/CCD2/CCDs Max/CCDs Average (Tdie)`
  sensors (all contain "tdie", line 631) → final `cpu_tctl_c=45.9` (CCDs Average), order-dependent.
  The representative package Tctl (61.6) is lost.

### 6. "SuperIO branch never fires" — CONFIRMED
Motherboard has `Sensors=0`; all board sensors live in SuperIO / EC sub-hardware with their **own**
`HardwareType` (`SuperIO`, `EmbeddedController`). The `HardwareType.Motherboard` branch (645–652)
never executes. Consequence: **`mobo_temp_c`, `chipset_temp_c`, `water_temp_c`, `case_temp_c` are never
set** on this machine. SuperIO `Motherboard`=32 °C matches no generic branch (657–670) and is dropped.

### 7. "LHM RAM GB-vs-bytes" — REFUTED (code is correct), but a new ordering bug exists
Dump `/ram` (Total Memory): `Memory Used`=32,967,740,000 → **bytes**, not GB. The code's
`/1024³` (lines 744/747) is correct → `ram_used_gb≈30.7`.
**New issue:** `/vram` (Virtual Memory) and `/ram` (Total Memory) are **both** `HardwareType.Memory`
and both expose `Memory Used` / `Memory Available`. Correct values only result because `/ram` is
iterated **after** `/vram` (order-dependent). If order flipped, `ram_used_gb` would be 68 GB (virtual).

### 8. "VRAM SmallData" — REFUTED
`SmallData` is not in the 0.9.7-pre794 `SensorType` enum; VRAM uses `SensorType.Data` (752–757).
Dump: `GPU Memory Used`=33,882,200,000 bytes → `/1024²` = 32313 MB (correct for a 32 GB 5090),
`gpu_vram_pct≈99.1`.
**Fragility:** `D3D Shared Memory Used` also `Contains("memory used")` → temporarily sets
`vramUsedMb=2578`; only correct because `GPU Memory Used` is iterated last. Match the exact
`gpu memory used/total` instead of a loose substring.

### 9. "Hotspot space" — CONFIRMED (real bug)
Dump: `GPU Hot Spot`=48.4 and `GPU Hot Spot #1..#6`. Lowercased `"gpu hot spot"` does **not**
contain `"hotspot"` (no space) → line 638 fails → all fall to `else → gpu_temp` (line 643).
Final `gpu_temp=48.4` (the hotspot), **overwriting** the real `GPU Core`=43.0. `gpu_hotspot_c`
(catalog line 97) is **never set**. Fix: match `"hot spot"` (and/or normalize spaces).

### 10. "CPU clock last-core-wins" — CONFIRMED, and worse than described
Per-core `Core #1..#16` **and** their `(Effective)` variants all contain "core" → `cpu_freq_mhz`
(lines 724–726). The last matching sensor in array order is `Core #16 (Effective)`=**72.5 MHz**.
So `cpu_freq_mhz=72.5` (nonsense). LHM already provides `Cores (Average)`=5308 — the code should
use it (match `"average"` and exclude `"(effective)"`), or take the max of core clocks.

---

## New findings from the dump (not in the original review)

- **A. EC `CPU Optional Fan` (0 RPM) overwrites `fan_cpu_rpm`** — see claim 2. This is the actual
  cause of the observed `fan_cpu_rpm=0`.
- **B. Two GPUs (iGPU AMD + RTX 5090)** — already handled correctly: `isTargetGpu` (lines 606–613)
  prefers `GpuNvidia` when present, so iGPU sensors are skipped. No change needed.
- **C. `Cores (Average)`=5308 exists but is ignored** — see claim 10.
- **D. DIMM temperatures exist (43.5 / 42.25 °C)** but there is no `ram_temp_c` — see claim 1.
- **E. No `Psu` hardware; `system_power_w` falsely set by Italian `Potenza totale`** — see claim 3.
- **F. Italian localization breaks English name matching** — DIMM sensors are Italian
  (`Potenza totale`, `Capacità`, …). The concrete bug is `Potenza totale → system_power_w`. Any
  rewrite should either normalize/translate or match on sensor `Id`/type rather than name where possible.
- **G. `ssd_temp_c` is ambiguous with 6 drives** — every Storage device sets it (line 653–655, no
  guard), last wins → `33 °C` from an old HDD (`ST3500418AS`), while the NVMe `CT1000T705SSD3`=57 °C.
  Decide policy (hottest? NVMe only? per-drive keys?).
- **H. `/vram` vs `/ram` ordering dependence** — see claim 7.
- **I. VRAM `"memory used"` substring fragility** — see claim 8.
- **J. `psu_12v_a` gets the GPU's 12VHPWR connector current (4.84 A)**, not a PSU 12 V rail
  (no `Psu` hardware). `n.Contains("12v")` (line 694) matches `12VHPWR ...`. Mislabel.
- **K. Installed agent DLL is stale** — it publishes `ram_mb`/`ram_pct` while the source uses
  `ram_used_gb`/`ram_total_gb`. Rebuild + reinstall after the mapping rewrite so the running agent
  matches the reviewed source.

---

## Suggested fix priorities

1. **Hotspot** (claim 9): match `"hot spot"`; keep `gpu_temp` = `GPU Core` only.
2. **CPU clock** (claim 10): use `Cores (Average)` (exclude `(effective)`), or max of cores.
3. **fan_cpu_rpm** (claim 2 / A): ignore EC `CPU Optional Fan` (or require the fan to be non-zero /
   prefer SuperIO); guard against 0-RPM overwrite.
4. **system_power_w / psu_power_w** (claim 3 / E / F): don't let `Potenza totale` match; drop or
   re-source these keys when no `Psu`/system sensor exists.
5. **Motherboard temps** (claim 6): add SuperIO/EC branches so `mobo_temp_c` (and optionally
   `chipset/water/case`) get set from `Nuvoton`/`EC` sensors.
6. **RAM** (claim 7 / H): explicitly select `/ram` (physical) over `/vram` (virtual), e.g. by `Id`.
7. **VRAM** (claim 8 / I): match exact `gpu memory used/total`.
8. **ssd_temp_c** (G): define a policy for multiple drives.
9. **ram_temp_c** (claim 1 / D): add `max(DIMM temps)`.
10. **cpu_tctl_c** (claim 5): prefer `Core (Tctl/Tdie)` over CCD averages if that is the intended value.

---

## Full one-shot LHM dump (captured on target hardware)
[2026-12-14 02:23:57.563] === ONE-SHOT LHM DUMP (HardwareCount=14) ===
  [Motherboard] 'ASUS ROG CROSSHAIR X870E HERO' Id=/motherboard Sensors=0 SubHW=2
      [SuperIO] 'Nuvoton NCT6701D' Id=/lpc/nct6701d/0 Sensors=25 SubHW=0
        - Control | 'Chassis Fan #1' | Id=/lpc/nct6701d/0/control/0 | Raw=38.039
        - Control | 'CPU Fan' | Id=/lpc/nct6701d/0/control/1 | Raw=38.039
        - Control | 'Chassis Fan #2' | Id=/lpc/nct6701d/0/control/2 | Raw=38.039
        - Control | 'Chassis Fan #3' | Id=/lpc/nct6701d/0/control/3 | Raw=38.039
        - Control | 'Chassis Fan #4' | Id=/lpc/nct6701d/0/control/4 | Raw=52.157
        - Control | 'Water Pump' | Id=/lpc/nct6701d/0/control/5 | Raw=100
        - Control | 'AIO Pump' | Id=/lpc/nct6701d/0/control/6 | Raw=100
        - Voltage | 'Vcore' | Id=/lpc/nct6701d/0/voltage/0 | Raw=1.176
        - Voltage | '+5V' | Id=/lpc/nct6701d/0/voltage/1 | Raw=5
        - Voltage | 'AVSB' | Id=/lpc/nct6701d/0/voltage/2 | Raw=3.392
        - Voltage | '+3.3V' | Id=/lpc/nct6701d/0/voltage/3 | Raw=3.36
        - Voltage | '+12V' | Id=/lpc/nct6701d/0/voltage/4 | Raw=12.288
        - Voltage | 'Voltage #6' | Id=/lpc/nct6701d/0/voltage/5 | Raw=0.984
        - Voltage | 'Voltage #7' | Id=/lpc/nct6701d/0/voltage/6 | Raw=1.112
        - Voltage | '+3V Standby' | Id=/lpc/nct6701d/0/voltage/7 | Raw=3.392
        - Voltage | 'CPU Termination' | Id=/lpc/nct6701d/0/voltage/9 | Raw=1.68
        - Voltage | 'CPU VDDIO Memory' | Id=/lpc/nct6701d/0/voltage/10 | Raw=1.056
        - Temperature | 'Motherboard' | Id=/lpc/nct6701d/0/temperature/2 | Raw=32
        - Fan | 'Chassis Fan #1' | Id=/lpc/nct6701d/0/fan/0 | Raw=443.35
        - Fan | 'CPU Fan' | Id=/lpc/nct6701d/0/fan/1 | Raw=1430.085
        - Fan | 'Chassis Fan #2' | Id=/lpc/nct6701d/0/fan/2 | Raw=1258.155
        - Fan | 'Chassis Fan #3' | Id=/lpc/nct6701d/0/fan/3 | Raw=1095.779
        - Fan | 'Chassis Fan #4' | Id=/lpc/nct6701d/0/fan/4 | Raw=767.046
        - Fan | 'Water Pump' | Id=/lpc/nct6701d/0/fan/5 | Raw=0
        - Fan | 'AIO Pump' | Id=/lpc/nct6701d/0/fan/6 | Raw=2777.778
      [EmbeddedController] 'Embedded Controller' Id=/lpc/ec Sensors=6 SubHW=0
        - Temperature | 'CPU' | Id=/lpc/ec/temperature/0 | Raw=50
        - Temperature | 'CPU Package' | Id=/lpc/ec/temperature/1 | Raw=61
        - Temperature | 'Motherboard' | Id=/lpc/ec/temperature/2 | Raw=32
        - Temperature | 'VRM' | Id=/lpc/ec/temperature/3 | Raw=46
        - Temperature | 'T Sensor' | Id=/lpc/ec/temperature/4 | Raw=-60
        - Fan | 'CPU Optional Fan' | Id=/lpc/ec/fan/0 | Raw=0
  [Cpu] 'AMD Ryzen 9 9950X3D' Id=/amdcpu/0 Sensors=123 SubHW=0
    - Load | 'CPU Core #1' | Id=/amdcpu/0/load/2 | Raw=3.33
    - Load | 'CPU Core #2' | Id=/amdcpu/0/load/3 | Raw=7.14
    - Load | 'CPU Core #3' | Id=/amdcpu/0/load/4 | Raw=1.43
    - Load | 'CPU Core #4' | Id=/amdcpu/0/load/5 | Raw=1.43
    - Load | 'CPU Core #5' | Id=/amdcpu/0/load/6 | Raw=2.4
    - Load | 'CPU Core #6' | Id=/amdcpu/0/load/7 | Raw=0.48
    - Load | 'CPU Core #7' | Id=/amdcpu/0/load/8 | Raw=0.96
    - Load | 'CPU Core #8' | Id=/amdcpu/0/load/9 | Raw=1.92
    - Load | 'CPU Core #9' | Id=/amdcpu/0/load/10 | Raw=1.44
    - Load | 'CPU Core #10' | Id=/amdcpu/0/load/11 | Raw=0.96
    - Load | 'CPU Core #11' | Id=/amdcpu/0/load/12 | Raw=0.95
    - Load | 'CPU Core #12' | Id=/amdcpu/0/load/13 | Raw=1.92
    - Load | 'CPU Core #13' | Id=/amdcpu/0/load/14 | Raw=0.97
    - Load | 'CPU Core #14' | Id=/amdcpu/0/load/15 | Raw=0.48
    - Load | 'CPU Core #15' | Id=/amdcpu/0/load/16 | Raw=13.81
    - Load | 'CPU Core #16' | Id=/amdcpu/0/load/17 | Raw=31.9
    - Load | 'CPU Core #17' | Id=/amdcpu/0/load/18 | Raw=10.95
    - Load | 'CPU Core #18' | Id=/amdcpu/0/load/19 | Raw=12.86
    - Load | 'CPU Core #19' | Id=/amdcpu/0/load/20 | Raw=3.33
    - Load | 'CPU Core #20' | Id=/amdcpu/0/load/21 | Raw=5.71
    - Load | 'CPU Core #21' | Id=/amdcpu/0/load/22 | Raw=0.95
    - Load | 'CPU Core #22' | Id=/amdcpu/0/load/23 | Raw=1.9
    - Load | 'CPU Core #23' | Id=/amdcpu/0/load/24 | Raw=1.9
    - Load | 'CPU Core #24' | Id=/amdcpu/0/load/25 | Raw=2.86
    - Load | 'CPU Core #25' | Id=/amdcpu/0/load/26 | Raw=8.1
    - Load | 'CPU Core #26' | Id=/amdcpu/0/load/27 | Raw=5.71
    - Load | 'CPU Core #27' | Id=/amdcpu/0/load/28 | Raw=7.62
    - Load | 'CPU Core #28' | Id=/amdcpu/0/load/29 | Raw=20.95
    - Load | 'CPU Core #29' | Id=/amdcpu/0/load/30 | Raw=0.95
    - Load | 'CPU Core #30' | Id=/amdcpu/0/load/31 | Raw=1.43
    - Load | 'CPU Core #31' | Id=/amdcpu/0/load/32 | Raw=0.96
    - Load | 'CPU Core #32' | Id=/amdcpu/0/load/33 | Raw=0.48
    - Load | 'CPU Total' | Id=/amdcpu/0/load/0 | Raw=4.94
    - Load | 'CPU Core Max' | Id=/amdcpu/0/load/1 | Raw=31.9
    - Power | 'Package' | Id=/amdcpu/0/power/0 | Raw=93.697
    - Clock | 'Cores (Average)' | Id=/amdcpu/0/clock/1 | Raw=5308
    - Clock | 'Cores (Average Effective)' | Id=/amdcpu/0/clock/2 | Raw=269
    - Clock | 'Core #1' | Id=/amdcpu/0/clock/3 | Raw=5445
    - Clock | 'Core #1 (Effective)' | Id=/amdcpu/0/clock/4 | Raw=241.5
    - Factor | 'Core #1' | Id=/amdcpu/0/factor/0 | Raw=54.451
    - Power | 'Core #1 (SMU)' | Id=/amdcpu/0/power/1 | Raw=3.124
    - Voltage | 'Core #1 VID' | Id=/amdcpu/0/voltage/3 | Raw=0.175
    - Clock | 'Core #2' | Id=/amdcpu/0/clock/5 | Raw=5094
    - Clock | 'Core #2 (Effective)' | Id=/amdcpu/0/clock/6 | Raw=43
    - Factor | 'Core #2' | Id=/amdcpu/0/factor/1 | Raw=54.451
    - Power | 'Core #2 (SMU)' | Id=/amdcpu/0/power/2 | Raw=2.434
    - Voltage | 'Core #2 VID' | Id=/amdcpu/0/voltage/4 | Raw=0.175
    - Clock | 'Core #3' | Id=/amdcpu/0/clock/7 | Raw=5445
    - Clock | 'Core #3 (Effective)' | Id=/amdcpu/0/clock/8 | Raw=65.5
    - Factor | 'Core #3' | Id=/amdcpu/0/factor/2 | Raw=54.451
    - Power | 'Core #3 (SMU)' | Id=/amdcpu/0/power/3 | Raw=2.513
    - Voltage | 'Core #3 VID' | Id=/amdcpu/0/voltage/5 | Raw=0.175
    - Clock | 'Core #4' | Id=/amdcpu/0/clock/9 | Raw=5213
    - Clock | 'Core #4 (Effective)' | Id=/amdcpu/0/clock/10 | Raw=62
    - Factor | 'Core #4' | Id=/amdcpu/0/factor/3 | Raw=54.451
    - Power | 'Core #4 (SMU)' | Id=/amdcpu/0/power/4 | Raw=2.493
    - Voltage | 'Core #4 VID' | Id=/amdcpu/0/voltage/6 | Raw=0.144
    - Clock | 'Core #5' | Id=/amdcpu/0/clock/11 | Raw=5107
    - Clock | 'Core #5 (Effective)' | Id=/amdcpu/0/clock/12 | Raw=36
    - Factor | 'Core #5' | Id=/amdcpu/0/factor/4 | Raw=54.451
    - Power | 'Core #5 (SMU)' | Id=/amdcpu/0/power/5 | Raw=2.444
    - Voltage | 'Core #5 VID' | Id=/amdcpu/0/voltage/7 | Raw=0.144
    - Clock | 'Core #6' | Id=/amdcpu/0/clock/13 | Raw=5102
    - Clock | 'Core #6 (Effective)' | Id=/amdcpu/0/clock/14 | Raw=40
    - Factor | 'Core #6' | Id=/amdcpu/0/factor/5 | Raw=54.451
    - Power | 'Core #6 (SMU)' | Id=/amdcpu/0/power/6 | Raw=2.427
    - Voltage | 'Core #6 VID' | Id=/amdcpu/0/voltage/8 | Raw=0.144
    - Clock | 'Core #7' | Id=/amdcpu/0/clock/15 | Raw=5423
    - Clock | 'Core #7 (Effective)' | Id=/amdcpu/0/clock/16 | Raw=40
    - Factor | 'Core #7' | Id=/amdcpu/0/factor/6 | Raw=54.451
    - Power | 'Core #7 (SMU)' | Id=/amdcpu/0/power/7 | Raw=2.429
    - Voltage | 'Core #7 VID' | Id=/amdcpu/0/voltage/9 | Raw=0.144
    - Clock | 'Core #8' | Id=/amdcpu/0/clock/17 | Raw=5445
    - Clock | 'Core #8 (Effective)' | Id=/amdcpu/0/clock/18 | Raw=1202
    - Factor | 'Core #8' | Id=/amdcpu/0/factor/7 | Raw=54.451
    - Power | 'Core #8 (SMU)' | Id=/amdcpu/0/power/8 | Raw=4.974
    - Voltage | 'Core #8 VID' | Id=/amdcpu/0/voltage/10 | Raw=0.144
    - Clock | 'Core #9' | Id=/amdcpu/0/clock/19 | Raw=5490
    - Clock | 'Core #9 (Effective)' | Id=/amdcpu/0/clock/20 | Raw=691.5
    - Factor | 'Core #9' | Id=/amdcpu/0/factor/8 | Raw=54.901
    - Power | 'Core #9 (SMU)' | Id=/amdcpu/0/power/9 | Raw=4.053
    - Voltage | 'Core #9 VID' | Id=/amdcpu/0/voltage/11 | Raw=0.144
    - Clock | 'Core #10' | Id=/amdcpu/0/clock/21 | Raw=5315
    - Clock | 'Core #10 (Effective)' | Id=/amdcpu/0/clock/22 | Raw=226.5
    - Factor | 'Core #10' | Id=/amdcpu/0/factor/9 | Raw=54.901
    - Power | 'Core #10 (SMU)' | Id=/amdcpu/0/power/10 | Raw=3.108
    - Voltage | 'Core #10 VID' | Id=/amdcpu/0/voltage/12 | Raw=0.144
    - Clock | 'Core #11' | Id=/amdcpu/0/clock/23 | Raw=5108
    - Clock | 'Core #11 (Effective)' | Id=/amdcpu/0/clock/24 | Raw=162.5
    - Factor | 'Core #11' | Id=/amdcpu/0/factor/10 | Raw=54.901
    - Power | 'Core #11 (SMU)' | Id=/amdcpu/0/power/11 | Raw=2.981
    - Voltage | 'Core #11 VID' | Id=/amdcpu/0/voltage/13 | Raw=0.144
    - Clock | 'Core #12' | Id=/amdcpu/0/clock/25 | Raw=5339
    - Clock | 'Core #12 (Effective)' | Id=/amdcpu/0/clock/26 | Raw=131
    - Factor | 'Core #12' | Id=/amdcpu/0/factor/11 | Raw=54.751
    - Power | 'Core #12 (SMU)' | Id=/amdcpu/0/power/12 | Raw=2.836
    - Voltage | 'Core #12 VID' | Id=/amdcpu/0/voltage/14 | Raw=0.144
    - Clock | 'Core #13' | Id=/amdcpu/0/clock/27 | Raw=5475
    - Clock | 'Core #13 (Effective)' | Id=/amdcpu/0/clock/28 | Raw=393.5
    - Factor | 'Core #13' | Id=/amdcpu/0/factor/12 | Raw=54.751
    - Power | 'Core #13 (SMU)' | Id=/amdcpu/0/power/13 | Raw=3.406
    - Voltage | 'Core #13 VID' | Id=/amdcpu/0/voltage/15 | Raw=0.144
    - Clock | 'Core #14' | Id=/amdcpu/0/clock/29 | Raw=5475
    - Clock | 'Core #14 (Effective)' | Id=/amdcpu/0/clock/30 | Raw=807
    - Factor | 'Core #14' | Id=/amdcpu/0/factor/13 | Raw=54.751
    - Power | 'Core #14 (SMU)' | Id=/amdcpu/0/power/14 | Raw=4.514
    - Voltage | 'Core #14 VID' | Id=/amdcpu/0/voltage/16 | Raw=0.144
    - Clock | 'Core #15' | Id=/amdcpu/0/clock/31 | Raw=5190
    - Clock | 'Core #15 (Effective)' | Id=/amdcpu/0/clock/32 | Raw=90
    - Factor | 'Core #15' | Id=/amdcpu/0/factor/14 | Raw=54.751
    - Power | 'Core #15 (SMU)' | Id=/amdcpu/0/power/15 | Raw=2.733
    - Voltage | 'Core #15 VID' | Id=/amdcpu/0/voltage/17 | Raw=0.144
    - Clock | 'Core #16' | Id=/amdcpu/0/clock/33 | Raw=5259
    - Clock | 'Core #16 (Effective)' | Id=/amdcpu/0/clock/34 | Raw=72.5
    - Factor | 'Core #16' | Id=/amdcpu/0/factor/15 | Raw=54.751
    - Power | 'Core #16 (SMU)' | Id=/amdcpu/0/power/16 | Raw=2.676
    - Voltage | 'Core #16 VID' | Id=/amdcpu/0/voltage/18 | Raw=0.144
    - Temperature | 'Core (Tctl/Tdie)' | Id=/amdcpu/0/temperature/2 | Raw=61.625
    - Temperature | 'CCD1 (Tdie)' | Id=/amdcpu/0/temperature/19 | Raw=45.375
    - Temperature | 'CCD2 (Tdie)' | Id=/amdcpu/0/temperature/20 | Raw=46.5
    - Temperature | 'CCDs Max (Tdie)' | Id=/amdcpu/0/temperature/21 | Raw=46.5
    - Temperature | 'CCDs Average (Tdie)' | Id=/amdcpu/0/temperature/22 | Raw=45.938
    - Clock | 'Bus Speed' | Id=/amdcpu/0/clock/0 | Raw=99.998
  [Memory] 'Virtual Memory' Id=/vram Sensors=3 SubHW=0
    - Data | 'Memory Used' | Id=/vram/data/2 | Raw=73044740000
    - Data | 'Memory Available' | Id=/vram/data/3 | Raw=59749820000
    - Load | 'Memory' | Id=/vram/load/1 | Raw=55.006
  [Memory] 'Total Memory' Id=/ram Sensors=3 SubHW=0
    - Data | 'Memory Used' | Id=/ram/data/0 | Raw=32967740000
    - Data | 'Memory Available' | Id=/ram/data/1 | Raw=33254820000
    - Load | 'Memory' | Id=/ram/load/0 | Raw=49.783
  [Memory] 'CMH64GX5M2B6000Z30' Id=/memory/dimm/1 Sensors=26 SubHW=0
    - Temperature | 'DIMM #1' | Id=/memory/dimm/1/temperature/0 | Raw=43.5
    - Temperature | 'Risoluzione del sensore di temperatura' | Id=/memory/dimm/1/temperature/1 | Raw=0.25
    - Temperature | 'Limite inferiore del sensore termico' | Id=/memory/dimm/1/temperature/2 | Raw=0
    - Temperature | 'Limite superiore del sensore termico' | Id=/memory/dimm/1/temperature/3 | Raw=55
    - Temperature | 'Limite critico inferiore del sensore termico' | Id=/memory/dimm/1/temperature/4 | Raw=0
    - Temperature | 'Limite critico superiore del sensore termico' | Id=/memory/dimm/1/temperature/5 | Raw=85
    - Voltage | 'VDD (SWA) Voltaggio' | Id=/memory/dimm/1/voltage/200 | Raw=1.395
    - Power | 'Potenza totale' | Id=/memory/dimm/1/power/206 | Raw=1.375
    - Timing | 'Base temporale media' | Id=/memory/dimm/1/timing/41 | Raw=1
    - Timing | 'Base temporale precisa' | Id=/memory/dimm/1/timing/42 | Raw=0.001
    - Timing | 'Tempo di ciclo minimo' | Id=/memory/dimm/1/timing/20 | Raw=0.416
    - Timing | 'Tempo di ciclo massimo' | Id=/memory/dimm/1/timing/21 | Raw=1.01
    - Timing | 'Tempo minimo di latenza CAS' | Id=/memory/dimm/1/timing/22 | Raw=16.666
    - Timing | 'Tempo minimo di ripristino della scrittura' | Id=/memory/dimm/1/timing/34 | Raw=30
    - Timing | 'Tempo di ritardo minimo da RAS a CAS' | Id=/memory/dimm/1/timing/23 | Raw=16.666
    - Timing | 'Tempo minimo di ritardo precarica riga' | Id=/memory/dimm/1/timing/24 | Raw=16.666
    - Timing | 'Tempo minimo di ritardo dall'attivazione alla precarica' | Id=/memory/dimm/1/timing/25 | Raw=32
    - Timing | 'Tempo minimo di ritardo di aggiornamento da attivo ad attivo' | Id=/memory/dimm/1/timing/26 | Raw=48.666
    - Timing | 'Tempo minimo di ritardo del ripristino dell'aggiornamento 1' | Id=/memory/dimm/1/timing/27 | Raw=295
    - Timing | 'Tempo minimo di ritardo del ripristino dell'aggiornamento 2' | Id=/memory/dimm/1/timing/28 | Raw=160
    - Timing | 'Tempo di ripristino dell'aggiornamento della stessa banca' | Id=/memory/dimm/1/timing/37 | Raw=130
    - Timing | 'Tempo di ripristino dell'aggiornamento normale (3DS, rango logico diverso)' | Id=/memory/dimm/1/timing/38 | Raw=0
    - Timing | 'Tempo di ripristino dell'aggiornamento a granularità fine (3DS, rango logico diverso)' | Id=/memory/dimm/1/timing/39 | Raw=0
    - Timing | 'Tempo di ripristino dell'aggiornamento della stessa banca (3DS, rango logico diverso)' | Id=/memory/dimm/1/timing/40 | Raw=0
    - Data | 'Capacità' | Id=/memory/dimm/1/data/50 | Raw=68719480000
    - Voltage | 'VDDQ (SWB) Voltaggio' | Id=/memory/dimm/1/voltage/201 | Raw=1.41
  [Memory] 'CMH64GX5M2B6000Z30' Id=/memory/dimm/3 Sensors=26 SubHW=0
    - Temperature | 'DIMM #3' | Id=/memory/dimm/3/temperature/0 | Raw=42.25
    - Temperature | 'Risoluzione del sensore di temperatura' | Id=/memory/dimm/3/temperature/1 | Raw=0.25
    - Temperature | 'Limite inferiore del sensore termico' | Id=/memory/dimm/3/temperature/2 | Raw=0
    - Temperature | 'Limite superiore del sensore termico' | Id=/memory/dimm/3/temperature/3 | Raw=55
    - Temperature | 'Limite critico inferiore del sensore termico' | Id=/memory/dimm/3/temperature/4 | Raw=0
    - Temperature | 'Limite critico superiore del sensore termico' | Id=/memory/dimm/3/temperature/5 | Raw=85
    - Voltage | 'VDD (SWA) Voltaggio' | Id=/memory/dimm/3/voltage/200 | Raw=1.395
    - Power | 'Potenza totale' | Id=/memory/dimm/3/power/206 | Raw=1.25
    - Timing | 'Base temporale media' | Id=/memory/dimm/3/timing/41 | Raw=1
    - Timing | 'Base temporale precisa' | Id=/memory/dimm/3/timing/42 | Raw=0.001
    - Timing | 'Tempo di ciclo minimo' | Id=/memory/dimm/3/timing/20 | Raw=0.416
    - Timing | 'Tempo di ciclo massimo' | Id=/memory/dimm/3/timing/21 | Raw=1.01
    - Timing | 'Tempo minimo di latenza CAS' | Id=/memory/dimm/3/timing/22 | Raw=16.666
    - Timing | 'Tempo minimo di ripristino della scrittura' | Id=/memory/dimm/3/timing/34 | Raw=30
    - Timing | 'Tempo di ritardo minimo da RAS a CAS' | Id=/memory/dimm/3/timing/23 | Raw=16.666
    - Timing | 'Tempo minimo di ritardo precarica riga' | Id=/memory/dimm/3/timing/24 | Raw=16.666
    - Timing | 'Tempo minimo di ritardo dall'attivazione alla precarica' | Id=/memory/dimm/3/timing/25 | Raw=32
    - Timing | 'Tempo minimo di ritardo di aggiornamento da attivo ad attivo' | Id=/memory/dimm/3/timing/26 | Raw=48.666
    - Timing | 'Tempo minimo di ritardo del ripristino dell'aggiornamento 1' | Id=/memory/dimm/3/timing/27 | Raw=295
    - Timing | 'Tempo minimo di ritardo del ripristino dell'aggiornamento 2' | Id=/memory/dimm/3/timing/28 | Raw=160
    - Timing | 'Tempo di ripristino dell'aggiornamento della stessa banca' | Id=/memory/dimm/3/timing/37 | Raw=130
    - Timing | 'Tempo di ripristino dell'aggiornamento normale (3DS, rango logico diverso)' | Id=/memory/dimm/3/timing/38 | Raw=0
    - Timing | 'Tempo di ripristino dell'aggiornamento a granularità fine (3DS, rango logico diverso)' | Id=/memory/dimm/3/timing/39 | Raw=0
    - Timing | 'Tempo di ripristino dell'aggiornamento della stessa banca (3DS, rango logico diverso)' | Id=/memory/dimm/3/timing/40 | Raw=0
    - Data | 'Capacità' | Id=/memory/dimm/3/data/50 | Raw=68719480000
    - Voltage | 'VDDQ (SWB) Voltaggio' | Id=/memory/dimm/3/voltage/201 | Raw=1.41
  [GpuAmd] 'AMD Radeon(TM) Graphics' Id=/gpu-amd/0 Sensors=31 SubHW=0
    - Data | 'GPU Memory Total' | Id=/gpu-amd/0/data/2 | Raw=2147484000
    - Factor | 'Fullscreen FPS' | Id=/gpu-amd/0/factor/0 | Raw=-1
    - Data | 'D3D Dedicated Memory Total' | Id=/gpu-amd/0/data/5 | Raw=2119967000
    - Data | 'D3D Dedicated Memory Free' | Id=/gpu-amd/0/data/4 | Raw=2104594000
    - Data | 'D3D Dedicated Memory Used' | Id=/gpu-amd/0/data/3 | Raw=15372290
    - Data | 'D3D Shared Memory Used' | Id=/gpu-amd/0/data/6 | Raw=23470080
    - Data | 'D3D Shared Memory Free' | Id=/gpu-amd/0/data/7 | Raw=49019220000
    - Data | 'D3D Shared Memory Total' | Id=/gpu-amd/0/data/8 | Raw=49042690000
    - Load | 'D3D 3D' | Id=/gpu-amd/0/load/2 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-amd/0/load/5 | Raw=0
    - Load | 'D3D Compute 0' | Id=/gpu-amd/0/load/3 | Raw=0
    - Load | 'D3D Compute 1' | Id=/gpu-amd/0/load/4 | Raw=0
    - Load | 'D3D Timer 0' | Id=/gpu-amd/0/load/9 | Raw=0
    - Load | 'D3D Security 1' | Id=/gpu-amd/0/load/8 | Raw=0
    - Load | 'D3D High Priority Compute' | Id=/gpu-amd/0/load/7 | Raw=0
    - Load | 'D3D High Priority 3D' | Id=/gpu-amd/0/load/6 | Raw=0
    - Load | 'D3D Video JPEG 0' | Id=/gpu-amd/0/load/12 | Raw=0
    - Load | 'D3D Video Decode 1' | Id=/gpu-amd/0/load/11 | Raw=0
    - Load | 'D3D Video Codec 0' | Id=/gpu-amd/0/load/10 | Raw=0
    - Data | 'GPU Memory Used' | Id=/gpu-amd/0/data/0 | Raw=14680060
    - Data | 'GPU Memory Free' | Id=/gpu-amd/0/data/1 | Raw=2132804000
    - Clock | 'GPU Core' | Id=/gpu-amd/0/clock/0 | Raw=600
    - Clock | 'GPU SoC' | Id=/gpu-amd/0/clock/1 | Raw=1200
    - Clock | 'GPU Memory' | Id=/gpu-amd/0/clock/2 | Raw=3000
    - Temperature | 'GPU Core' | Id=/gpu-amd/0/temperature/0 | Raw=50
    - Temperature | 'GPU VR SoC' | Id=/gpu-amd/0/temperature/4 | Raw=55
    - Voltage | 'GPU Core' | Id=/gpu-amd/0/voltage/0 | Raw=1.375
    - Voltage | 'GPU SoC' | Id=/gpu-amd/0/voltage/2 | Raw=1.25
    - Load | 'GPU Core' | Id=/gpu-amd/0/load/0 | Raw=0
    - Power | 'GPU Core' | Id=/gpu-amd/0/power/0 | Raw=50
    - Power | 'GPU SoC' | Id=/gpu-amd/0/power/2 | Raw=19
  [GpuNvidia] 'NVIDIA GeForce RTX 5090' Id=/gpu-nvidia/0 Sensors=84 SubHW=0
    - Temperature | 'GPU Core' | Id=/gpu-nvidia/0/temperature/0 | Raw=43.016
    - Clock | 'GPU Core' | Id=/gpu-nvidia/0/clock/0 | Raw=660
    - Clock | 'GPU Memory' | Id=/gpu-nvidia/0/clock/4 | Raw=14001
    - Fan | 'GPU Fan 1' | Id=/gpu-nvidia/0/fan/1 | Raw=539
    - Fan | 'GPU Fan 2' | Id=/gpu-nvidia/0/fan/2 | Raw=721
    - Control | 'GPU Fan 1' | Id=/gpu-nvidia/0/control/1 | Raw=30
    - Control | 'GPU Fan 2' | Id=/gpu-nvidia/0/control/2 | Raw=30
    - Load | 'GPU Core' | Id=/gpu-nvidia/0/load/0 | Raw=3
    - Load | 'GPU Memory Controller' | Id=/gpu-nvidia/0/load/1 | Raw=0
    - Load | 'GPU Video Engine' | Id=/gpu-nvidia/0/load/2 | Raw=0
    - Load | 'GPU Bus' | Id=/gpu-nvidia/0/load/3 | Raw=7
    - Load | 'GPU Power' | Id=/gpu-nvidia/0/load/5 | Raw=9.205
    - Load | 'GPU Board Power' | Id=/gpu-nvidia/0/load/6 | Raw=9.228
    - Voltage | 'GPU Core Voltage' | Id=/gpu-nvidia/0/voltage/0 | Raw=0.835
    - Voltage | '12VHPWR Pin 1' | Id=/gpu-nvidia/0/voltage/0 | Raw=12.216
    - Voltage | '12VHPWR Pin 2' | Id=/gpu-nvidia/0/voltage/1 | Raw=12.216
    - Voltage | '12VHPWR Pin 3' | Id=/gpu-nvidia/0/voltage/2 | Raw=12.208
    - Voltage | '12VHPWR Pin 4' | Id=/gpu-nvidia/0/voltage/3 | Raw=12.208
    - Voltage | '12VHPWR Pin 5' | Id=/gpu-nvidia/0/voltage/4 | Raw=12.216
    - Voltage | '12VHPWR Pin 6' | Id=/gpu-nvidia/0/voltage/5 | Raw=12.208
    - Current | '12VHPWR Pin 1' | Id=/gpu-nvidia/0/current/1 | Raw=0.76
    - Current | '12VHPWR Pin 2' | Id=/gpu-nvidia/0/current/2 | Raw=0.8
    - Current | '12VHPWR Pin 3' | Id=/gpu-nvidia/0/current/3 | Raw=0.82
    - Current | '12VHPWR Pin 4' | Id=/gpu-nvidia/0/current/4 | Raw=0.82
    - Current | '12VHPWR Pin 5' | Id=/gpu-nvidia/0/current/5 | Raw=0.84
    - Current | '12VHPWR Pin 6' | Id=/gpu-nvidia/0/current/6 | Raw=0.8
    - Power | '12VHPWR Pin 1' | Id=/gpu-nvidia/0/power/2 | Raw=9.284
    - Power | '12VHPWR Pin 2' | Id=/gpu-nvidia/0/power/3 | Raw=9.773
    - Power | '12VHPWR Pin 3' | Id=/gpu-nvidia/0/power/4 | Raw=10.011
    - Power | '12VHPWR Pin 4' | Id=/gpu-nvidia/0/power/5 | Raw=10.011
    - Power | '12VHPWR Pin 5' | Id=/gpu-nvidia/0/power/6 | Raw=10.261
    - Power | '12VHPWR Pin 6' | Id=/gpu-nvidia/0/power/7 | Raw=9.766
    - Power | '12VHPWR Connector' | Id=/gpu-nvidia/0/power/1 | Raw=59.106
    - Current | '12VHPWR Connector' | Id=/gpu-nvidia/0/current/0 | Raw=4.84
    - Data | 'D3D Dedicated Memory Used' | Id=/gpu-nvidia/0/data/3 | Raw=33464960000
    - Data | 'D3D Shared Memory Used' | Id=/gpu-nvidia/0/data/4 | Raw=2703569000
    - Load | 'D3D 3D' | Id=/gpu-nvidia/0/load/7 | Raw=2.89
    - Load | 'D3D Video Decode' | Id=/gpu-nvidia/0/load/18 | Raw=0
    - Load | 'D3D Video Decode' | Id=/gpu-nvidia/0/load/19 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/8 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/9 | Raw=0.051
    - Load | 'D3D Security' | Id=/gpu-nvidia/0/load/16 | Raw=0
    - Load | 'D3D Video Encode' | Id=/gpu-nvidia/0/load/20 | Raw=0
    - Load | 'D3D Video Encode' | Id=/gpu-nvidia/0/load/21 | Raw=0
    - Load | 'D3D Video Encode' | Id=/gpu-nvidia/0/load/22 | Raw=0
    - Load | 'D3D Optical Flow Accelerator 0' | Id=/gpu-nvidia/0/load/15 | Raw=0
    - Load | 'D3D JPEG Decode 3' | Id=/gpu-nvidia/0/load/14 | Raw=0
    - Load | 'D3D VR' | Id=/gpu-nvidia/0/load/23 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/10 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/11 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/12 | Raw=0
    - Load | 'D3D Copy' | Id=/gpu-nvidia/0/load/13 | Raw=0
    - Load | 'D3D Security_1' | Id=/gpu-nvidia/0/load/17 | Raw=0
    - Temperature | 'GPU Memory Junction' | Id=/gpu-nvidia/0/temperature/3 | Raw=58
    - Temperature | 'GPU Hot Spot #1' | Id=/gpu-nvidia/0/temperature/4 | Raw=46.938
    - Temperature | 'GPU Hot Spot #2' | Id=/gpu-nvidia/0/temperature/5 | Raw=42.781
    - Temperature | 'GPU Hot Spot #3' | Id=/gpu-nvidia/0/temperature/6 | Raw=44
    - Temperature | 'GPU Hot Spot #4' | Id=/gpu-nvidia/0/temperature/7 | Raw=48.375
    - Temperature | 'GPU Hot Spot #5' | Id=/gpu-nvidia/0/temperature/8 | Raw=48.375
    - Temperature | 'GPU Hot Spot #6' | Id=/gpu-nvidia/0/temperature/9 | Raw=44.344
    - Temperature | 'GPU Hot Spot' | Id=/gpu-nvidia/0/temperature/2 | Raw=48.375
    - Temperature | 'GPU Memory #1' | Id=/gpu-nvidia/0/temperature/10 | Raw=56
    - Temperature | 'GPU Memory #2' | Id=/gpu-nvidia/0/temperature/11 | Raw=58
    - Temperature | 'GPU Memory #3' | Id=/gpu-nvidia/0/temperature/12 | Raw=56
    - Temperature | 'GPU Memory #4' | Id=/gpu-nvidia/0/temperature/13 | Raw=56
    - Temperature | 'GPU Memory #5' | Id=/gpu-nvidia/0/temperature/14 | Raw=56
    - Temperature | 'GPU Memory #6' | Id=/gpu-nvidia/0/temperature/15 | Raw=54
    - Temperature | 'GPU Memory #7' | Id=/gpu-nvidia/0/temperature/16 | Raw=56
    - Temperature | 'GPU Memory #8' | Id=/gpu-nvidia/0/temperature/17 | Raw=58
    - Temperature | 'GPU Memory #9' | Id=/gpu-nvidia/0/temperature/18 | Raw=56
    - Temperature | 'GPU Memory #10' | Id=/gpu-nvidia/0/temperature/19 | Raw=56
    - Temperature | 'GPU Memory #11' | Id=/gpu-nvidia/0/temperature/20 | Raw=58
    - Temperature | 'GPU Memory #12' | Id=/gpu-nvidia/0/temperature/21 | Raw=56
    - Temperature | 'GPU Memory #13' | Id=/gpu-nvidia/0/temperature/22 | Raw=58
    - Temperature | 'GPU Memory #14' | Id=/gpu-nvidia/0/temperature/23 | Raw=56
    - Temperature | 'GPU Memory #15' | Id=/gpu-nvidia/0/temperature/24 | Raw=54
    - Temperature | 'GPU Memory #16' | Id=/gpu-nvidia/0/temperature/25 | Raw=56
    - Data | 'GPU Memory Total' | Id=/gpu-nvidia/0/data/2 | Raw=34190920000
    - Data | 'GPU Memory Free' | Id=/gpu-nvidia/0/data/0 | Raw=308719600
    - Data | 'GPU Memory Used' | Id=/gpu-nvidia/0/data/1 | Raw=33882200000
    - Load | 'GPU Memory' | Id=/gpu-nvidia/0/load/4 | Raw=99.097
    - Power | 'GPU Package' | Id=/gpu-nvidia/0/power/0 | Raw=57.361
    - Throughput | 'GPU PCIe Rx' | Id=/gpu-nvidia/0/throughput/0 | Raw=22569980
    - Throughput | 'GPU PCIe Tx' | Id=/gpu-nvidia/0/throughput/1 | Raw=23846910
  [Storage] 'ST9500423AS' Id=/ahci/0 Sensors=11 SubHW=0
    - Temperature | 'Temperature' | Id=/ahci/0/temperature/0 | Raw=33
    - Factor | 'Power On Count' | Id=/ahci/0/factor/23 | Raw=5853
    - Factor | 'Power On Hours' | Id=/ahci/0/factor/24 | Raw=47493
    - Load | 'Used Space' | Id=/ahci/0/load/30 | Raw=14.96
    - Data | 'Free Space' | Id=/ahci/0/data/31 | Raw=425289500000
    - Data | 'Total Space' | Id=/ahci/0/data/32 | Raw=500107900000
    - Load | 'Read Activity' | Id=/ahci/0/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/ahci/0/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/ahci/0/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/ahci/0/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/ahci/0/throughput/55 | Raw=NULL
  [Storage] 'CT1000T705SSD3' Id=/nvme/4 Sensors=19 SubHW=0
    - Temperature | 'Temperature' | Id=/nvme/4/temperature/0 | Raw=57
    - Temperature | 'Warning Temperature' | Id=/nvme/4/temperature/10 | Raw=87
    - Temperature | 'Critical Temperature' | Id=/nvme/4/temperature/11 | Raw=89
    - Level | 'Life' | Id=/nvme/4/level/20 | Raw=94
    - Data | 'Data Read' | Id=/nvme/4/data/21 | Raw=151510800000000
    - Data | 'Data Written' | Id=/nvme/4/data/22 | Raw=39759720000000
    - Factor | 'Power On Count' | Id=/nvme/4/factor/23 | Raw=779
    - Factor | 'Power On Hours' | Id=/nvme/4/factor/24 | Raw=10444
    - Level | 'Available Spare' | Id=/nvme/4/level/25 | Raw=100
    - Level | 'Available Spare Threshold' | Id=/nvme/4/level/26 | Raw=5
    - Level | 'Percentage Used' | Id=/nvme/4/level/27 | Raw=6
    - Load | 'Used Space' | Id=/nvme/4/load/30 | Raw=71.155
    - Data | 'Free Space' | Id=/nvme/4/data/31 | Raw=288512300000
    - Data | 'Total Space' | Id=/nvme/4/data/32 | Raw=1000205000000
    - Load | 'Read Activity' | Id=/nvme/4/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/nvme/4/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/nvme/4/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/nvme/4/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/nvme/4/throughput/55 | Raw=NULL
  [Storage] 'ST4000VN008-2DR166' Id=/ahci/3 Sensors=11 SubHW=0
    - Temperature | 'Temperature' | Id=/ahci/3/temperature/0 | Raw=33
    - Factor | 'Power On Count' | Id=/ahci/3/factor/23 | Raw=2327
    - Factor | 'Power On Hours' | Id=/ahci/3/factor/24 | Raw=27337
    - Load | 'Used Space' | Id=/ahci/3/load/30 | Raw=17.073
    - Data | 'Free Space' | Id=/ahci/3/data/31 | Raw=3317728000000
    - Data | 'Total Space' | Id=/ahci/3/data/32 | Raw=4000787000000
    - Load | 'Read Activity' | Id=/ahci/3/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/ahci/3/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/ahci/3/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/ahci/3/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/ahci/3/throughput/55 | Raw=NULL
  [Storage] 'Sabrent' Id=/nvme/5 Sensors=19 SubHW=0
    - Temperature | 'Temperature' | Id=/nvme/5/temperature/0 | Raw=31
    - Temperature | 'Warning Temperature' | Id=/nvme/5/temperature/10 | Raw=75
    - Temperature | 'Critical Temperature' | Id=/nvme/5/temperature/11 | Raw=80
    - Level | 'Life' | Id=/nvme/5/level/20 | Raw=71
    - Data | 'Data Read' | Id=/nvme/5/data/21 | Raw=169985400000000
    - Data | 'Data Written' | Id=/nvme/5/data/22 | Raw=85082570000000
    - Factor | 'Power On Count' | Id=/nvme/5/factor/23 | Raw=3062
    - Factor | 'Power On Hours' | Id=/nvme/5/factor/24 | Raw=32294
    - Level | 'Available Spare' | Id=/nvme/5/level/25 | Raw=100
    - Level | 'Available Spare Threshold' | Id=/nvme/5/level/26 | Raw=5
    - Level | 'Percentage Used' | Id=/nvme/5/level/27 | Raw=29
    - Load | 'Used Space' | Id=/nvme/5/load/30 | Raw=53.399
    - Data | 'Free Space' | Id=/nvme/5/data/31 | Raw=477288200000
    - Data | 'Total Space' | Id=/nvme/5/data/32 | Raw=1024210000000
    - Load | 'Read Activity' | Id=/nvme/5/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/nvme/5/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/nvme/5/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/nvme/5/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/nvme/5/throughput/55 | Raw=NULL
  [Storage] 'Samsung SSD 840 EVO 500GB' Id=/ahci/1 Sensors=13 SubHW=0
    - Temperature | 'Temperature' | Id=/ahci/1/temperature/0 | Raw=35
    - Level | 'Life' | Id=/ahci/1/level/20 | Raw=95
    - Data | 'Data Written' | Id=/ahci/1/data/22 | Raw=31963320000000
    - Factor | 'Power On Count' | Id=/ahci/1/factor/23 | Raw=5180
    - Factor | 'Power On Hours' | Id=/ahci/1/factor/24 | Raw=41132
    - Load | 'Used Space' | Id=/ahci/1/load/30 | Raw=0.311
    - Data | 'Free Space' | Id=/ahci/1/data/31 | Raw=498553100000
    - Data | 'Total Space' | Id=/ahci/1/data/32 | Raw=500107900000
    - Load | 'Read Activity' | Id=/ahci/1/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/ahci/1/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/ahci/1/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/ahci/1/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/ahci/1/throughput/55 | Raw=NULL
  [Storage] 'ST3500418AS' Id=/ahci/2 Sensors=11 SubHW=0
    - Temperature | 'Temperature' | Id=/ahci/2/temperature/0 | Raw=33
    - Factor | 'Power On Count' | Id=/ahci/2/factor/23 | Raw=6352
    - Factor | 'Power On Hours' | Id=/ahci/2/factor/24 | Raw=30216
    - Load | 'Used Space' | Id=/ahci/2/load/30 | Raw=6.178
    - Data | 'Free Space' | Id=/ahci/2/data/31 | Raw=469212300000
    - Data | 'Total Space' | Id=/ahci/2/data/32 | Raw=500107900000
    - Load | 'Read Activity' | Id=/ahci/2/load/51 | Raw=NULL
    - Load | 'Write Activity' | Id=/ahci/2/load/52 | Raw=NULL
    - Load | 'Total Activity' | Id=/ahci/2/load/53 | Raw=NULL
    - Throughput | 'Read Rate' | Id=/ahci/2/throughput/54 | Raw=NULL
    - Throughput | 'Write Rate' | Id=/ahci/2/throughput/55 | Raw=NULL
=== END ONE-SHOT LHM DUMP ===
