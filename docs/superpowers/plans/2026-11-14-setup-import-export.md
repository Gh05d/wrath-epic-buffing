# Setup Import / Export Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Export the whole buff setup to a file with portable character references and import such a file into any playthrough, replacing the current setup; characters that join later get their imported setup once.

**Architecture:** A new static class `SetupTransfer` (one file) owns tokens, the ID mapping over `SavedBufferState`, export, import and resolution. `BufferState.Recalculate` calls resolution before the buff list is built, guarded by one bool. The settings panel gets two buttons. No second schema: the export file wraps a `SavedBufferState` whose unit IDs are tokens.

**Tech Stack:** C# / .NET Framework 4.8.1, Newtonsoft.Json (already referenced), Unity UI via the mod's `MakeButton`, UMM. No unit-test project: pure logic is pinned by a DEBUG self-test called through DevBridge, the rest by in-game checks.

**Spec:** `docs/superpowers/specs/2026-11-14-setup-import-export-design.md`

## Global Constraints

- Every token starts with `@`; a `UniqueId` never does. Tokens: `@main`, `@merc:<CharacterName>`, `@pet:<blueprint guid>|<owner token>`, `@comp:<blueprint guid>`. Check order: main, pet, merc, companion. Blueprint = `OriginalBlueprint`.
- An imported setup must never overwrite later changes: a token is applied once, when first matched; on a key collision the existing value wins, `Wanted` is a set union.
- Import replaces the whole setup and writes a backup first: `UserSettings/bi2tl-<GameId>.backup-<yyyy-MM-dd-HHmmss>.json`. A rejected file changes nothing and writes no backup.
- Export file: `<ModPath>/Exports/<MainCharacterName>-<yyyy-MM-dd-HHmm>.json`, filename sanitized, wrapper `{ "Format": "bi2tl-setup", "FormatVersion": 1, "ModVersion": …, "ExportedFrom": …, "Setup": {…} }`.
- With no tokens in the save, resolution costs one bool check per `Recalculate`.
- Resolution considers active party, `Player.RemoteCompanions` and the pets of both, independent of `Bubble.ShowReserve`.
- Every new locale key goes into all five files `BuffIt2TheLimit/Config/{en_GB,de_DE,fr_FR,ru_RU,zh_CN}.json`, BOM state of each file kept (en_GB/de_DE have a BOM), key-count parity proven afterwards. A key missing from en_GB crashes the game.
- Never destroy UI elements inside their own click callback (`claude-context/gotchas-ui.md`); rebuild one frame later.
- Code style: K&R braces, 4 spaces, `var`. Commit directly on `master`. `git add -f` for anything under `docs/`.
- Build: `~/.dotnet/dotnet build BuffIt2TheLimit/BuffIt2TheLimit.csproj -p:SolutionDir=$(pwd)/ --nologo` must end with `0 Error(s)`.

## Review Focus

1. **A token entry and a real entry for the same unit meet** (user ranked Seelah before she was matched): the user's value stays, the token entry disappears. Pinned by self-test case `collision-existing-wins` (Task 1).
2. **Re-export of a setup that still holds waiting tokens:** they pass through unchanged; IDs of units that no longer exist are dropped. Self-test cases `export-keeps-tokens`, `export-drops-unknown` (Task 1).
3. **Two units produce the same token** (two mercs named alike): the first gets the setup, the second gets nothing, the token is used up. Self-test case `duplicate-token-first-wins` (Task 1).
4. **Hand-edited or broken import file** (`null` dictionaries, wrong `Format`, newer `FormatVersion`, not JSON): rejected or normalised without an exception reaching the UI, current setup untouched, no backup. In-game check 4 (Task 5) plus `Normalize` in Task 3.
5. **`MountPreference` value without its key partner** (rider matched, pet not yet): the entry waits as a whole and is applied once both sides resolve; no entry with a token value under a real key. Self-test case `mount-waits-for-both` (Task 1).

---

### Task 1: Tokens and ID mapping

**Files:**
- Create: `BuffIt2TheLimit/SetupTransfer.cs`
- Modify: `BuffIt2TheLimit/SaveState.cs` (comment on `SavedBufferState`)

