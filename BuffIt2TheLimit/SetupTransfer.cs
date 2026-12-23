using BuffIt2TheLimit.Config;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem;
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.LogThreads.Common;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Parts;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace BuffIt2TheLimit {

    /// <summary>
    /// Export and import of a whole buff setup. A setup file is a SavedBufferState
    /// whose unit IDs are replaced by portable tokens, because a UniqueId is only
    /// valid inside one playthrough:
    ///   @main                              the main character
    ///   @merc:&lt;CharacterName&gt;              a custom companion (mercenary)
    ///   @pet:&lt;blueprint guid&gt;|&lt;owner token&gt; a pet, told apart by its owner
    ///   @comp:&lt;blueprint guid&gt;             a story companion
    /// Every token starts with '@'; a UniqueId never does. After an import the
    /// tokens stay in the save until their character is in the party, and are
    /// then replaced once (ResolvePending). On a collision with an entry the user
    /// made in the meantime, the user's entry wins.
    /// </summary>
    /// <summary>The export file: a SavedBufferState with tokens instead of unit IDs, plus a header.</summary>
    public class SetupFile {
        [JsonProperty]
        public string Format;
        [JsonProperty]
        public int FormatVersion;
        [JsonProperty]
        public string ModVersion;
        [JsonProperty]
        public string ExportedFrom;
        [JsonProperty]
        public SavedBufferState Setup;
    }

    public static class SetupTransfer {

        public const string FormatName = "bi2tl-setup";
        public const int FormatVersion = 1;
        private const string LogPrefix = "[Buff It 2 The Limit] ";

        public static string ExportsDir => Path.Combine(ModSettings.ModEntry.Path, "Exports");

        public const string TokenPrefix = "@";
        private const string MainToken = "@main";
        private const string MercPrefix = "@merc:";
        private const string PetPrefix = "@pet:";
        private const string CompPrefix = "@comp:";

        public static bool IsToken(string id) => id != null && id.StartsWith(TokenPrefix);

        /// <summary>
        /// Rewrites every unit ID in the save. map returns the new ID, the same ID
        /// to keep it, or null to drop the entry. When a rewritten key meets an
        /// existing one, the existing entry wins; Wanted sets are merged.
        /// The ID sites are listed on SavedBufferState.
        /// </summary>
        public static void MapIds(SavedBufferState s, Func<string, string> map) {
            if (s == null) return;
            Func<string, string> safe = id => id == null ? null : map(id);

            if (s.Buffs != null) {
                foreach (var buff in s.Buffs.Values) {
                    if (buff == null) continue;
                    if (buff.Wanted != null) {
                        var wanted = new HashSet<string>();
                        foreach (var id in buff.Wanted) {
                            var mapped = safe(id);
                            if (mapped != null) wanted.Add(mapped);
                        }
                        buff.Wanted = wanted;
                    }
                    if (buff.Casters != null) {
                        buff.Casters = MapKeys(buff.Casters, k => k?.Name,
                            (k, name) => new CasterKey { Name = name, Spellbook = k.Spellbook, SourceType = k.SourceType, SlotLevel = k.SlotLevel }, safe);
                    }
                }
            }
            if (s.CasterRanks != null)
                s.CasterRanks = MapKeys(s.CasterRanks, k => k, (k, id) => id, safe);
            if (s.FuryWeaponPreference != null)
                s.FuryWeaponPreference = MapKeys(s.FuryWeaponPreference, k => k, (k, id) => id, safe);
            if (s.MountPreference != null)
                s.MountPreference = MapMounts(s.MountPreference, safe);
        }

        // Entries whose key stays as it is go in first, so "existing wins" does not
        // depend on the dictionary's order.
        private static Dictionary<TKey, TValue> MapKeys<TKey, TValue>(Dictionary<TKey, TValue> source,
                Func<TKey, string> idOf, Func<TKey, string, TKey> withId, Func<string, string> map) {
            var result = new Dictionary<TKey, TValue>();
            var moved = new List<KeyValuePair<TKey, TValue>>();
            foreach (var kv in source) {
                var id = idOf(kv.Key);
                var mapped = map(id);
                if (mapped == null) continue;
                if (mapped == id)
                    result[kv.Key] = kv.Value;
                else
                    moved.Add(new KeyValuePair<TKey, TValue>(withId(kv.Key, mapped), kv.Value));
            }
            foreach (var kv in moved) {
                if (!result.ContainsKey(kv.Key))
                    result[kv.Key] = kv.Value;
            }
            return result;
        }

        // Rider and pet are mapped together: an entry is either two tokens or two
        // real IDs. While only one side can be resolved the entry waits unchanged.
        private static Dictionary<string, string> MapMounts(Dictionary<string, string> source, Func<string, string> map) {
            var result = new Dictionary<string, string>();
            var moved = new List<KeyValuePair<string, string>>();
            foreach (var kv in source) {
                var rider = map(kv.Key);
                var pet = map(kv.Value);
                if (rider == null || pet == null) continue;
                if (IsToken(rider) != IsToken(pet) || (rider == kv.Key && pet == kv.Value))
                    result[kv.Key] = kv.Value;
                else
                    moved.Add(new KeyValuePair<string, string>(rider, pet));
            }
            foreach (var kv in moved) {
                if (!result.ContainsKey(kv.Key))
                    result[kv.Key] = kv.Value;
            }
            return result;
        }

        /// <summary>Every token still in the save, over all ID sites.</summary>
        public static HashSet<string> CollectTokens(SavedBufferState s, bool mounts = true) {
            var tokens = new HashSet<string>();
            if (s == null) return tokens;
            void Add(string id) {
                if (IsToken(id)) tokens.Add(id);
            }
            if (s.Buffs != null) {
                foreach (var buff in s.Buffs.Values) {
                    if (buff == null) continue;
                    if (buff.Wanted != null)
                        foreach (var id in buff.Wanted) Add(id);
                    if (buff.Casters != null)
                        foreach (var key in buff.Casters.Keys) Add(key?.Name);
                }
            }
            if (s.CasterRanks != null)
                foreach (var id in s.CasterRanks.Keys) Add(id);
            if (s.FuryWeaponPreference != null)
                foreach (var id in s.FuryWeaponPreference.Keys) Add(id);
            if (mounts && s.MountPreference != null) {
                foreach (var kv in s.MountPreference) {
                    Add(kv.Key);
                    Add(kv.Value);
                }
            }
            return tokens;
        }

        /// <summary>
        /// Turns (token, unit id) pairs into a lookup. Two units with the same token
        /// (two mercenaries of the same name): the first one gets the setup.
        /// </summary>
        internal static Dictionary<string, string> FirstWins(IEnumerable<KeyValuePair<string, string>> tokenToId) {
            var result = new Dictionary<string, string>();
            foreach (var kv in tokenToId) {
                if (kv.Key != null && !result.ContainsKey(kv.Key))
                    result[kv.Key] = kv.Value;
            }
            return result;
        }

        public static string TokenFor(UnitEntityData unit) {
            if (unit == null) return null;
            if (unit == Game.Instance.Player.MainCharacter.Value) return MainToken;
            var pet = unit.Get<UnitPartPet>();
            if (pet != null)
                return PetPrefix + unit.OriginalBlueprint.AssetGuid + "|" + (TokenFor(pet.Master) ?? "");
            if (UnitHelper.IsCustomCompanion(unit))
                return MercPrefix + unit.CharacterName;
            return CompPrefix + unit.OriginalBlueprint.AssetGuid;
        }

        // One unit whose data throws (mod-added, broken blueprint) must not take the
        // export or the resolution of everybody else down with it: it gets no token.
        private static string SafeTokenFor(UnitEntityData unit) {
            try {
                return TokenFor(unit);
            } catch (Exception ex) {
                Main.Error(ex, "SetupTransfer.TokenFor");
                return null;
            }
        }

        /// <summary>
        /// Active party, companions in reserve and the pets of both, independent of
        /// the "show reserve" setting. Each character is followed by its pets.
        /// </summary>
        public static List<UnitEntityData> AllPartyUnits() {
            var result = new List<UnitEntityData>();
            var seen = new HashSet<string>();
            void Add(UnitEntityData unit) {
                if (unit != null && seen.Add(unit.UniqueId))
                    result.Add(unit);
            }
            void AddWithPets(UnitEntityData unit) {
                if (unit == null) return;
                Add(unit);
                var master = unit.Get<UnitPartPetMaster>();
                if (master == null) return;
                var pets = new List<UnitEntityData>();
                foreach (var petRef in master.Pets) {
                    var pet = petRef.Entity;
                    if (pet != null) pets.Add(pet);
                }
                pets.Sort((a, b) => string.Compare(a.UniqueId, b.UniqueId, StringComparison.Ordinal));
                foreach (var pet in pets) Add(pet);
            }
            var player = Game.Instance.Player;
            foreach (var unit in player.Party) AddWithPets(unit);
            // Party holds only the main character in the capital, PartyCharacters everyone
            foreach (var reference in player.PartyCharacters) AddWithPets(reference.Value);
            foreach (var unit in player.RemoteCompanions) AddWithPets(unit);
            return result;
        }

        /// <summary>A name for messages: who a token stands for.</summary>
        public static string DisplayName(string token) {
            try {
                if (token == MainToken)
                    return Game.Instance.Player.MainCharacter.Value?.CharacterName ?? token;
                if (token.StartsWith(MercPrefix))
                    return token.Substring(MercPrefix.Length);
                if (token.StartsWith(CompPrefix))
                    return BlueprintName(token.Substring(CompPrefix.Length)) ?? token;
                if (token.StartsWith(PetPrefix)) {
                    var rest = token.Substring(PetPrefix.Length);
                    var split = rest.IndexOf('|');
                    var guid = split < 0 ? rest : rest.Substring(0, split);
                    var owner = split < 0 ? "" : rest.Substring(split + 1);
                    var name = BlueprintName(guid) ?? guid;
                    return owner.Length == 0 ? name : $"{name} ({DisplayName(owner)})";
                }
            } catch (Exception ex) {
                Main.Error(ex, "SetupTransfer.DisplayName " + token);
            }
            return token;
        }

        private static string BlueprintName(string guid) {
            var name = ResourcesLibrary.TryGetBlueprint<BlueprintUnit>(guid)?.CharacterName;
            return string.IsNullOrEmpty(name) ? null : name;
        }

        /// <summary>
        /// Writes the whole setup to Exports/&lt;main character&gt;-&lt;date&gt;.json with tokens
        /// instead of unit IDs. Returns the path, or null when it failed.
        /// </summary>
        public static string Export() {
            try {
                var state = GlobalBubbleBuffer.Instance?.SpellbookController?.state;
                if (state == null)
                    throw new InvalidOperationException("the buff state is not loaded");

                state.Save();
                var setup = DeepCopy(state.SavedState);

                var tokenById = new Dictionary<string, string>();
                foreach (var unit in AllPartyUnits())
                    tokenById[unit.UniqueId] = SafeTokenFor(unit);
                // Tokens still waiting from an earlier import pass through, so a re-shared
                // setup keeps them. IDs of units that are gone cannot be named and are dropped.
                MapIds(setup, id => tokenById.TryGetValue(id, out var token) ? token : IsToken(id) ? id : null);

                var mainName = Game.Instance.Player.MainCharacter.Value?.CharacterName;
                if (string.IsNullOrWhiteSpace(mainName)) mainName = "setup";
                var file = new SetupFile {
                    Format = FormatName,
                    FormatVersion = FormatVersion,
                    ModVersion = ModSettings.ModEntry.Info.Version,
                    ExportedFrom = mainName,
                    Setup = setup,
                };

                var safeName = string.Join("_", mainName.Split(Path.GetInvalidFileNameChars()));
                var fileName = $"{safeName}-{DateTime.Now:yyyy-MM-dd-HHmmss}.json";
                Directory.CreateDirectory(ExportsDir);
                var path = Path.Combine(ExportsDir, fileName);
                using (var writer = File.CreateText(path)) {
                    var serializer = JsonSerializer.CreateDefault();
                    serializer.Formatting = Formatting.Indented;
                    serializer.Serialize(writer, file);
                }

                Main.Log($"[Export] wrote {path}, {tokenById.Count} characters, {setup.Buffs.Count} buffs");
                GameLog(string.Format("setup-export-done".i8(), fileName), Color.blue);
                return path;
            } catch (Exception ex) {
                Main.Error(ex, "[Export] failed");
                GameLog("setup-export-failed".i8(), Color.red);
                return null;
            }
        }

        /// <summary>
        /// Replaces the tokens whose character is in the party (active, reserve, pets)
        /// by that character's UniqueId. Returns how many tokens were used up. A token
        /// is applied once: afterwards it is gone from the save. The caller rebuilds the
        /// buff list from the save before the next Save().
        /// </summary>
        public static int ResolvePending(BufferState state) {
            var save = state?.SavedState;
            if (save == null) return 0;
            try {
                var pending = CollectTokens(save);
                if (pending.Count == 0) {
                    state.HasPendingTokens = false;
                    return 0;
                }
                var units = AllPartyUnits();
                var matched = FirstWins(units.Select(u => new KeyValuePair<string, string>(SafeTokenFor(u), u.UniqueId)))
                    .Where(kv => pending.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (matched.Count == 0) return 0;

                var outsideMounts = CollectTokens(save, mounts: false);
                MapIds(save, id => matched.TryGetValue(id, out var unitId) ? unitId : id);

                // A mount preference waits until rider and pet are both there, so a matched
                // token can still be in the save: count only those that changed something.
                var left = CollectTokens(save);
                state.HasPendingTokens = left.Count > 0;
                int resolved = 0;
                foreach (var kv in matched) {
                    if (left.Contains(kv.Key) && !outsideMounts.Contains(kv.Key)) continue;
                    resolved++;
                    var name = units.FirstOrDefault(u => u.UniqueId == kv.Value)?.CharacterName;
                    Main.Log($"[Import] resolved {kv.Key} → {name}");
                }
                return resolved;
            } catch (Exception ex) {
                // Never block the buff window; the tokens wait until the next game load.
                Main.Error(ex, "[Import] resolving tokens");
                state.HasPendingTokens = false;
                return 0;
            }
        }

        /// <summary>
        /// Replaces the current setup by the one in the file. A file that is not a
        /// setup of this format changes nothing. The old settings file is copied to
        /// bi2tl-&lt;GameId&gt;.backup-&lt;time&gt;.json first. Returns true when the setup was replaced.
        /// </summary>
        public static bool Import(string path) {
            var fileName = Path.GetFileName(path);
            SetupFile file = null;
            string reason = null;
            var controller = GlobalBubbleBuffer.Instance?.SpellbookController;
            if (controller?.state == null) {
                reason = "the buff state is not loaded";
            } else {
                try {
                    using var reader = File.OpenText(path);
                    using var json = new JsonTextReader(reader);
                    file = JsonSerializer.CreateDefault().Deserialize<SetupFile>(json);
                } catch (Exception ex) {
                    reason = $"{ex.GetType().Name}: {ex.Message}";
                }
                if (reason == null) {
                    if (file == null) reason = "the file is empty";
                    else if (file.Format != FormatName) reason = $"Format is \"{file.Format}\", expected \"{FormatName}\"";
                    else if (file.FormatVersion > FormatVersion) reason = $"FormatVersion {file.FormatVersion} is newer than {FormatVersion}";
                    else if (file.Setup == null) reason = "no Setup in the file";
                }
            }
            if (reason != null) {
                Main.Log($"[Import] rejected {fileName}: {reason}");
                GameLog(string.Format("setup-import-rejected".i8(), fileName), Color.red);
                return false;
            }

            try {
                Normalize(file.Setup);

                // Flush what is in memory, then keep a copy of the setup that is about to go.
                controller.state.Save();
                var settingsPath = BubbleBuffSpellbookController.SettingsPath;
                var backup = settingsPath.Substring(0, settingsPath.Length - ".json".Length)
                    + $".backup-{DateTime.Now:yyyy-MM-dd-HHmmss}.json";
                File.Copy(settingsPath, backup, true);

                int applied = controller.ReloadAfterImport(file.Setup);

                var present = new HashSet<string>(AllPartyUnits().Select(SafeTokenFor));
                var waiting = CollectTokens(file.Setup).Where(t => !present.Contains(t)).Select(DisplayName)
                    .Distinct().OrderBy(n => n, StringComparer.CurrentCulture).ToList();
                Main.Log($"[Import] {fileName}: applied {applied}, waiting {waiting.Count}, backup {Path.GetFileName(backup)}");
                GameLog(string.Format("setup-import-done".i8(), applied,
                    waiting.Count == 0 ? "setup-import-none-waiting".i8() : string.Join(", ", waiting)), Color.blue);
                return true;
            } catch (Exception ex) {
                Main.Error(ex, $"[Import] {fileName} failed");
                GameLog(string.Format("setup-import-failed".i8(), fileName), Color.red);
                return false;
            }
        }

        /// <summary>A hand-edited file may leave collections out; the rest of the mod expects them.</summary>
        internal static void Normalize(SavedBufferState s) {
            s.Buffs ??= new();
            foreach (var key in s.Buffs.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList())
                s.Buffs.Remove(key);
            foreach (var buff in s.Buffs.Values) {
                buff.Wanted ??= new();
                buff.Wanted.Remove(null);
                buff.Casters ??= new();
                foreach (var key in buff.Casters.Keys.ToList()) {
                    if (key.Name == null)
                        buff.Casters.Remove(key);
                    else if (buff.Casters[key] == null)
                        buff.Casters[key] = new SavedCasterState();
                }
            }
            s.CasterRanks ??= new();
            s.MountPreference ??= new();
            foreach (var rider in s.MountPreference.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList())
                s.MountPreference.Remove(rider);
            s.FuryWeaponPreference ??= new();
            s.ShortcutKeys ??= new();
            // A value this version does not know would break the settings panel for good
            var defaults = new SavedBufferState();
            if (!Enum.IsDefined(typeof(SourcePriority), s.GlobalSourcePriority))
                s.GlobalSourcePriority = defaults.GlobalSourcePriority;
            if (!Enum.IsDefined(typeof(UmdMode), s.UmdMode))
                s.UmdMode = defaults.UmdMode;
            s.Version = 1;
        }

        internal static SavedBufferState DeepCopy(SavedBufferState s) =>
            JsonConvert.DeserializeObject<SavedBufferState>(JsonConvert.SerializeObject(s));

        /// <summary>One line in the game's message log, and in the mod log.</summary>
        internal static void GameLog(string text, Color color) {
            Main.Log(text);
            try {
                var message = new CombatLogMessage(LogPrefix + text, color, PrefixIcon.None);
                var messageLog = LogThreadService.Instance.m_Logs[LogChannelType.Common].First(x => x is MessageLogThread);
                messageLog.AddMessage(message);
            } catch (Exception ex) {
                Main.Error(ex, "SetupTransfer.GameLog");
            }
        }

#if DEBUG
        /// <summary>
        /// Pins the mapping rules without game objects. Called through DevBridge:
        /// invoke BuffIt2TheLimit.SetupTransfer.SelfTest
        /// </summary>
        public static string SelfTest() {
            var failed = new List<string>();
            int count = 0;
            void Case(string name, Func<bool> check) {
                count++;
                bool ok;
                try {
                    ok = check();
                } catch (Exception ex) {
                    ok = false;
                    Main.Log($"[SetupTransfer.SelfTest] {name}: {ex}");
                }
                Main.Log($"[SetupTransfer.SelfTest] {name}: {(ok ? "ok" : "FAIL")}");
                if (!ok) failed.Add(name);
            }
            Func<string, string> Table(Dictionary<string, string> table) => id => table.TryGetValue(id, out var m) ? m : id;
            var book = Guid.NewGuid();
            BuffKey BuffKeyOf(SavedBufferState s) => s.Buffs.Keys.First();
            SavedBufferState Make(IEnumerable<string> wanted, IEnumerable<string> casters) {
                var buff = new SavedBuffState { Wanted = new HashSet<string>(wanted) };
                foreach (var c in casters)
                    buff.Casters[new CasterKey { Name = c, Spellbook = book, SourceType = BuffSourceType.Scroll }] = new SavedCasterState { Cap = c.Length };
                var s = new SavedBufferState();
                s.Buffs[default] = buff;
                return s;
            }
            SavedBuffState Buff(SavedBufferState s) => s.Buffs[BuffKeyOf(s)];
            bool HasCaster(SavedBufferState s, string name) =>
                Buff(s).Casters.ContainsKey(new CasterKey { Name = name, Spellbook = book, SourceType = BuffSourceType.Scroll });

            Case("roundtrip", () => {
                var s = Make(new[] { "a", "b" }, new[] { "a" });
                s.CasterRanks["a"] = 2;
                s.MountPreference["a"] = "p";
                s.FuryWeaponPreference["a"] = "w-guid";
                MapIds(s, Table(new Dictionary<string, string> { { "a", "@main" }, { "b", "@comp:x" }, { "p", "@pet:y|@main" } }));
                bool tokens = Buff(s).Wanted.SetEquals(new[] { "@main", "@comp:x" }) && HasCaster(s, "@main")
                    && s.CasterRanks["@main"] == 2 && s.MountPreference["@main"] == "@pet:y|@main"
                    && s.FuryWeaponPreference["@main"] == "w-guid";
                MapIds(s, Table(new Dictionary<string, string> { { "@main", "a" }, { "@comp:x", "b" }, { "@pet:y|@main", "p" } }));
                return tokens && Buff(s).Wanted.SetEquals(new[] { "a", "b" }) && HasCaster(s, "a") && Buff(s).Casters.Count == 1
                    && s.CasterRanks.Count == 1 && s.CasterRanks["a"] == 2
                    && s.MountPreference.Count == 1 && s.MountPreference["a"] == "p"
                    && s.FuryWeaponPreference.Count == 1 && s.FuryWeaponPreference["a"] == "w-guid";
            });
            Case("drop-null", () => {
                var s = Make(new[] { "a", "b" }, new[] { "a", "b" });
                s.CasterRanks["b"] = 1;
                MapIds(s, id => id == "b" ? null : id);
                return Buff(s).Wanted.SetEquals(new[] { "a" }) && HasCaster(s, "a") && !HasCaster(s, "b")
                    && s.CasterRanks.Count == 0;
            });
            Case("collision-existing-wins", () => {
                var s = Make(new string[0], new[] { "@main", "real" });
                var mine = Buff(s).Casters[new CasterKey { Name = "real", Spellbook = book, SourceType = BuffSourceType.Scroll }];
                s.CasterRanks["@main"] = 5;
                s.CasterRanks["real"] = 1;
                s.FuryWeaponPreference["@main"] = "imported";
                s.FuryWeaponPreference["real"] = "mine";
                MapIds(s, Table(new Dictionary<string, string> { { "@main", "real" } }));
                return s.CasterRanks.Count == 1 && s.CasterRanks["real"] == 1
                    && Buff(s).Casters.Count == 1
                    && ReferenceEquals(Buff(s).Casters[new CasterKey { Name = "real", Spellbook = book, SourceType = BuffSourceType.Scroll }], mine)
                    && s.FuryWeaponPreference.Count == 1 && s.FuryWeaponPreference["real"] == "mine";
            });
            Case("wanted-union", () => {
                var s = Make(new[] { "@main", "real" }, new string[0]);
                MapIds(s, Table(new Dictionary<string, string> { { "@main", "real" } }));
                return Buff(s).Wanted.SetEquals(new[] { "real" });
            });
            Func<string, string> exportMap = id => id == "known" ? "@main" : IsToken(id) ? id : null;
            Case("export-keeps-tokens", () => {
                var s = Make(new[] { "known", "@comp:z" }, new string[0]);
                MapIds(s, exportMap);
                return Buff(s).Wanted.SetEquals(new[] { "@main", "@comp:z" });
            });
            Case("export-drops-unknown", () => {
                var s = Make(new[] { "known", "gone" }, new[] { "gone" });
                s.CasterRanks["gone"] = 3;
                s.MountPreference["known"] = "gone";
                MapIds(s, exportMap);
                return Buff(s).Wanted.SetEquals(new[] { "@main" }) && Buff(s).Casters.Count == 0
                    && s.CasterRanks.Count == 0 && s.MountPreference.Count == 0;
            });
            Case("duplicate-token-first-wins", () => {
                var lookup = FirstWins(new[] {
                    new KeyValuePair<string, string>("@merc:Bob", "first"),
                    new KeyValuePair<string, string>("@merc:Bob", "second"),
                    new KeyValuePair<string, string>("@main", "m"),
                });
                return lookup.Count == 2 && lookup["@merc:Bob"] == "first" && lookup["@main"] == "m";
            });
            Case("mount-waits-for-both", () => {
                var s = new SavedBufferState();
                s.MountPreference["@main"] = "@pet:y|@main";
                MapIds(s, Table(new Dictionary<string, string> { { "@main", "real" } }));
                bool waits = s.MountPreference.Count == 1 && s.MountPreference["@main"] == "@pet:y|@main";
                MapIds(s, Table(new Dictionary<string, string> { { "@main", "real" }, { "@pet:y|@main", "petid" } }));
                return waits && s.MountPreference.Count == 1 && s.MountPreference["real"] == "petid";
            });
            Case("collect", () => {
                var s = Make(new[] { "a", "@t1" }, new[] { "b", "@t2" });
                s.CasterRanks["@t3"] = 1;
                s.CasterRanks["c"] = 1;
                s.MountPreference["@t4"] = "@t5";
                s.MountPreference["d"] = "e";
                s.FuryWeaponPreference["@t6"] = "@not-an-id";
                return CollectTokens(s).SetEquals(new[] { "@t1", "@t2", "@t3", "@t4", "@t5", "@t6" });
            });

            var result = failed.Count == 0 ? $"PASS {count}/{count}" : "FAIL: " + string.Join(", ", failed);
            Main.Log("[SetupTransfer.SelfTest] " + result);
            return result;
        }
#endif
    }
}
