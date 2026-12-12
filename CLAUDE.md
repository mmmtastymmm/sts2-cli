# CLAUDE.md

## Testing Requirements

Any code change MUST pass a full regression test before claiming completion:

```bash
# Run 5 games per character, ALL must complete (0 crashes/stuck)
for char in Ironclad Silent Defect Regent Necrobinder; do
    STS2_GAME_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64" python3 python/play_full_run.py 5 "$char" 2>&1 | grep -E "Wins|Completed"
do
```

Expected: `Completed: 5/5` for every character.

## Localization

- Always use the game's official Chinese translations (from `localization_zhs/`)
- Never invent translations — look them up
- All user-facing strings must go through `t(en, zh)` for bilingual support
- Template variables like `{Damage}`, `{Block}`, `{MaxHp}` must be resolved to actual values before display

## Build

```bash
~/.dotnet-arm64/dotnet build src/Sts2Headless/Sts2Headless.csproj
```

## Key Architecture

- `src/Sts2Headless/RunSimulator.cs` — game lifecycle, decision point detection, state serialization
- `src/Sts2Headless/Program.cs` — JSON command router
- `src/GodotStubs/` — replacement GodotSharp.dll (no-op Godot types)
- `python/play.py` — interactive terminal player
- `python/play_full_run.py` — batch testing tool
- `lib/` — game DLLs (not in repo, copied by setup.sh)
- `localization_eng/`, `localization_zhs/` — bilingual loc data

## Conventions

- **Event completion**: trust `localEvent.IsFinished`. Never gate on "option count unchanged after a choice" — events legitimately loop on the same page (Slippery Bridge Hold On) and post-selection continuations (heal/enchant/add-card) often run on the same options page; force-finishing kills them silently.
- **Async selection continuations**: any path whose effect can open a card_select / card_reward / bundle (event option, shop relic pickup, etc.) must run on `Task.Run(...)` and yield as soon as `_cardSelector.HasPending` / `HasPendingReward` / `_pendingBundles != null` appears. The Task completes naturally once the external `select_cards` feeds the selector's TCS. Reference shape: `DoChooseOption`, `DoBuyRelic`.
- **DynamicVar preview during serialization**: `UpdateDynamicVarPreview` mutates the live card. Bracket reads with `ClearPreview` **before and after** — leaving the card in preview state corrupts subsequent play actions (Momentum Strike `PlayCardAction` failure).

## Protocol notes

- `card_select` decision uses key `cards` (not `options`) and action `select_cards` with comma-separated `indices`.
- `AnyEnemy` cards/potions require `target_index` when ≥2 enemies are alive; with a single alive enemy the adapter auto-targets. `target_index` counts alive enemies only (the same order as `enemies[].index`), and an explicit index out of that range is an error, never a retarget.
- `leave_event` leaves the current event without choosing and goes to the map (errors outside an event). Used by training setups that replace the opening Neow choice.
- `enter_room` resets reward and event tracking the same way `select_map_node` does, so a room entered with it never shows the previous room's reward.
- `batch` runs `cmds` (a list of commands) in order and returns only the last result, plus `batch_count`; it stops at the first error and adds `batch_index`. Used to restore a position by replaying a run in one round trip (send `reset` instead of `start_run` when a run is already in progress).
- `STS2_FAST_SETTLE=1` (environment) ends the fixed post-action waits (rest-site Smith, shop removal, rest settle: 200 ms each) as soon as no task is parked and the action executor is idle, and polls background tasks every 1 ms instead of 10 ms (same ~1 s cap). About 5x faster replays; checked exact against the default engine at 240 cut points over 24 games. Off by default.
- `snapshot` / `restore` (`slot`, default "0"): in-place memento of the live game (`Memento.cs`). Snapshot records the fields of every mutable object reachable from the run/combat singletons and the adapter; restore writes them back into the same objects (identity preserved, so delegates, closures and identity-keyed maps stay valid), then restarts the combat turn loop with fresh end-turn signals. ~0.3 ms per restore; flat memory over 20k restores. Checked exact against fresh-engine replay across End Turn, fight wins (into rewards/map/shop/rest) and deaths, with repeated restores from one snapshot. `snapshot` refuses (error) while a card selection, card reward, potion/relic question, bundle, crystal sphere or background game task is pending -- a restore cannot rewind a running task -- and `restore` first ends any selection a rollout left open (resolved empty) and joins its task before writing the fields back.
- `state_hash` hashes every primitive field of that object graph (references as walk ordinals); `memento_census` lists the types it covers.