**Interfaces:**
- Produces (all in `namespace BuffIt2TheLimit`, `public static class SetupTransfer`):
  - `public const string TokenPrefix = "@";`
  - `public static bool IsToken(string id)` — `id != null && id.StartsWith("@")`.
  - `public static void MapIds(SavedBufferState s, Func<string, string> map)` — rewrites all five ID sites. `map` returns the new ID, the same ID to keep it, or `null` to drop the entry.
  - `public static HashSet<string> CollectTokens(SavedBufferState s)` — every token found at the five sites.
  - `public static string TokenFor(UnitEntityData unit)`
  - `public static List<UnitEntityData> AllPartyUnits()` — active party, `RemoteCompanions`, pets of both, no duplicates, order: `Game.Instance.Player.Party`, then `RemoteCompanions`, each followed by its pets sorted by `UniqueId`.
  - `public static string DisplayName(string token)` — for messages.
  - `public static string SelfTest()` — `#if DEBUG` only; returns `"PASS n/n"` or `"FAIL: <case names>"` and logs each case with prefix `[SetupTransfer.SelfTest]`.

- [x] **Step 1: Write the self-test first** (`SelfTest()`), building `SavedBufferState` objects in memory, no game objects. Cases and assertions:
  - `roundtrip`: one `SavedBuffState` with `Wanted {"a","b"}`, caster key `Name "a"`, `CasterRanks {"a":2}`, `MountPreference {"a":"p"}`, `FuryWeaponPreference {"a":"w-guid"}`; map `a→@main, b→@comp:x, p→@pet:y|@main`, then the inverse map → every site equals the start again, and `FuryWeaponPreference["a"] == "w-guid"` (its value is not an ID and is never mapped).
  - `drop-null`: map `b→null` → `Wanted` has no `b`; a caster key with `Name "b"` and `CasterRanks["b"]` are gone.
  - `collision-existing-wins`: `CasterRanks {"@main":5, "real":1}`, map `@main→real` → `CasterRanks == {"real":1}`. Same for a `Casters` key collision (existing `SavedCasterState` object reference stays) and `FuryWeaponPreference`.
  - `wanted-union`: `Wanted {"@main","real"}`, map `@main→real` → `Wanted == {"real"}`.
  - `export-keeps-tokens` / `export-drops-unknown`: map built like the export mapper (known IDs → token, IDs starting with `@` → themselves, others → `null`) over `Wanted {"known","@comp:z","gone"}` → `{"@main","@comp:z"}`.
  - `duplicate-token-first-wins`: the helper that inverts `(unit id, token)` pairs into `token → id` keeps the first pair for a repeated token.
  - `mount-waits-for-both`: `MountPreference {"@main":"@pet:y|@main"}`, map `@main→real` only → entry unchanged (`{"@main": "@pet:y|@main"}`); with both mapped → `{"real":"petid"}`.
  - `collect`: `CollectTokens` returns exactly the tokens present over all five sites.
- [x] **Step 2: Implement `MapIds`, `IsToken`, `CollectTokens`** and the pair-inverting helper `internal static Dictionary<string, string> FirstWins(IEnumerable<KeyValuePair<string, string>> tokenToId)`.
  Rules the signature does not determine: `CasterKey` is a class used as dictionary key, so build a new dictionary with new `CasterKey` objects (`Name` mapped, `Spellbook`/`SourceType` copied) instead of mutating keys. Process entries whose key is unchanged by `map` first, then changed ones, so "existing wins" does not depend on dictionary order. `MountPreference`: map key and value together; if exactly one of the two is a token that `map` leaves unchanged while the other changes, keep the whole entry unchanged. `null` dictionaries or sets in `s` are treated as empty and left `null`.
- [x] **Step 3: Implement `TokenFor`, `AllPartyUnits`, `DisplayName`.**
  `TokenFor`: `unit == Game.Instance.Player.MainCharacter.Value` → `@main`; `unit.Get<UnitPartPet>()` not null → `@pet:<unit.OriginalBlueprint.AssetGuid>|<TokenFor(part.Master)>` (owner part empty when `Master` is null); `unit.IsCustomCompanion()` → `@merc:<unit.CharacterName>`; else `@comp:<unit.OriginalBlueprint.AssetGuid>`. Pets are reached through `UnitPartPetMaster.Pets` (`petRef.Entity`, skip null), as `Bubble.RefreshGroup` does.
  `DisplayName`: `@main` → main character's name; `@merc:x` → `x`; `@comp:<guid>` → `ResourcesLibrary.TryGetBlueprint<BlueprintUnit>(guid)?.CharacterName`, falling back to the token; `@pet:<guid>|<owner>` → `"<pet blueprint name> (<DisplayName(owner)>)"`.
