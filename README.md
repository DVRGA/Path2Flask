# Path2Flask

**A lightweight Path of Exile 2 companion for Hardcore SSF — auto-flask, panic logout and QoL alerts, with no ExileCore2 and no injection.**

Path2Flask is a single small .NET console program that reads the PoE2 process memory (read-only unless you use the panic logout / map recenter) and:
- presses your life / mana flask when you need it,
- disconnects you instantly when your life drops under a panic threshold (HC SSF saver),
- re-presses charms, warns on ailments, warns on nearby monsters, on loot drops, and keeps a session log.

It was built from the offsets and method of the GameHelper2 community project (see [docs/OFFSETS.md](docs/OFFSETS.md)) and validated live on the **Path of Exile 2 1.0 build (2026-12-24 Steam)**.

## Features

| Feature | What it does |
|---|---|
| Auto life / mana flask | Presses your flask (slot detected by item name `FourFlaskLife*` / `FourFlaskMana*`) when HP% (or MP%) drops under a threshold, with delay + jitter; checks charges and that the flask is usable |
| Buff gate | Skips the press when the flask's own buff (status effect type 4, matching slot, from you) is still active |
| Effective HP mode | Optional: trigger the life flask on `(HP+ES)/(HPmax+ESmax)` instead of HP only (`useEffectiveHp`) |
| Town / hideout skip | No presses when the area is town or hideout (`WorldArea` flags) |
| Panic logout | On HP% below `panicLifeThreshold` kills the game's TCP connection (`SetTcpEntry` RST) — instant HC disconnect; when not elevated it falls back to `Process.Kill`. A **logout latch** prevents a re-logout loop after you log back in (rearms only when HP% ≥ panic + 10) |
| Auto charm | Re-presses a charm slot whose buff was active and just expired |
| Ailment alert | Logs (and optional beep) when a new stun/freeze/ignite/shock/poison/bleed/curse buff appears |
| Danger radar | Walks the awake-entities map and prints monsters in range with the nearest one and distance |
| Loot alert | Prints ground item (WorldItem) paths once each — e.g. currency drops |
| Session log | Appends `HH:mm:ss area=... id=... act=... lvl=... xp=...` on area / level change to `session.log` |
| Controller mode | Virtual Xbox 360 pad (ViGEm) via `PadBridge` (`bridge/`): `run-controller.cmd` starts the bridge + flask loop, mirrors your physical controller into XInput slot 0 and injects the flask button (`LeftShoulder` = L1) — see [Controller mode](#controller-gamepad-mode--step-by-step) |

## Requirements

- Windows 10/11 x64
- .NET 8 runtime (or build with the .NET 8 SDK)
- Path of Exile 2 (Steam `PathOfExileSteam.exe`; change `exe` in `offsets.json` for other clients)
- **Administrator** recommended — needed for a real TCP panic logout (`SetTcpEntry` returns 317 otherwise; the program then kills the game process as fallback)

## Build

```powershell
cd src
dotnet build -c Release
```
The exe lands in `src\bin\Release\net8.0\Path2Flask.exe`, `offsets.json` is copied next to it automatically.

Or run `build.cmd` in the repo root.

## Usage

Run from the output folder (or anywhere, `offsets.json` is read next to the exe):

```
Path2Flask.exe           # alias: run  — the main loop
Path2Flask.exe probe     # print the resolved chain + vitals + flasks + buffs + area and exit
Path2Flask.exe scan      # pattern-scan the Game States slot and print it
Path2Flask.exe logout    # one-shot: kill the game's TCP connections right now (tests panic logout)
```

Start it **after** the game is in an area. Keep the game window focused — the program brings it to the foreground before each key press and falls back to `PostMessage` if focus is lost. `Ctrl+C` stops it.

### Controller (gamepad) mode — step by step

PoE2 in controller mode only reads **XInput slot 0** for input; a second pad (like a helper's virtual pad) lands in slot 1 and is ignored. `PadBridge` solves that: it keeps one ViGEm pad as slot 0, mirrors your physical controller into it, and the flask press merges into the same pad.

1. **Install the ViGEmBus driver** (needed for any ViGEmClient pad) — `ViGEmBus_Setup` from [DVRGA/ViGEmBus](https://github.com/DVRGA/ViGEmBus) (or upstream `nefarius/ViGEmBus` 1.22.0).
2. **Disable Steam Input for PoE 2** — Steam → Library → Path of Exile 2 → ⚙ Properties → **Controller** → *Steam Input: Disabled*. Start the game once with your controller connected so it switches to gamepad mode (`user_input_mode=gamepad` in `poe2_production_Config.ini`).
3. **Turn your controller OFF** (Windows frees XInput slot 0).
4. Run **`run-controller.cmd`** (repo root). It:
   - starts `bridge\bin\Release\net8.0\PadBridge.exe` → a virtual **Xbox 360 pad** appears as **XInput slot 0**,
   - prompts you to **turn your controller back ON** → it becomes slot 1 and PadBridge mirrors its sticks / triggers / buttons into slot 0 every ~7 ms,
   - then starts `Path2Flask.exe run`.
5. Play normally. When HP% drops below `lifeThreshold`, Path2Flask takes the gamepad branch (`inputMode=auto` reads `user_input_mode`), resolves the button from `gpBindings` (`LeftShoulder` = L1 for slot 0, `Right` for slot 1), and sends `LeftShoulder <ms>` to the bridge on **127.0.0.1:47911**. The bridge sets that button on the slot-0 pad → the game uses your flask.

Manual pieces:

```
bridge\bin\Release\net8.0\PadBridge.exe          # must start with controller OFF
bridge\bin\Release\net8.0\PadBridge.exe probe    # list XInput slots
src\bin\Release\net8.0\Path2Flask.exe probe      # HP / flasks / area (read-only)
src\bin\Release\net8.0\Path2Flask.exe run        # the loop (use it when PadBridge is already up)
```

Notes:
- Start order matters. If PadBridge is started while the controller is already on, the virtual pad gets slot 1 and PoE2 ignores it — restart the bridge with the controller off.
- Keep `inputMode` = `auto` (default). Setting it to `kbm` sends keyboard keys instead of pad buttons (the flasks are bound to `F9`/`F10` in the KB layout, `use_flask_in_slot1/2` in the game config).
- `run-controller.cmd` is idempotent: if PadBridge is already running it skips the start and just launches the flask loop.

### Configuration — `offsets.json`

All settings live in the `settings` block (`enable` is the master switch):

| Key | Default | Meaning |
|---|---|---|
| `enable` | true | master switch (false = read-only monitoring) |
| `enableLife` / `enableMana` | true | enable life / mana flask |
| `lifeThreshold` / `manaThreshold` | 70 / 40 | trigger when below this % (HP-only unless `useEffectiveHp`) |
| `lifeDelayMs` / `manaDelayMs` | 600 / 800 | minimum ms between presses |
| `jitterMs` | 200 | random added to the delay |
| `enableLogout` | true | panic logout on |
| `panicLifeThreshold` | 20 | HP% to panic logout |
| `useBuffCheck` | true | skip press if the flask buff is active |
| `useEffectiveHp` | false | true = trigger on (HP+ES) pool instead of HP |
| `disableInTown` / `disableInHideout` | true | skip all presses there |
| `autoCharm` / `charmDelayMs` | true / 1500 | re-press an expired charm buff |
| `ailmentAlert` / `beepAlert` | true / false | log ailment buffs; optional console beep |
| `radar` / `radarRadius` | true / 80 | monster proximity lines (world units) |
| `lootAlert` | true | WorldItem drop lines |
| `sessionLog` | true | write `session.log` on area/level change |
| `lifeKeyVk` / `manaKeyVk` | 49 / 50 | fallback keys ('1' / '2'); real presses use `0x31 + flask slot` |
| `inputMode` | `auto` | `auto` = follow the game's `user_input_mode` (`gamepad` → pad presses, otherwise keys); `gamepad` / `kbm` forces a path |
| `gpBindings` | `LeftShoulder`, `Right` | Xbox 360 button name per flask slot (slot 0 / slot 1) for controller mode |
| `pressPulses` | 3 | how many key repeats per press (helps auto input-method switching) |

The `offsets` block holds the 1.0 field offsets (see `docs/OFFSETS.md`); the `patterns` block holds the AOB patterns used to find the game state slot.

## How it works (the chain)

```
AOB "48 39 2D ^ ?? ?? ?? ?? 0F 85 ... " -> GameStates slot
GameState + 0x50 (13 x 16) [4].x      -> InGameState             (States[4])
InGameState + 0x290                    -> AreaInstance
AreaInstance + 0x5C8                   -> PlayerInfo -> +0x20 LocalPlayer
LocalPlayer + 0x08 -> details -> +0x28 lookup -> bucket -> component list
  component "Life"  -> vitals (Health/Mana/ES/Divinity)
  component "Buffs" -> status effects (type 4 = flask effect, slot, timeLeft, source)
  component "Render"-> world position
AreaInstance + 0x750                   -> awake-entities map (std::map) -> names, positions
ServerData(Area+0x5C8) +0x48 -> +0x320 -> inventories (id 12 = flask belt) -> item list -> charges
InGameState + 0x328 -> world +0x98 -> +0xA8 -> WorldArea row (act, IsTown, id, name)
```

Full table and field offsets: [docs/OFFSETS.md](docs/OFFSETS.md).

## Limitations

- Offsets/pattern are **per game patch**. On a game update the AOB in `patterns.GameStates` may need re-deriving (the `scan` mode tells you if it still matches).
- The exe name is `PathOfExileSteam.exe` by default; edit `exe` for standalone/Epic.
- Memory reads only — no injection, no overlay, no graphics cost. The only writes: TCP table for panic logout.
- Tested on the Steam build `0x6b2c9cca` (1.0, 2026-12-24).

## Disclaimer

Unofficial, for personal use. Memory-reading a live online game may violate its ToS — use at your own risk (the author plays HC SSF with it; the risk is yours).

## License

[MIT](LICENSE)
