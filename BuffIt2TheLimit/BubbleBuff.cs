using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using System;
using System.Collections.Generic;
using System.Linq;
using UniRx;
using Kingmaker.UnitLogic.Mechanics.Actions;
using BuffIt2TheLimit.Extensions;
using Newtonsoft.Json;
using Kingmaker.Blueprints;
using Kingmaker.Utility;
using static Kingmaker.Blueprints.BlueprintAbilityResource;
using UnityEngine;

namespace BuffIt2TheLimit {

    public struct BuffKey {
        [JsonProperty]
        public readonly Guid Guid;
        [JsonProperty]
        public readonly Metamagic MetamagicMask;
        [JsonProperty]
        public readonly bool Archmage;

        public BuffKey(AbilityData ability, bool archmage) {
            Guid = SpellGuid(ability);
            if (ability.IsMetamagicked())
                MetamagicMask = ability.MetamagicData.MetamagicMask;
            else
                MetamagicMask = 0;
            Archmage = archmage;
        }

        private BuffKey(Guid guid, Metamagic metamagicMask, bool archmage) {
            Guid = guid;
            MetamagicMask = metamagicMask;
            Archmage = archmage;
        }

        // Magic Deceiver fusions share template blueprints (MagicHackDefaultSlot1-10), one per fusion
        // slot and identical across casters. Keying by the template merged two Deceivers' slot-1
        // fusions into one buff, so identify a fusion by what it is made of instead.
        public static Guid SpellGuid(AbilityData ability) {
            var hack = ability.MagicHackData;
            if (hack == null)
                return ability.Blueprint.AssetGuid.m_Guid;
            var parts = $"MagicHack|{hack.Spell1?.AssetGuid}|{hack.Spell2?.AssetGuid}|{hack.DeliverBlueprint?.AssetGuid}";
            using (var md5 = System.Security.Cryptography.MD5.Create()) {
                return new Guid(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(parts)));
            }
        }

        // Key a fused spell had before 1.21.7 (template blueprint), for migrating saved configs.
        public static BuffKey? LegacyFusionKey(AbilityData ability, bool archmage) {
            if (ability.MagicHackData == null)
                return null;
            var key = new BuffKey(ability, archmage);
            return new BuffKey(ability.Blueprint.AssetGuid.m_Guid, key.MetamagicMask, archmage);
        }

        public BuffKey(BlueprintGuid blueprintGuid) {
            Guid = blueprintGuid.m_Guid;
            MetamagicMask = 0;
            Archmage = false;
        }

        public override bool Equals(object obj) {
            return obj is BuffKey key &&
                   Guid.Equals(key.Guid) &&
                   MetamagicMask == key.MetamagicMask &&
                   Archmage == key.Archmage;
        }