- [x] **Step 4: Add the comment on `SavedBufferState`:** any field holding a unit `UniqueId` must be added to `SetupTransfer.MapIds` and `CollectTokens`, listing the five current sites.
- [x] **Step 5: Build.** Expected: `0 Error(s)`.
- [x] **Step 6: Commit** `feat(setup-transfer): portable character tokens and ID mapping`.

### Task 2: Export

**Files:**
- Modify: `BuffIt2TheLimit/SetupTransfer.cs`

**Interfaces:**
- Consumes: `MapIds`, `TokenFor`, `AllPartyUnits`, `IsToken` (Task 1); `BufferState.Save(bool shallow = false)`, `BufferState.SavedState`.
- Produces:
  - `public class SetupFile { public string Format; public int FormatVersion; public string ModVersion; public string ExportedFrom; public SavedBufferState Setup; }` (all `[JsonProperty]`), constants `SetupTransfer.FormatName = "bi2tl-setup"`, `SetupTransfer.FormatVersion = 1`.
  - `public static string ExportsDir` — `Path.Combine(ModSettings.ModEntry.Path, "Exports")`.
  - `public static string Export()` — static entry point for the UI and DevBridge; returns the full path written, or `null` on failure (error logged, red game-log message).
  - `internal static SavedBufferState DeepCopy(SavedBufferState s)` — serialize then deserialize with `JsonSerializer.CreateDefault()`.
  - `internal static void GameLog(string text, Color color)` — one message in the common game log, pattern from `BuffExecutor.cs:210-213`, wrapped in try/catch, also `Main.Log`.

- [x] **Step 1: Implement `Export()`** in the spec's order: `state.Save()` (non-shallow) → `DeepCopy` → build `UniqueId → token` from `AllPartyUnits()` → `MapIds` with: known ID → token, `IsToken(id)` → `id`, anything else → `null` → write the wrapper (indented JSON) → `GameLog("[Buff It 2 The Limit] " + string.Format("setup-export-done".i8(), fileName), Color.blue)` and `Main.Log("[Export] wrote <path>, <n> characters, <m> buffs")`.
  `state` is `GlobalBubbleBuffer.Instance.SpellbookController.state`; return `null` with a logged error when it is missing. `ModVersion` = `ModSettings.ModEntry.Info.Version`. File name: main character's name with every `Path.GetInvalidFileNameChars()` character replaced by `_`, then `-` + `DateTime.Now.ToString("yyyy-MM-dd-HHmm")` + `.json`. Create `ExportsDir` if missing.
- [x] **Step 2: Build.** Expected: `0 Error(s)`.
- [x] **Step 3: Commit** `feat(setup-transfer): export the setup with portable tokens`.

### Task 3: Import and resolution

**Files:**
- Modify: `BuffIt2TheLimit/SetupTransfer.cs`
- Modify: `BuffIt2TheLimit/BufferState.cs` (constructor, `Recalculate`)
- Modify: `BuffIt2TheLimit/BubbleBuffer.cs` (`BubbleBuffSpellbookController`: reload after import)

**Interfaces:**
- Consumes: Task 1 and 2.
- Produces:
  - `BufferState.HasPendingTokens` (`internal bool`), set in the constructor and after every resolution/import from `SetupTransfer.CollectTokens(SavedState).Count > 0`.
  - `public static int SetupTransfer.ResolvePending(BufferState state)` — returns the number of tokens resolved (0 when nothing matched); `Main.Log("[Import] resolved <token> → <CharacterName>")` per token.
  - `public static bool SetupTransfer.Import(string path)` — static entry point; `true` when the setup was replaced.
  - `internal static void SetupTransfer.Normalize(SavedBufferState s)` — replaces `null` `Buffs`, `CasterRanks`, `MountPreference`, `FuryWeaponPreference`, `ShortcutKeys` and each buff's `Wanted`/`Casters` with empty instances; sets `Version = 1`.
  - `internal void BubbleBuffSpellbookController.ReloadAfterImport(SavedBufferState imported)`.

