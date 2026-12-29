# Offsets & re-derivation (Path of Exile 2 1.0, 2026-12-24 build, `0x6b2c9cca`)

All values verified live on the Steam client build of 2026-12-24 (image size `0x5406000`).
Source derivation: the community GameHelper2 fork (2026-12-28, `StaticOffsetsPatterns` + `GameOffsets` structs), cross-checked against `AlexanderHel/poe2-offsets` naming and confirmed against the HUD (HP 898/342, Mana 451, ES 527, Divinity 129).

## Patterns (AOB, found in the main module)

| Name | Pattern | Resolves to |
|---|---|---|
| `GameStates` | `48 39 2D ^ ?? ?? ?? ?? 0F 85 ?? ?? ?? ?? B9 ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B F8 48 89 44 24 50` | the global slot holding `GameState*` (RIP-relative at `^`) |
| `AreaChangeCounter` | `FF 05 ^ ?? ?? ?? ?? 49 8B 14 24 44 0F B6` | optional anchor (not used in the loop yet) |
| `FileRoot` | `48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B 05 ^ ?? ?? ?? ?? 48 83 C4 28` | optional anchor (not used yet) |

`^` marks the 4-byte RIP-relative displacement. `??` is a wildcard.

## Pointer chain

```
GameStates slot (from AOB)            -> GameState*
GameState + 0x50  (array of 13 x 0x10 pairs)  index 4 .x  -> InGameState*
InGameState + 0x290                   -> AreaInstance*
InGameState + 0x328                   -> WorldData*
InGameState + 0x308                   -> UiRootStruct*
AreaInstance + 0x5C8                  -> PlayerInfo
    PlayerInfo + 0x00                 -> ServerData*
    PlayerInfo + 0x20                 -> LocalPlayer entity*
AreaInstance + 0x750                  -> std::map awake entities (Head, Size)
```

## Component lookup (name → component pointer)

```
entity + 0x08           -> details
details + 0x28          -> lookup
lookup + 0x28           -> bucket begin / +0x30 bucket end   (entries: 16 bytes: namePtr u64, index u32)
entity + 0x10 / +0x18   -> component list begin / end (array of pointers, 8 bytes each)
```
For each bucket entry: read the C-string at `namePtr`; if it equals the wanted component name and
`index < (end-begin)/8`, the component pointer is `list[index]`.
Component list indices are stable per entity type (seen for the player: Positioned, Stats, Pathfinding, Buffs, Life, Animated, Player, PlayerClass, Inventories, Actor, Render, Targetable, BuffOrbs).

## Component field offsets

| Component | Offset | Field |
|---|---|---|
| `Life` | +0x1B0 | Health `VitalStruct` (Total +0x2C, Current +0x30) |
| `Life` | +0x208 | Mana |
| `Life` | +0x248 | Energy Shield |
| `Life` | +0x2E8 | Ward (reads 0/3000 on 1.0 — not the HUD "Ward") |
| `Life` | +0x338 | Divinity (this is what the HUD shows as Ward 129/129) |
| `Life` | +0x388 | Spirit |
| `Life` Vital | +0x10/+0x14 | ReservedFlat / ReservedPercent |
| `Buffs` | +0x160 | `std::vector<ptr>` of StatusEffect |
| StatusEffect | +0x08 | BuffDefinition ptr |
| StatusEffect | +0x1C | TimeLeft (float) |
| StatusEffect | +0x28 | SourceEntityId (u32) |
| StatusEffect | +0x40 | Charges (i16) |
| StatusEffect | +0x42 | FlaskSlot (i16) |
| BuffDefinition | +0x00 | name (UTF-16 pointer) |
| BuffDefinition | +0x67 | BuffType byte — **4 = flask effect** |
| `Render` | +0x138 | world position (3 floats) |
| `Player` | +0x1B0 | name (UTF-16) · +0x1D8 Xp · +0x204 Level |
| `Charges` | +0x18 | current charges · +0x10 → +0x18 per-use |
| Entity | +0x88 | Id (u32) · +0x8C flags |

## Flask belt

```
ServerData (Area + 0x5C8) + 0x48     -> vector<ptr> player server data
  -> [0] + 0x320                     -> vector<InventoryArrayStruct> (stride 0x18: id u32, pad, ptr u64)
     entry id 12 (= Flask1)          -> flask inventory
        inventory + 0x170            -> vector<ptr> item list (duplicates exist; dedupe by slot)
        item struct: +0x00 = entity, +0x08 = slot x (int)
        entity -> details -> name (UTF-16, StdWString)  e.g. "Metadata/Items/Flasks/FourFlaskLife5"
        entity -> component "Charges" -> current / per-use
```
`slot` (0-based) maps to the key code `0x31 + slot` ("1", "2", ...).

## World area (town / hideout)

```
InGameState + 0x328   -> WorldData
WorldData   + 0x98    -> WorldAreaDetails
  + 0xA8              -> WorldArea row (dat): act +0x10, IsTown +0x14, HasWaypoint +0x15,
                         id UTF-16 ptr +0x00, name UTF-16 ptr +0x08
```
IsHideout = id contains `hideout` and not `map` (same rule as GameHelper2).

## Entities (radar / loot)

```
Area + 0x750 -> std::map head (Head ptr, Size at +8); root = *(head+8)
node: Left +0x00, Parent +0x08, Right +0x10, Color +0x18, IsNil +0x19
      key id (u32) at +0x20, entity ptr at +0x28
```
Entity name: `entity+0x08` details → `+0x08` StdWString (UTF-16).
WorldItem component: `+0x28` → item entity (its details name is the item path).

## Re-derivation after a game patch

1. `Path2Flask.exe scan` — if the `GameStates` AOB still resolves to a slot whose pointer is a heap address (it prints the GameState pointer), the chain likely still works.
2. If 0 hits: re-derive the AOB from the GameHelper2 `StaticOffsetsPatterns` (their `Game States` entry is the canonical one for new builds).
3. `Path2Flask.exe probe` — compare Health/Mana/ES/Divinity with the HUD; if reads mismatch, the field offsets shifted (re-check `Life`, `InGameState` Area pointer).
4. Flask names/charges: `probe` prints the flask list; if empty, the inventory id (12) or item list offset moved.

## Credits

- GameHelper 2 (community fork) — offsets, component lookup algorithm, `StaticOffsetsPatterns`
- AlexanderHel/poe2-offsets — independent cross-check of the chain / component naming
- GameHelper2 / ExileCore2 lineage for the game state and UI layouts