        public override int GetHashCode() {
            int hashCode = 1282151259;
            hashCode = hashCode * -1521134295 + Guid.GetHashCode();
            hashCode = hashCode * -1521134295 + MetamagicMask.GetHashCode();
            hashCode = hashCode * -1521134295 + Archmage.GetHashCode();
            return hashCode;
        }
    }
    public class BubbleBuff {
        public HashSet<BuffGroup> InGroups = new HashSet<BuffGroup> { BuffGroup.Long };
        public AbilityData Spell;
        HashSet<string> wanted = new();
        HashSet<string> notWanted = new();
        HashSet<string> given = new();
        public HashSet<Guid> IgnoreForOverwriteCheck = new();

        public bool IsMass;

        public readonly BuffKey Key;
        public readonly BuffKey? LegacyKey;

        public HideReason HiddenBecause;

        public bool Hidden { get { return HiddenBecause != 0; } }

        public AbilityCombinedEffects BuffsApplied;

        public int Requested {
            get => wanted.Count;
        }
        public int Fulfilled {
            get => given.Count;
        }

        public int Available {
            get => CasterQueue.Sum(caster => caster.AvailableCredits);
        }
        public (int, int) AvailableAndSelfOnly {
            get {
                var normal = 0;
                var self = 0;
                foreach (var c in CasterQueue) {
                    if (c.clamp == 1)
                        self += c.AvailableCredits;
                    else
                        normal += c.AvailableCredits;
                }

                return (normal, self);
            }
        }

        private string metaMagicRendered = null;
        private string MetaMagicFlags {
            get {
                if (IsActivatable || Metamagics == null)
                    return "";
                if (metaMagicRendered == null) {
                    metaMagicRendered = "[";
                    foreach (Metamagic flag in Enum.GetValues(typeof(Metamagic))) {
                        if (Spell.MetamagicData.Has(flag))
                            metaMagicRendered += flag.Initial();
                    }
                    metaMagicRendered += "]";
                }
                return metaMagicRendered;

            }

        }


        public string Name => IsActivatable ? ActivatableSource.Blueprint.Name
            : Key.Archmage ? "Archmage Armor"
            : Spell.Name;
        public string NameMeta => IsActivatable ? Name : $"{Spell.Name} {MetaMagicFlags}";
        public Sprite Icon => IsActivatable ? ActivatableSource.Blueprint.Icon
            : (Spell?.MagicHackData != null ? Spell.Icon : Spell?.Blueprint?.Icon);


        public bool UnitWants(UnitEntityData unit) => wanted.Contains(unit.UniqueId);
        public bool UnitWantsRemoved(UnitEntityData unit) => notWanted.Contains(unit.UniqueId);
        public bool UnitGiven(UnitEntityData unit) => given.Contains(unit.UniqueId);

        public List<BuffProvider> CasterQueue = new();
        public List<(string, BuffProvider)> ActualCastQueue;
        // Activatables only: providers whose toggle was already running and counted as
        // satisfying this entry at validation time. They never enter ActualCastQueue, so the
        // combat-start pass needs them separately to put a running song under its round limit.
        public List<BuffProvider> AlreadyOnQueue = new();

        public Metamagic[] Metamagics;

        public BubbleBuff(AbilityData spell, bool archmageArmor) {
            this.Spell = spell;
            this.NameLower = spell.Name.ToLower();
            this.Key = new BuffKey(spell, archmageArmor);
            this.LegacyKey = BuffKey.LegacyFusionKey(spell, archmageArmor);

            if (Spell.IsMetamagicked()) {
                Metamagics = spell.GetMetamagicks().ToArray();
            }
        }

        public BubbleBuff(Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbility activatable) {
            this.ActivatableSource = activatable;
            this.Spell = null;
            this.IsActivatable = true;
            var blueprint = activatable.Blueprint;
            this.NameLower = blueprint.Name.ToLower();
            this.Key = new BuffKey(blueprint.AssetGuid);
            this.Category = Category.Song;
            this.BuffsApplied = new AbilityCombinedEffects(Enumerable.Empty<IBeneficialEffect>());
            this.ActivatableGroup = blueprint.Group;
        }

        public Action OnUpdate = null;
        internal String NameLower;
        internal Spellbook book;
        internal Category Category = Category.Buff;
        internal SavedBuffState SavedState;
        public int SourcePriorityOverride = -1; // -1 = use global
        public bool UseSpells = true;
        public bool UseScrolls = true;
        public bool UsePotions = true;
        public bool UseEquipment = true;
        public bool UseExtendRod;
        public bool CastOnCombatStart;
        public int DeactivateAfterRounds;
        public bool DeactivateAfterCombat;
        // Either limit makes the RoundLimitHandler track activations of this toggle.
        public bool HasTurnOffRule => DeactivateAfterRounds > 0 || DeactivateAfterCombat;
        public bool IsActivatable;
        public bool IsSong => IsActivatable && Category == Category.Song;
        public Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbility ActivatableSource;
        public Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbilityGroup ActivatableGroup;

        public void AddProvider(UnitEntityData provider, Spellbook book, AbilityData spell, AbilityData baseSpell, IReactiveProperty<int> credits, bool newCredit, int creditClamp, int u, BuffSourceType sourceType = BuffSourceType.Spell, Kingmaker.Items.ItemEntity sourceItem = null) {
            if (this.book == null) {
                this.book = book;
            }

            int level = (baseSpell ?? spell).SpellLevel;
            // A spontaneous spell can sit in the same book at several levels (Spell Slot Freedom
            // puts copies on higher levels). Each level has its own slots, so it needs its own
            // provider. Compare levels, not the credits objects: prepared casters get a new
            // credits object per memorized slot, and those must keep adding up in one provider.
            bool spontaneousSlots = level > 0 && book != null && book.Blueprint.Spontaneous
                && !book.Blueprint.IsArcanist && spell.MagicHackData == null;
            bool otherLevelKnown = false;

            foreach (var buffer in CasterQueue) {
                if (buffer.who == provider && buffer.book?.Blueprint.AssetGuid == book?.Blueprint.AssetGuid
                    && buffer.SourceType == sourceType) {
                    if (spontaneousSlots && buffer.SlottedSpell.SpellLevel != level) {
                        otherLevelKnown = true;
                        continue;
                    }
                    if (!Key.Archmage && newCredit)
                        buffer.AddCredits(1);
                    return;
                }
            }

            var providerHandle = new BuffProvider(credits) {
                SlotLevel = otherLevelKnown ? level : 0,
                SlotsPerDay = spontaneousSlots ? credits.Value : -1,
                who = provider,
                spent = 0,
                clamp = creditClamp,
                SlotsPerCast = CreditsNeeded(spell),
                book = book,
                spell = spell,
                baseSpell = baseSpell,
                CharacterIndex = u,
                ArchmageArmor = this.Key.Archmage,
                SourceType = sourceType,
                SourceItem = sourceItem
            };

            //providerHandle.InstallDebugListeners();
            CasterQueue.Add(providerHandle);
        }

        internal void SetUnitWants(UnitEntityData unit, bool v) {
            if (v) {
                wanted.Add(unit.UniqueId);
                notWanted.Remove(unit.UniqueId);
            } else {
                wanted.Remove(unit.UniqueId);
                notWanted.Add(unit.UniqueId);
            }
        }

        public void InitialiseFromSave(SavedBuffState state) {
            if (state.InGroups != null) {
                InGroups = new HashSet<BuffGroup>(state.InGroups);
            } else {
                InGroups = new HashSet<BuffGroup> { state.InGroup };
            }
            SourcePriorityOverride = state.SourcePriorityOverride;
            for (int i = 0; i < Bubble.ConfigGroup.Count; i++) {
                UnitEntityData u = Bubble.ConfigGroup[i];
                // Wanted can be null when the JSON holds an explicit null (hand-edited
                // or very old save) — the field initializer only covers a missing key
                if (state.Wanted != null && state.Wanted.Contains(u.UniqueId))
                    SetUnitWants(u, true);
            }
            if (state.IgnoreForOverwriteCheck != null) {
                IgnoreForOverwriteCheck = state.IgnoreForOverwriteCheck.Select(gstr => Guid.TryParse(gstr, out var guid) ? guid : Guid.Empty)
                    .Where(guid => guid != Guid.Empty).ToHashSet();
            }
            UseSpells = state.UseSpells;
            UseScrolls = state.UseScrolls;
            UsePotions = state.UsePotions;
            UseEquipment = state.UseEquipment;
            UseExtendRod = state.UseExtendRod;
            CastOnCombatStart = state.CastOnCombatStart;
            DeactivateAfterRounds = state.DeactivateAfterRounds;
            DeactivateAfterCombat = state.DeactivateAfterCombat;
            SetHidden(HideReason.Blacklisted, state.Blacklisted);
            foreach (var caster in CasterQueue) {
                // The first load with one provider per spell level: a higher level takes over
                // what was set for the caster, or a banned caster would start casting again
                if (state.Casters.TryGetValue(caster.Key, out var casterState)
                    || (caster.SlotLevel > 0 && state.Casters.TryGetValue(caster.Key.WithSlotLevel(0), out casterState))) {
                    caster.Banned = casterState.Banned;
                    caster.CustomCap = casterState.Cap;
                    caster.PriorityOverride = casterState.PriorityOverride;
                    caster.ShareTransmutation = casterState.ShareTransmutation;
                    caster.PowerfulChange = casterState.PowerfulChange;
                    caster.ReservoirCLBuff = casterState.ReservoirCLBuff;
                    caster.AzataZippyMagic = casterState.UseAzataZippyMagic;
                }
            }
        }

        public void Invalidate() {
            foreach (var caster in CasterQueue) {
                if (caster == null) continue;

                // For item-backed providers (Scroll/Potion/Equipment) the real inventory is
                // already authoritative via BufferState.RefreshItemStock(); refunding here would
                // re-add credits that were actually consumed by Inventory.Remove()/Charges--.
                if (!caster.IsItemSource) {
                    caster.AddCredits(caster.spent);
                }
                caster.spent = 0;
                caster.MaxCap = caster.AvailableCreditsNoCap;
            }
            given.Clear();

            if (ActualCastQueue != null)
                ActualCastQueue.Clear();

        }

        public bool CanTarget(UnitEntityData who) {
            foreach (var caster in CasterQueue) {
                if (caster.CanTarget(who.UniqueId))
                    return true;
            }
            return false;
        }

        internal static int CreditsNeeded(AbilityData spell) {
            if (spell.ConvertedFrom != null) {
                return CreditsNeeded(spell.ConvertedFrom);
            }

            if (spell.Spellbook == null)
                return 1;

            if (spell.Spellbook.Blueprint.Spontaneous) {
                return 1;
            }
            else {
                if (spell.SpellSlot?.LinkedSlots != null && (spell.SpellSlot?.IsOpposition ?? false)) {
                    return spell.SpellSlot.LinkedSlots.Count();
                }
                else {
                    return 1;
                }
            }
        }

        public void Validate() {
            if (IsActivatable) {
                ValidateActivatable();
                return;
            }
            if (IsMass) {
                ValidateMass();
                return;
            }
            var activePartyIds = new HashSet<string>(Bubble.Group.Select(u => u.UniqueId));

            foreach (var target in wanted) {
                // Skip reserve characters — can't buff someone not in the active party
                if (!activePartyIds.Contains(target)) continue;

                for (int n = 0; n < CasterQueue.Count; n++) {
                    var caster = CasterQueue[n];

                    // Skip reserve casters — can't cast if not in the active party
                    if (!activePartyIds.Contains(caster.who.UniqueId)) continue;

                    // Skip disabled source types
                    if (caster.SourceType == BuffSourceType.Spell && !UseSpells) continue;
                    if (caster.SourceType == BuffSourceType.Scroll && !UseScrolls) continue;
                    if (caster.SourceType == BuffSourceType.Potion && !UsePotions) continue;
                    if (caster.SourceType == BuffSourceType.Equipment && !UseEquipment) continue;

                    // Available Credit check incorporating Azata Zippy Magic
                    var numberOfSpellCastsByCaster = ActualCastQueue?.Where(x => x.Item2 == caster).Count() ?? 0;
                    var creditsNeeded = CreditsNeeded(caster.spell);
                    // The secondary Zippy cast is free, it needs neither credits nor a slot
                    bool isFreeZippyCast = caster.AzataZippyMagic && numberOfSpellCastsByCaster % 2 == 1;
                    var hasAvailableCredits = isFreeZippyCast
                        ? caster.AvailableCredits >= 0
                        : caster.AvailableCredits >= creditsNeeded && caster.HasFreeSlot;

                    if (hasAvailableCredits) {
                        // Skip providers whose underlying spell/ability is no longer available
                        // (e.g., prepared spell slot already cast). This allows fallback to
                        // alternative sources like potions or scrolls.
                        if (!caster.SlottedSpell.IsAvailable) continue;

                        //Main.Verbose($"checking if: {caster.who.CharacterName} => {Name} => {Bubble.Group[i].CharacterName}");
                        if (!caster.CanTarget(target)) continue;

                        //Main.Verbose($"casting: {caster.who.CharacterName} => {Name} => {Bubble.Group[i].CharacterName}");

                        // Azata Zippy Magic - only charge credits if not prime cast
                        if (!caster.AzataZippyMagic || (caster.AzataZippyMagic && numberOfSpellCastsByCaster % 2 == 0)) {
                            // Check for opposition school
                            caster.ChargeCredits(creditsNeeded);
                            caster.spent += creditsNeeded;
                        }
                        given.Add(target);

                        if (ActualCastQueue == null)
                            ActualCastQueue = new();
                        ActualCastQueue.Add((target, caster));
                        break;
                    }
                }
            }
        }

        private void ValidateMass() {
            if (wanted.Count == 0) return;

            var activePartyIds = new HashSet<string>(Bubble.Group.Select(u => u.UniqueId));

            // Azata Zippy Magic is disabled for IsMass spells in EngineCastingHandler,
            // so no Zippy credit adjustment needed here.

            // For mass/communal spells: find one caster, consume one credit, cast once.
            // All wanted targets are marked as given since the spell affects everyone.
            for (int n = 0; n < CasterQueue.Count; n++) {
                var caster = CasterQueue[n];

                // Skip reserve casters — can't cast if not in the active party
                if (!activePartyIds.Contains(caster.who.UniqueId)) continue;

                // Skip disabled source types
                if (caster.SourceType == BuffSourceType.Spell && !UseSpells) continue;
                if (caster.SourceType == BuffSourceType.Scroll && !UseScrolls) continue;
                if (caster.SourceType == BuffSourceType.Potion && !UsePotions) continue;
                if (caster.SourceType == BuffSourceType.Equipment && !UseEquipment) continue;

                var creditsNeeded = CreditsNeeded(caster.spell);
                if (caster.AvailableCredits < creditsNeeded || !caster.HasFreeSlot) continue;
                if (!caster.SlottedSpell.IsAvailable) continue;

                // Find a wanted target this caster can reach (game distributes to all allies)
                string validTarget = null;
                foreach (var t in wanted) {
                    if (!activePartyIds.Contains(t)) continue; // Skip reserve targets
                    if (caster.CanTarget(t)) {
                        validTarget = t;
                        break;
                    }
                }
                if (validTarget == null) continue;

                caster.ChargeCredits(creditsNeeded);
                caster.spent += creditsNeeded;

                if (ActualCastQueue == null)
                    ActualCastQueue = new();
                ActualCastQueue.Add((validTarget, caster));

                // Mark all wanted targets in the active party as given
                foreach (var target in wanted) {
                    if (activePartyIds.Contains(target))
                        given.Add(target);
                }

                return;
            }
        }

        // Explains why Validate would reject this caster, without side effects.
        // Used by Combat Start diagnostics to surface silent rejections in Player.log.
        internal string DiagnoseCaster(BuffProvider caster) {
            if (caster == null) return "caster=null";
            var activePartyIds = new HashSet<string>(Bubble.Group.Select(u => u.UniqueId));

            if (IsActivatable) {
                var src = caster.ActivatableSource ?? ActivatableSource;
                if (src == null) return "activatable source=null";
                if (Category != Category.Song && !UnitWants(caster.who)) return $"caster '{caster.who?.CharacterName}' not in wanted set";
                if (BuffExecutor.IsEffectivelyOn(caster.who, src)) return "already on";
                if (caster.Banned) return "banned";
                if (!src.IsAvailable) {
                    if (!src.IsAvailableByResources) return "not available (no resources)";
                    if (src.Blueprint.OnlyInCombat && !caster.who.IsInCombat) return "not available (combat-only, unit not in combat yet)";
                    if (src.TemporarilyDisabled) return "not available (temporarily disabled)";
                    return "not available (restrictions)";
                }
                return "ok";
            }

            if (!activePartyIds.Contains(caster.who.UniqueId)) return $"caster '{caster.who?.CharacterName}' not in active party";

            switch (caster.SourceType) {
                case BuffSourceType.Spell when !UseSpells: return "UseSpells=false";
                case BuffSourceType.Scroll when !UseScrolls: return "UseScrolls=false";
                case BuffSourceType.Potion when !UsePotions: return "UsePotions=false";
                case BuffSourceType.Equipment when !UseEquipment: return "UseEquipment=false";
            }

            if (caster.spell == null && caster.SourceType != BuffSourceType.Song) return "spell=null";

            int creditsNeeded = caster.spell != null ? CreditsNeeded(caster.spell) : 1;
            if (caster.AvailableCredits < creditsNeeded) return $"credits {caster.AvailableCredits} < needed {creditsNeeded}";

            if (!caster.HasFreeSlot) return "no free spell slot left";
            if (caster.SlottedSpell != null && !caster.SlottedSpell.IsAvailable) return "SlottedSpell not available";

            foreach (var t in wanted) {
                if (!activePartyIds.Contains(t)) continue;
                if (caster.CanTarget(t)) return "ok";
            }
            if (wanted.Count == 0) return "no wanted targets set";
            return "no wanted target reachable (CanTarget=false for all)";
        }

        internal string FormatCaster(BuffProvider caster) {
            if (caster == null) return "<null>";
            string itemInfo = caster.SourceItem != null ? $"[{caster.SourceItem.Name}]" : "";
            return $"{caster.who?.CharacterName ?? "<null>"} {caster.SourceType}{itemInfo} credits={caster.AvailableCredits}";
        }

        public void ValidateActivatable() {
            ActualCastQueue = new List<(string, BuffProvider)>();
            AlreadyOnQueue = new List<BuffProvider>();
            if (CasterQueue.Count == 0) return;

            // Songs (Bardic / Azata Mythic Performance): one performer, mass effect on the party.
            // The wanted set represents listeners; only one caster activates and everyone benefits.
            //
            // When the same performance is available on several party members (shared CasterQueue),
            // pick the performer by scanning for the first ELIGIBLE caster instead of blindly taking
            // CasterQueue[0]. Eligible = not banned, in the active party, resource available. This is
            // how the player assigns a shared performance to a specific bard: ban the performers they
            // don't want on this song, and the remaining one is chosen.
            if (Category == Category.Song) {
                var activePartyIds = new HashSet<string>(Bubble.Group.Select(u => u.UniqueId));

                BuffProvider performer = null;
                foreach (var caster in CasterQueue) {
                    var src = caster.ActivatableSource;
                    if (src == null) continue;
                    if (caster.AvailableCredits <= 0) continue;                  // banned or no rounds left
                    if (!activePartyIds.Contains(caster.who.UniqueId)) continue; // reserve performer can't perform

                    // An eligible performer already singing it satisfies the song — don't add a second.
                    if (src.IsOn) {
                        foreach (var target in wanted) given.Add(target);
                        AlreadyOnQueue.Add(caster);
                        return;
                    }
                    if (performer == null && src.IsAvailable)
                        performer = caster;
                }

                if (performer == null) {
                    Main.Verbose($"Activatable {Name}: no eligible performer (banned / reserve / unavailable)");
                    return;
                }

                foreach (var target in wanted) given.Add(target);
                ActualCastQueue.Add((performer.who.UniqueId, performer));
                return;
            }

            // Class toggles, abilities, and equipment activatables are self-toggles. Each provider
            // operates on its own unit, so iterate per-caster and only act on wanted units.
            foreach (var caster in CasterQueue) {
                var src = caster.ActivatableSource;
                if (src == null) continue;
                if (!UnitWants(caster.who)) continue;
                // Effectively-on, not raw IsOn: a targeted toggle (Mount) wedged at
                // IsOn=true without a target must re-enter the queue so the executor's
                // mount branch can repair and complete it.
                if (BuffExecutor.IsEffectivelyOn(caster.who, src)) {
                    given.Add(caster.who.UniqueId);
                    // A banned provider's toggle was started by hand — keep the round limit off it.
                    if (!caster.Banned) AlreadyOnQueue.Add(caster);
                    continue;
                }
                // Banned provider: don't auto-activate (mirrors the Song branch above).
                // Already-on stays "given" — banning blocks activation, not the state.
                if (caster.Banned) continue;
                if (!src.IsAvailable) {
                    Main.Verbose($"Activatable {Name}: not available for {caster.who.CharacterName}");
                    continue;
                }
                given.Add(caster.who.UniqueId);
                ActualCastQueue.Add((caster.who.UniqueId, caster));
            }
        }

        internal void SetHidden(HideReason reason, bool set) {
            if (set)
                HiddenBecause |= reason;
            else
                HiddenBecause &= ~reason;
        }

        internal bool HideBecause(HideReason reason) {
            return (HiddenBecause & reason) != 0;
        }

        public static int[] GetSourceOrder(SourcePriority priority) {
            return priority switch {
                SourcePriority.SpellsScrollsPotions => new[] { 0, 1, 2, 3 },
                SourcePriority.SpellsPotionsScrolls => new[] { 0, 2, 1, 3 },
                SourcePriority.ScrollsSpellsPotions => new[] { 1, 0, 2, 3 },
                SourcePriority.ScrollsPotionsSpells => new[] { 2, 0, 1, 3 },
                SourcePriority.PotionsSpellsScrolls => new[] { 1, 2, 0, 3 },
                SourcePriority.PotionsScrollsSpells => new[] { 2, 1, 0, 3 },
                _ => new[] { 0, 1, 2, 3 }
            };
        }

        internal void SortProviders() {
            if (IsActivatable) return;
            var globalPriority = GlobalBubbleBuffer.Instance?.SpellbookController?.state?.SavedState?.GlobalSourcePriority
                ?? SourcePriority.SpellsScrollsPotions;
            var casterRanks = GlobalBubbleBuffer.Instance?.SpellbookController?.state?.SavedState?.CasterRanks;
            var effectivePriority = SourcePriorityOverride >= 0
                ? (SourcePriority)SourcePriorityOverride
                : globalPriority;
            var sourceOrder = GetSourceOrder(effectivePriority);

            var activeIds = new HashSet<string>(Bubble.Group.Select(u => u.UniqueId));
            CasterQueue.Sort((a, b) => {
                // Active party first, reserve last
                bool aActive = activeIds.Contains(a.who.UniqueId);
                bool bActive = activeIds.Contains(b.who.UniqueId);
                if (aActive != bActive) return aActive ? -1 : 1;

                // GetSourceOrder only covers Spell/Scroll/Potion/Equipment (indices 0-3).
                // Song/Activatable providers shouldn't reach a non-activatable buff's
                // queue, but an out-of-range SourceType must not crash the sort.
                int aType = (int)a.SourceType;
                int bType = (int)b.SourceType;
                int aSourceWeight = aType < sourceOrder.Length ? sourceOrder[aType] : sourceOrder.Length;
                int bSourceWeight = bType < sourceOrder.Length ? sourceOrder[bType] : sourceOrder.Length;
                if (aSourceWeight != bSourceWeight)
                    return aSourceWeight - bSourceWeight;

                // Manual caster rank — user override, higher casts earlier. Sits
                // below active/reserve and source type (a rank must not pull a
                // reserve companion or a scroll ahead), above the heuristic.
                int aRank = a.EffectiveRank(casterRanks);
                int bRank = b.EffectiveRank(casterRanks);
                if (aRank != bRank)
                    return bRank - aRank;

                if (a.HeuristicPriority == b.HeuristicPriority) {
                    int aScore = 0;
                    int bScore = 0;

                    if (!a.SelfCastOnly)
                        aScore += 10_000;
                    if (!b.SelfCastOnly)
                        bScore += 10_000;

                    if (aScore != bScore) return aScore - bScore;

                    // Same caster, same spell at several levels: lower slots first
                    if (a.CharacterIndex != b.CharacterIndex) return a.CharacterIndex - b.CharacterIndex;
                    return a.SlotLevel - b.SlotLevel;
                } else {
                    return a.HeuristicPriority - b.HeuristicPriority;
                }
            });
        }

        internal void ClearRemovals() {
            notWanted.Clear();
        }

        internal void ClearAllAssignments() {
            wanted.Clear();
            notWanted.Clear();
        }

        internal void AdjustCap(int casterIndex, int v) {
            var caster = CasterQueue[casterIndex];
            if (caster.CustomCap == -1) {
                if (v > 0)
                    Main.Error("Error: can't increase cap above max");
                caster.CustomCap = caster.MaxCap - 1;
            } else {
                caster.CustomCap += v;
                if (caster.CustomCap == caster.MaxCap)
                    caster.CustomCap = -1;
            }
        }
    }
    public class BuffProvider {
        public CasterKey Key => new() {
            Name = who.UniqueId,
            Spellbook = book?.Blueprint.AssetGuid.m_Guid ?? Guid.Empty,
            SourceType = SourceType,
            SlotLevel = SlotLevel
        };

        public bool ArchmageArmor = false;
        public bool ShareTransmutation;
        public bool PowerfulChange;
        public bool ReservoirCLBuff;
        public bool AzataZippyMagic;
        public UnitEntityData who;
        public AbilityData baseSpell;
        public Spellbook book;
        private IReactiveProperty<int> credits;
        public int spent;
        public int clamp;
        public int SlotsPerCast = 1;
        public AbilityData spell;
        public int CharacterIndex;
        public BuffSourceType SourceType = BuffSourceType.Spell;
        public Kingmaker.Items.ItemEntity SourceItem;
        // Per-caster ActivatableAbility fact instance. Set for activatable providers so the
        // executor can flip IsOn on the right unit's instance when the same blueprint is
        // shared across the party (e.g. Power Attack toggle on multiple characters).
        public Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbility ActivatableSource;

        public void InstallDebugListeners() {
            credits.Subscribe<int>(c => {
                Main.Verbose($"{spell.Name}/{who.CharacterName} => credits changed to: {c}");
            });
        }

        // clamp counts casts (1 = self-only: one cast per routine), credits count slots. A prepared
        // opposition-school spell costs 2 linked slots per cast, so the cap must scale with it —
        // otherwise a self-only opposition spell (Nenio's Mind Blank, Communal) never fits.
        private int ClampValue => ShareTransmutation || clamp == int.MaxValue ? int.MaxValue : clamp * SlotsPerCast;

        public int ClampCredits(int clamp, int value, int spent) {
            if (clamp < int.MaxValue)
                return clamp - spent;
            else
                return value;
        }

        public bool Banned = false;
        public int CustomCap = -1;
        // Manual caster rank override for this buff — null inherits the global
        // per-unit rank (SavedBufferState.CasterRanks). Higher rank casts earlier.
        public int? PriorityOverride;
        private int ClampForCap => CustomCap == -1 ? int.MaxValue : CustomCap;
        internal int MaxCap;

        public BuffProvider(IReactiveProperty<int> credits) {
            this.credits = credits;
        }

        // Set only on the additional provider of a spontaneous spell known at several levels:
        // the level of its slots. Part of the save key; 0 keeps the keys of older saves.
        public int SlotLevel;

        // Slots per day this provider's credits started from (spontaneous slots only, else -1).
        public int SlotsPerDay = -1;

        // Credits count the slots per day, planned casts already taken off. Slots spent since
        // the last rest are only known to the spellbook, so without this check a half-used
        // level gets all casts and the next level, scroll or caster never takes over.
        internal bool HasFreeSlot {
            get {
                if (SlotsPerDay < 0) return true;
                int spentToday = SlotsPerDay - book.GetSpontaneousSlots(book.GetSpellLevel(SlottedSpell));
                return credits.Value - spentToday > 0;
            }
        }

        public int AvailableCredits {
            get {
                if (Banned)
                    return 0;
                return ClampCredits(Math.Min(ClampValue, ClampForCap), credits.Value, spent);
            }
        }
        public int AvailableCreditsNoCap => Banned ? 0 : ClampCredits(ClampValue, credits.Value, spent);


        public AbilityData SlottedSpell => baseSpell ?? spell;

        public int HeuristicPriority {
            get {
                if (book == null)
                    return 0;

                if (book.Blueprint.Spontaneous) {
                    return 100 - book.CasterLevel;
                } else {
                    return 0 - book.CasterLevel;
                }
            }
        }

        // Effective manual rank: per-buff override wins, else the global
        // per-unit rank, else 0. Higher casts earlier (SortProviders).
        public int EffectiveRank(Dictionary<string, int> globalRanks) =>
            PriorityOverride ?? (globalRanks != null && globalRanks.TryGetValue(who.UniqueId, out var rank) ? rank : 0);

        public class ForceShareTransmutation : IDisposable {
            private BuffProvider unit;


            public ForceShareTransmutation(BuffProvider unit) {
                this.unit = unit;
                if (unit.ShareTransmutation)
                    unit.who.State.Features.ShareTransmutation.Retain();
            }

            public void Dispose() {
                if (unit.ShareTransmutation)
                    unit.who.State.Features.ShareTransmutation.Release();
            }
        }

        public bool SelfCastOnly =>
            SourceType == BuffSourceType.Song ||
            SourceType == BuffSourceType.Activatable ||
            SourceType == BuffSourceType.Potion ||
            spell == null ||
            spell.TargetAnchor == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityTargetAnchor.Owner;

        public bool CanTarget(string targetId) {
            if (spell == null)
                return targetId == who.UniqueId;

            if (SourceType == BuffSourceType.Song || SourceType == BuffSourceType.Activatable)
                return targetId == who.UniqueId; // Activatable abilities target the caster only

            if (ArchmageArmor)
                return targetId == who.UniqueId;

            // Reserve targets: skip game's spell.CanTarget (rejects out-of-scene units)
            // but still respect self-cast-only restrictions (relaxed when Share Transmutation is on)
            if (!Bubble.Group.Any(u => u.UniqueId == targetId)) {
                return !SelfCastOnly || ShareTransmutation || targetId == who.UniqueId;
            }

            using (new ForceShareTransmutation(this)) {
                if (!spell.CanTarget(new TargetWrapper(Bubble.GroupById[targetId])))
                    return false;

                if (SelfCastOnly && !ShareTransmutation)
                    return targetId == who.UniqueId;
                return true;
            }
        }

        internal void AddCredits(int v) {
            credits.Value += v;
        }

        internal void ChargeCredits(int v) {
            credits.Value -= v;
        }

        // Used by BufferState.RefreshItemStock to hard-reset credits to match actual inventory.
        internal void ResetCredits(int v) {
            credits.Value = v;
        }

        internal bool IsItemSource =>
            SourceType == BuffSourceType.Scroll
            || SourceType == BuffSourceType.Potion
            || SourceType == BuffSourceType.Equipment;

        public bool RequiresUmdCheck {
            get {
                if (SourceType != BuffSourceType.Scroll) return false;
                return !who.Spellbooks.Any(b =>
                    b.Blueprint.SpellList?.SpellsByLevel?.Any(level =>
                        level.Spells.Any(s => s == spell.Blueprint)) == true);
            }
        }

        public int ScrollDC {
            get {
                if (SourceItem?.Blueprint is Kingmaker.Blueprints.Items.Equipment.BlueprintItemEquipmentUsable usable)
                    return 20 + usable.CasterLevel;
                return 25;
            }
        }

        public bool TryUmdCheck() {
            if (!RequiresUmdCheck) return true;
            var umdBonus = who.Stats.SkillUseMagicDevice.ModifiedValue;
            var roll = UnityEngine.Random.Range(1, 21);
            var total = roll + umdBonus;
            Main.Verbose($"UMD Check: {who.CharacterName} rolled {roll} + {umdBonus} = {total} vs DC {ScrollDC}");
            return total >= ScrollDC;
        }
    }
}