- [x] **Step 1: `ResolvePending`.** Build `token → UniqueId` from `AllPartyUnits()` through `FirstWins`; keep only tokens that are in `CollectTokens(state.SavedState)`; none → return 0. Otherwise `MapIds` with: token in the map → its ID, everything else → itself. Recompute `state.HasPendingTokens`. Do not call `Save()` here; the caller does (see Step 2).
- [x] **Step 2: Hook in `BufferState.Recalculate`**, directly after `Bubble.RefreshGroup();` and before the `InputDirty || GroupIsDirty` check:
  ```csharp
  if (HasPendingTokens && SetupTransfer.ResolvePending(this) > 0)
      InputDirty = true;   // rebuild the buff list from the save before the Save() at the end of this method
  ```
  This is the only resolution site besides import: `Recalculate` runs on window open, on every execute and after `HandlePartyChanged` marked the input dirty, and it is the first thing that runs on a freshly loaded save. The rebuild (`RecalculateAvailableBuffs` → `InitialiseFromSave`) happens before the method's final `Save()`, which satisfies the spec's ordering constraint.
- [x] **Step 3: `Import(path)`.** Read and deserialize `SetupFile`; on `JsonException`/`IOException`, `Format != FormatName`, `FormatVersion > FormatVersion` constant or `Setup == null`: `GameLog(..."setup-import-rejected".i8()..., Color.red)`, `Main.Log("[Import] rejected <file>: <reason>")`, return `false` — before any write. Then: `Normalize(Setup)`; copy `SettingsPath` to the backup name if it exists; call `controller.ReloadAfterImport(Setup)`; `GameLog` with `string.Format("setup-import-done".i8(), applied, waitingNames)` where `applied` is the count from `ResolvePending` and `waitingNames` the `DisplayName` of every remaining token's character, comma-separated, or `"setup-import-none-waiting".i8()` when there is none. A `@pet` token counts as its own character. `Main.Log("[Import] <file>: applied <n>, waiting <m>")`.
- [x] **Step 4: `ReloadAfterImport(imported)`** in the controller: `save = imported; state.SavedState = imported;` → `state.HasPendingTokens = …` → `applied = SetupTransfer.ResolvePending(state)` → write `imported` to `SettingsPath` with the same serializer call as `BufferState.Save` → `state.InputDirty = true`. If the window exists, start a coroutine that waits one frame, destroys `Root`'s children, sets `WindowCreated = false` and calls `ShowBuffWindow()` (the pattern already used there for a changed party size); the settings toggles are rebuilt from the imported globals that way. Without a window (gamepad host) just `state.Recalculate(false)`. Return `applied` to `Import` (out parameter or return value).
  Nothing may call `state.Save()` between replacing `SavedState` and the rebuild: `Save()` writes the old in-memory `BubbleBuff` objects into the save.
- [x] **Step 5: Build.** Expected: `0 Error(s)`.
- [x] **Step 6: Commit** `feat(setup-transfer): import with backup, one-time token resolution`.

### Task 4: Buttons and texts

**Files:**
- Modify: `BuffIt2TheLimit/BubbleBuffer.cs` (`MakeSettings`, after the "Clear All Assignments" block)
- Modify: `BuffIt2TheLimit/Config/{en_GB,de_DE,fr_FR,ru_RU,zh_CN}.json`
- Modify: `README.md`

**Interfaces:**
- Consumes: `SetupTransfer.Export()`, `SetupTransfer.Import(string)`, `SetupTransfer.ExportsDir`.

- [x] **Step 1: Locale keys** (English texts; translate for the other four, technical terms stay English in de_DE):
  - `setup-export`: "Export setup"
  - `setup-export-tooltip`: "Writes your whole buff setup to a file in Mods/BuffIt2TheLimit/Exports. Use it to carry the setup to another playthrough or to share it."
  - `setup-export-done`: "Setup exported: {0}"
  - `setup-export-failed`: "Export failed, see the mod log"
  - `setup-import`: "Import setup"
  - `setup-import-tooltip`: "Lists the files in Mods/BuffIt2TheLimit/Exports, newest first. Put a setup someone shared with you into that folder."
  - `setup-import-warning`: "Replaces your current setup. A backup is written to UserSettings."
  - `setup-import-confirm`: "Replace setup? Click again"
  - `setup-import-empty`: "No files in Mods/BuffIt2TheLimit/Exports"
  - `setup-import-rejected`: "Import failed: {0} is not a setup file of this mod version"
  - `setup-import-done`: "Setup imported. Applied to {0} characters; waiting for: {1}"
  - `setup-import-none-waiting`: "nobody"
  Insert after the `settings-clear-all-tooltip` line in each file; verify BOM (`head -c3 | od -An -tx1`), JSON validity and equal key counts in all five.
