# Changelog

All notable changes to Path2Flask are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [1.1.0] - 2026-12-30

### Added
- **Controller (gamepad) mode** — `inputMode`, `gpBindings` (Xbox 360 button names per flask slot) and `pressPulses` settings; `PressPad` presses a ViGEm virtual Xbox 360 pad instead of keyboard keys when the game is in gamepad mode.
- **PadBridge (`bridge/`)** — small console tool that owns a ViGEm pad as **XInput slot 0** (PoE2 reads slot 0 only) and mirrors the physical controller (slot 1+) into it every ~7 ms, plus a TCP injection port `127.0.0.1:47911` (`<Button> <holdMs>`) that merges the flask press into the same virtual pad.
- **`run-controller.cmd`** — one-click launcher: starts `PadBridge.exe` (prompts to turn the controller OFF before and ON after), then the Path2Flask run loop.
- README: **Controller (gamepad) mode — step by step** tutorial (ViGEmBus driver, Steam Input disabled, start order, manual commands).

### Changed
- `PressPad` now tries PadBridge first (`BridgePress` → TCP 127.0.0.1:47911), falling back to the built-in ViGEm pad when the bridge is not running.

### Verified (live, 2026-12-30)
- PoE2 1.0 Steam, Steam Input **Disabled**: virtual pad at XInput slot 0 drove the character; `LeftShoulder` injection (160 ms) dropped flask charges `60 → 50`; a run with `lifeThreshold` forced to 101 healed HP `24/74 → 74/74` (charges `57 → 48`), bridge log showing `[inject] LeftShoulder mask=0x0100`.

## [1.0.0] - 2026-12-29

First public release. Validated live on Path of Exile 2 1.0 (2026-12-24 Steam build, `0x6b2c9cca`).

### Added
- **Auto life / mana flask** — flask slots resolved from the flask belt inventory by item name (`FourFlaskLife*`, `FourFlaskMana*`), charges and per-use cost read from the `Charges` component; threshold, delay and jitter settings.
- **Buff gate** — a flask is not re-pressed while its own status effect (type 4, matching slot, sourced by the local player) is active.
- **Panic logout (HC SSF)** — kills the game's TCP connection with `SetTcpEntry` (RST) below `panicLifeThreshold` (20% of max HP); falls back to `Process.Kill` when the process is not elevated.
- **Logout latch** — after a logout the condition stays latched until HP% ≥ panic + 10%, so re-logging into a low HP character does not loop.
- **Town / hideout skip** — area flags (`WorldArea.IsTown`, id contains `hideout`) suppress flask presses.
- **Effective-HP mode** — optional `(HP+ES)/(HPmax+ESmax)` trigger instead of HP-only (`useEffectiveHp`, default off).
- **Auto charm** — re-presses a charm slot whose buff was active and just expired.
- **Ailment alert** — logs new stun/freeze/ignite/shock/poison/bleed/curse buffs (optional beep).
- **Danger radar** — walks the awake-entities `std::map`, prints nearby monster count, nearest name and distance (`radarIntervalMs`, default 2500 ms).
- **Loot alert** — prints `WorldItem` entity paths once each.
- **Session log** — `session.log` lines on area/level change: `time area=... id=... act=... lvl=... xp=...`.
- **Input** — focused: `keybd_event` (30 ms down/up); unfocused: `PostMessage` (`WM_KEYDOWN`/`WM_KEYUP`, 30 ms). Never `SetForegroundWindow` (no focus churn).
- **Performance** — loop 75 ms, component caches (Life/Buffs/Player), Flasks 1 s / Area 0.8 s / Buffs 0.4 s throttle, per-entity Render cache, radar 5 s.
- **Modes** — `scan`, `probe`, `logout`, `run`.
- 1.0 offsets + patterns in `src/offsets.json`, documented in `docs/OFFSETS.md`.
- Component lookups (`Life`, `Buffs`) cached per local player; radar/loot scans throttled.

### Known limitations
- Offsets and the Game States AOB are patch-specific; a game update requires re-deriving them (`scan` mode verifies the AOB).
- Panic logout's TCP kill requires an elevated process (non-elevated runs use the kill fallback).