- [x] **Step 2: Export button.** `MakeButton("setup-export".i8(), scrollContent)` with tooltip; click → `SetupTransfer.Export()`; the button text shows `setup-export-done` with the file name (or `setup-export-failed`) for 3 s, then reverts (coroutine pattern of the clear-all button).
- [x] **Step 3: Import button and file rows.** `MakeButton("setup-import".i8(), scrollContent)`; click toggles up to 8 file rows placed directly below it in the grid (`SetSiblingIndex`), rebuilt on every open: `Directory.GetFiles(ExportsDir, "*.json")` ordered by `File.GetLastWriteTime` descending; row label = file name without extension; no files or no folder → one row with `setup-import-empty` that does nothing. Each row carries the tooltip `setup-import-warning`. First click on a row sets its label to `setup-import-confirm` for 3 s; a second click within that time calls `SetupTransfer.Import(path)`. Rows are created inactive-safe: they are destroyed only when the list is closed or rebuilt by a click on the Import button, never by a click on themselves.
- [x] **Step 4: README.** A short section "Export and import a setup": where the buttons are, the folder `Mods/BuffIt2TheLimit/Exports`, that import replaces the setup and writes a backup to `UserSettings`, that characters not in the party get their setup when they join.
- [x] **Step 5: Build.** Expected: `0 Error(s)`.
- [x] **Step 6: Commit** `feat(ui): export and import buttons in the settings panel`.

### Task 5: In-game verification (Deck, DevBridge)

**Status 2026-12-23:** run on the Deck. Export, import, waiting companions, rejected files, an export and a foreign import in Drezen and a failure in the middle of an import all behave as specified. Not run: the "change stays after a reload" part of Step 4 and the German-width check of Step 6 (screenshots exist in English only).

**Status 2026-11-14:** Tasks 1-4 are implemented and committed (6f4e932, a759bea, 3530552, f7505c8 and the follow-up fix). Deviation: the locale keys of Task 4 Step 1 went in with Task 2, because `Export()` already reads two of them. The nine self-test cases pass off-game (the pure mapping code compiled with stub save types on .NET 8); the in-game run below is still open, the Deck was in use.

Needs the Deck free (check for a running game and ask the user first). Skill: `pathfinder-mods/.claude/skills/testing-mods-in-game/SKILL.md`. Deploy with `timeout 240 ./deploy.sh`.

- [x] **Step 1:** `invoke BuffIt2TheLimit.SetupTransfer.SelfTest` → `PASS 9/9`; the nine case lines are in `Player.log`.
- [x] **Step 2 (spec check 1):** in a save with a configured setup: `invoke BuffIt2TheLimit.SetupTransfer.Export`, read the file (no GUID-shaped unit IDs left in `Wanted`/`Casters`/`CasterRanks`/`MountPreference`), `invoke …Import <path>`; the settings file equals its pre-import copy apart from key order, `CollectTokens` is empty, the game log names the applied count, a backup file exists.
- [x] **Step 3 (spec check 2):** edit the export: one `@comp` token to a GUID of a companion not in the party, import → that entry is listed as waiting and stays in the settings file; `[Import] resolved` appears for the others only.
- [ ] **Step 4 (spec check 3, anti-goal):** after resolution change one resolved character's assignment in the window, reopen the window three times, reload the save → the change stays; no further `[Import] resolved` lines.
- [x] **Step 5 (spec check 4):** import a file with `"Format": "other"` and a non-JSON file → red game-log message, settings file byte-identical, no new backup.
- [ ] **Step 6:** screenshot of the settings panel with both buttons and the open file list; check layout in the German locale width.
- [x] **Step 7:** `bash bridge.sh quit`. Record the result in `claude-context/gotchas-ui.md` or `architecture.md` only if a new gotcha came up.
