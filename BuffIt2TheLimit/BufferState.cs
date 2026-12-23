using UnityEngine;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Items;
using Kingmaker.Blueprints.Items.Equipment;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.Utility;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UniRx;
using BuffIt2TheLimit.Extensions;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.Blueprints;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.Designers.Mechanics.Buffs;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics.Components;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic;
using Kingmaker.Blueprints.Classes;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.UnitLogic.ActivatableAbilities;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Craft;

namespace BuffIt2TheLimit {

    public class BufferState {
        private readonly Dictionary<BuffKey, BubbleBuff> BuffsByKey = new();
        private readonly HashSet<BlueprintFeature> Feats = new();
        //public List<Buff> buffList = new();
        public IEnumerable<BubbleBuff> BuffList;

        public bool Dirty = false;

        public Action OnRecalculated;

        // Shared credits per item blueprint for inventory-based items (scrolls/potions/wands from main inventory).
        // Used by RefreshItemStock() to re-sync credits.Value with real inventory counts on every Recalculate.
        private readonly Dictionary<BlueprintItemEquipmentUsable, ReactiveProperty<int>> _sharedItemCredits = new();

        public void RecalculateAvailableBuffs(List<UnitEntityData> Group) {
            Dirty = true;
            BuffsByKey.Clear();
            _sharedItemCredits.Clear();

            Main.Verbose("Recalculating full state");

            // One party member whose data throws (mod-added unit, stale fact from a removed
            // mod, ...) must not take the rest of the party down with it: every scan below
            // runs per unit inside this guard, so the failure stays local to that unit and
            // the Player.log names them (Nexus report: 7+ units, only the first few scanned).
            // A unit broken enough to throw in a scan may throw on CharacterName too — never
            // let the catch handler itself escape.
            var unitsWithStackTrace = new HashSet<int>();
            void ForEachDude(string what, Action<UnitEntityData, int> body) {
                for (int characterIndex = 0; characterIndex < Group.Count; characterIndex++) {
                    UnitEntityData dude = Group[characterIndex];
                    try {
                        body(dude, characterIndex);
                    } catch (Exception ex) {
                        var message = $"{what} for {SafeName(dude)} (party index {characterIndex})";
                        // Item scans visit the same unit once per item stack: full trace once per unit,
                        // one line afterwards, or Player.log drowns in repeats of the same failure.
                        if (unitsWithStackTrace.Add(characterIndex))
                            Main.Error(ex, message);
                        else
                            Main.Error($"{message}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            ForEachDude("scanning spellbooks", (dude, characterIndex) => {
                Main.Verbose($"Looking at dude: {dude.CharacterName}", "state");
                foreach (var book in dude.Spellbooks) {
                    try {
                        Main.Verbose($"  Looking at spellbook: {book.Blueprint.DisplayName}", "state");
                        foreach (var spell in book.GetCustomSpells(0)) {
                            ReactiveProperty<int> credits = new ReactiveProperty<int>(500);
                            Main.Verbose($"      Adding cantrip (completely normal): {spell.Name}", "state");
                            AddBuff(dude: dude,
                                    book: book,
                                    spell: spell,
                                    baseSpell: null,
                                    credits: credits,
                                    newCredit: false,
                                    creditClamp: int.MaxValue,
                                    charIndex: characterIndex);
                        }

                        foreach (var spell in book.GetKnownSpells(0)) {
                            ReactiveProperty<int> credits = new ReactiveProperty<int>(500);
                            Main.Verbose($"      Adding cantrip: {spell.Name}", "state");
                            AddBuff(dude: dude,
                                    book: book,
                                    spell: spell,
                                    baseSpell: null,
                                    credits: credits,
                                    newCredit: false,
                                    creditClamp: int.MaxValue,
                                    charIndex: characterIndex);
                        }

                        if (book.Blueprint.IsArcanist) {
                            for (int level = 1; level <= book.LastSpellbookLevel; level++) {
                                Main.Verbose($"    Looking at arcanist level {level}", "state");
                                ReactiveProperty<int> credits = new ReactiveProperty<int>(book.GetSpellsPerDay(level));
                                foreach (var slot in book.GetMemorizedSpells(level)) {
                                    Main.Verbose($"      Adding arcanist buff: {slot.Spell.Name}", "state");
                                    AddBuff(dude: dude,
                                            book: book,
                                            spell: slot.Spell,
                                            baseSpell: null,
                                            credits: credits,
                                            newCredit: false,
                                            creditClamp: int.MaxValue,
                                            charIndex: characterIndex);
                                }
                            }
                        } else if (book.Blueprint.Spontaneous) {
                            bool isMagicDeceiver = book.Blueprint.GetComponent<MagicHackSpellbookComponent>() != null;
                            for (int level = 1; level <= book.LastSpellbookLevel; level++) {
                                ReactiveProperty<int> credits = new ReactiveProperty<int>(book.GetSpellsPerDay(level));
                                foreach (var spell in book.GetKnownSpells(level)) {
                                    Main.Verbose($"      Adding spontaneous buff: {spell.Name}", "state");
                                    AddBuff(dude: dude,
                                            book: book,
                                            spell: spell,
                                            baseSpell: null,
                                            credits: credits,
                                            newCredit: false,
                                            creditClamp: int.MaxValue,
                                            charIndex: characterIndex);
                                }
                                foreach (var spell in book.GetCustomSpells(level)) {
                                    Main.Verbose($"      Adding spontaneous (customised) buff: {spell.Name}/{dude.CharacterName}", "state");
                                    AddBuff(dude: dude,
                                            book: book,
                                            spell: spell,
                                            baseSpell: null,
                                            credits: credits,
                                            newCredit: false,
                                            creditClamp: int.MaxValue,
                                            charIndex: characterIndex);
                                }
                            }
                            // Magic Deceiver fused spells live in m_CustomSpells indexed by
                            // MagicHackData.SpellLevel = max(component levels). The level can
                            // exceed LastSpellbookLevel (a 6th-tier fusion on a level-9 caster
                            // whose SpellsPerDay table caps lower) and the existing loop misses
                            // those slots. Re-walk the whole array; AddProvider deduplicates
                            // entries already discovered above.
                            if (isMagicDeceiver && book.m_CustomSpells != null) {
                                for (int level = 1; level < book.m_CustomSpells.Length; level++) {
                                    var bucket = book.m_CustomSpells[level];
                                    if (bucket == null || bucket.Count == 0) continue;
                                    ReactiveProperty<int> credits = new ReactiveProperty<int>(500);
                                    foreach (var spell in bucket) {
                                        Main.Verbose($"      Adding fused spell at level {level}: {spell.Name}/{dude.CharacterName}", "state");
                                        AddBuff(dude: dude,
                                                book: book,
                                                spell: spell,
                                                baseSpell: null,
                                                credits: credits,
                                                newCredit: false,
                                                creditClamp: int.MaxValue,
                                                charIndex: characterIndex);
                                    }
                                }
                            }
                        } else {
                            foreach (var slot in book.GetAllMemorizedSpells()) {
                                Main.Verbose($"      Adding prepared buff: {slot.Spell.Name}", "state");
                                AddBuff(dude: dude,
                                        book: book,
                                        spell: slot.Spell,
                                        baseSpell: null,
                                        credits: new ReactiveProperty<int>(1),
                                        newCredit: true,
                                        creditClamp: int.MaxValue,
                                        charIndex: characterIndex);
                            }
                        }
                    } catch (Exception ex) {
                        Main.Error(ex, $"scanning spellbook {SafeName(book)} for {SafeName(dude)}");
                    }
                }
            });

            ForEachDude("scanning abilities", (dude, characterIndex) => {
                foreach (Ability ability in dude.Abilities.RawFacts) {
                    ItemEntity sourceItem = ability.SourceItem;
                    if (sourceItem != null) {
                    }
                    if (sourceItem == null || !sourceItem.IsSpendCharges) {
                        var credits = new ReactiveProperty<int>(500);
                        if (ability.Data.Resource != null) {
                            // A fact can make the ability free: at will then, whatever the pool holds
                            var resourceLogic = ability.Data.Blueprint.GetComponent<AbilityResourceLogic>();
                            bool isFree = false;
                            try {
                                isFree = resourceLogic != null && resourceLogic.CalculateCost(ability.Data) <= 0;
                            } catch (Exception ex) {
                                // Must not take the unit's other abilities down with it
                                Main.Error(ex, $"ability cost of {ability.Blueprint?.name}");
                            }
                            if (!isFree)
                                credits.Value = ability.Data.Resource.GetMaxAmount(dude);
                        }
                        AddBuff(dude: dude,
                                book: null,
                                spell: ability.Data,
                                baseSpell: null,
                                credits: credits,
                                newCredit: true,
                                creditClamp: int.MaxValue,
                                charIndex: characterIndex,
                                archmageArmor: false,
                                category: Category.Ability,
                                sourceItem: sourceItem);
                    } else if (SavedState.EquipmentEnabled
                               && !(sourceItem.Blueprint is BlueprintItemEquipmentUsable)) {
                        // Equipped item abilities (staves, etc.) — not quickslot items
                        // which are handled by the equipment scan below
                        int charges = sourceItem.Charges;
                        if (charges <= 0) continue;
                        var credits = new ReactiveProperty<int>(charges);
                        Main.Verbose($"      Adding equipped item buff: {ability.Name} from {sourceItem.Name} for {dude.CharacterName}", "state");
                        AddBuff(dude: dude,
                                book: null,
                                spell: ability.Data,
                                baseSpell: null,
                                credits: credits,
                                newCredit: true,
                                creditClamp: int.MaxValue,
                                charIndex: characterIndex,
                                archmageArmor: false,
                                category: Category.Equipment,
                                sourceType: BuffSourceType.Equipment,
                                sourceItem: sourceItem);
                    }
                }
            });

            try {
                if (SavedState.ScrollsEnabled || SavedState.PotionsEnabled || SavedState.EquipmentEnabled) {
                    // Group usable items by blueprint to share credits across stacks
                    var usableItems = Game.Instance.Player.Inventory
                        .Where(item => item.Blueprint is BlueprintItemEquipmentUsable usable
                            && (usable.Type == UsableItemType.Scroll
                                || usable.Type == UsableItemType.Potion
                                || usable.Type == UsableItemType.Wand))
                        .GroupBy(item => item.Blueprint)
                        .ToList();

                    foreach (var itemGroup in usableItems) {
                        var blueprint = (BlueprintItemEquipmentUsable)itemGroup.Key;
                        var spellBlueprint = blueprint.Ability;
                        if (spellBlueprint == null) continue;

                        var isScroll = blueprint.Type == UsableItemType.Scroll;
                        var isPotion = blueprint.Type == UsableItemType.Potion;
                        var isWand = blueprint.Type == UsableItemType.Wand;

                        if (isScroll && !SavedState.ScrollsEnabled) continue;
                        if (isPotion && !SavedState.PotionsEnabled) continue;
                        if (isWand && !SavedState.EquipmentEnabled) continue;

                        var firstItem = itemGroup.First();
                        // Crafted items (CraftedItemPart) override blueprint SL/DC.
                        // Caster level is per-character (see GetItemCasterLevel).
                        var crafted = firstItem.Get<CraftedItemPart>();
                        int effectiveSL = crafted?.SpellLevel ?? blueprint.SpellLevel;
                        int effectiveDC = crafted?.AbilityDC ?? (20 + blueprint.CasterLevel);

                        if (isPotion) {
                            int totalCount = itemGroup.Sum(item => item.Count);
                            var sharedCredits = new ReactiveProperty<int>(totalCount);
                            _sharedItemCredits[blueprint] = sharedCredits;
                            ForEachDude($"scanning potion {blueprint.Name}", (dude, characterIndex) => {
                                var abilityData = new AbilityData(spellBlueprint, dude) {
                                    OverrideCasterLevel = GetItemCasterLevel(firstItem, dude),
                                    OverrideSpellLevel = effectiveSL,
                                };
                                Main.Verbose($"      Adding potion buff: {spellBlueprint.Name} for {dude.CharacterName}", "state");

                                AddBuff(dude: dude,
                                        book: null,
                                        spell: abilityData,
                                        baseSpell: null,
                                        credits: sharedCredits,
                                        newCredit: false,
                                        creditClamp: 1,
                                        charIndex: characterIndex,
                                        archmageArmor: false,
                                        category: Category.Buff,
                                        sourceType: BuffSourceType.Potion,
                                        sourceItem: firstItem);
                            });
                        } else if (isScroll) {
                            int totalCount = itemGroup.Sum(item => item.Count);
                            var sharedCredits = new ReactiveProperty<int>(totalCount);
                            _sharedItemCredits[blueprint] = sharedCredits;
                            int scrollDC = effectiveDC;

                            ForEachDude($"scanning scroll {blueprint.Name}", (dude, characterIndex) => {
                                if (!CanUseItemWithUmd(dude, spellBlueprint, scrollDC)) return;

                                var abilityData = new AbilityData(spellBlueprint, dude) {
                                    OverrideCasterLevel = GetItemCasterLevel(firstItem, dude),
                                    OverrideSpellLevel = effectiveSL,
                                };
                                Main.Verbose($"      Adding scroll buff: {spellBlueprint.Name} for {dude.CharacterName}", "state");

                                AddBuff(dude: dude,
                                        book: null,
                                        spell: abilityData,
                                        baseSpell: null,
                                        credits: sharedCredits,
                                        newCredit: false,
                                        creditClamp: int.MaxValue,
                                        charIndex: characterIndex,
                                        archmageArmor: false,
                                        category: Category.Buff,
                                        sourceType: BuffSourceType.Scroll,
                                        sourceItem: firstItem);
                            });
                        } else if (isWand) {
                            int totalCharges = itemGroup.Sum(item => item.Charges);
                            if (totalCharges <= 0) continue;
                            var wandCredits = new ReactiveProperty<int>(totalCharges);
                            _sharedItemCredits[blueprint] = wandCredits;
                            int wandDC = effectiveDC;

                            ForEachDude($"scanning wand {blueprint.Name}", (dude, characterIndex) => {
                                if (!CanUseItemWithUmd(dude, spellBlueprint, wandDC)) return;

                                var abilityData = new AbilityData(spellBlueprint, dude) {
                                    OverrideCasterLevel = GetItemCasterLevel(firstItem, dude),
                                    OverrideSpellLevel = effectiveSL,
                                };
                                Main.Verbose($"      Adding wand buff: {spellBlueprint.Name} from {blueprint.Name} for {dude.CharacterName}", "state");

                                AddBuff(dude: dude,
                                        book: null,
                                        spell: abilityData,
                                        baseSpell: null,
                                        credits: wandCredits,
                                        newCredit: false,
                                        creditClamp: int.MaxValue,
                                        charIndex: characterIndex,
                                        archmageArmor: false,
                                        category: Category.Equipment,
                                        sourceType: BuffSourceType.Equipment,
                                        sourceItem: firstItem);
                            });
                        }
                    }
                }
            } catch (Exception ex) {
                Main.Error(ex, "finding scrolls/potions");
            }

            try {
                if (SavedState.EquipmentEnabled) {
                    // Scan quickslot items for activatable equipment buffs (wands, rods, etc.)
                    ForEachDude("scanning quickslot equipment", (dude, characterIndex) => {
                        if (dude.Body.QuickSlots == null) return;
                        foreach (var slot in dude.Body.QuickSlots) {
                            if (!slot.HasItem) continue;

                            Main.Verbose($"      QuickSlot: {slot.Item.Name} (Blueprint: {slot.Item.Blueprint.GetType().Name})", "state");

                            if (!(slot.Item.Blueprint is BlueprintItemEquipmentUsable usableBp)) {
                                Main.Verbose($"        SKIP: not BlueprintItemEquipmentUsable", "state");
                                continue;
                            }

                            // Skip scrolls and potions - they're handled above
                            if (usableBp.Type == UsableItemType.Scroll || usableBp.Type == UsableItemType.Potion) continue;
                            if (usableBp.Type == UsableItemType.Wand) continue;

                            var spellBlueprint = usableBp.Ability;
                            if (spellBlueprint == null) {
                                // Items with null Ability are handled by the activatable scan (they grant ActivatableAbilities)
                                Main.Verbose($"        SKIP: Ability is null (Type: {usableBp.Type}) — handled by activatable scan", "state");
                                continue;
                            }

                            var itemEntity = slot.Item;
                            int charges = itemEntity.Charges;
                            if (charges <= 0) {
                                Main.Verbose($"        SKIP: charges={charges}", "state");
                                continue;
                            }

                            var credits = new ReactiveProperty<int>(charges);
                            var quickCrafted = itemEntity.Get<CraftedItemPart>();
                            var abilityData = new AbilityData(spellBlueprint, dude) {
                                OverrideCasterLevel = GetItemCasterLevel(itemEntity, dude),
                                OverrideSpellLevel = quickCrafted?.SpellLevel ?? usableBp.SpellLevel,
                            };

                            Main.Verbose($"      Adding equipment buff: {spellBlueprint.Name} from {usableBp.Name} for {dude.CharacterName}", "state");

                            AddBuff(dude: dude,
                                    book: null,
                                    spell: abilityData,
                                    baseSpell: null,
                                    credits: credits,
                                    newCredit: true,
                                    creditClamp: int.MaxValue,
                                    charIndex: characterIndex,
                                    archmageArmor: false,
                                    category: Category.Equipment,
                                    sourceType: BuffSourceType.Equipment,
                                    sourceItem: itemEntity);
                        }
                    });
                }
            } catch (Exception ex) {
                Main.Error(ex, "finding equipment buffs");
            }

            ForEachDude("scanning activatable abilities", (dude, characterIndex) => {
                // Two distinct uses of IActivatableAbilityConversionsProvider exist:
                //
                //   Pattern A — Menu stub (Shifter's Fury):
                //     parent has ActivationDisable → CanTurnOn()=false → IsOn=true is a no-op.
                //     Real effect lives on conversions (ShiftersFuryPart.AppliedFacts, weapon variants).
                //     Per-weapon conversion blueprints share the parent's DisplayName, so they must be
                //     deduplicated from the Toggle tab. Activation routes through ResolveActivationTarget.
                //
                //   Pattern B — Activatable with sub-selections (Chimeric / Greater / Final Aspect):
                //     parent is a real activatable (ResourceLogic, no ActivationDisable) that the player
                //     toggles on/off directly. Conversions are additional per-form toggles (Bear, Boar, …)
                //     with their own distinct DisplayNames — BOTH the parent and the children belong in
                //     the UI. Do NOT deduplicate these conversions.
                //
                // Distinguishing check: blueprint.GetComponent<ActivationDisable>() != null → Pattern A.
                var shifterFuryConversions = new HashSet<BlueprintGuid>();
                foreach (var candidate in dude.ActivatableAbilities.RawFacts) {
                    try {
                        if (candidate.ConversionsProvider is ShiftersFury) {
                            foreach (var conv in candidate.GetConversions()) {
                                if (conv?.Blueprint != null) shifterFuryConversions.Add(conv.Blueprint.AssetGuid);
                            }
                        }
                    } catch (Exception ex) {
                        // GetConversions() is only called here, so log it here — the dedup set
                        // stays incomplete for this unit (duplicate Shifter's Fury rows at worst).
                        Main.Error(ex, $"scanning Shifter's Fury conversions of {SafeName(candidate)} for {SafeName(dude)}");
                    }
                }

                foreach (var activatable in dude.ActivatableAbilities.RawFacts) {
                    // Per-fact guard: a single broken fact (null blueprint from a removed mod,
                    // throwing resource logic) must not hide the unit's remaining toggles.
                    try {
                        var blueprint = activatable.Blueprint;
                        var srcItem = activatable.SourceItem;

                        // Pattern A menu-stub parents: activation is a no-op because ActivationDisable
                        // pins CanTurnOn() to false. Shifter's Fury is the special case that stays
                        // scannable — BuffExecutor.ResolveActivationTarget dispatches it onto its
                        // per-weapon conversion at activation time.
                        if (blueprint.GetComponent<ActivationDisable>() != null
                            && !(activatable.ConversionsProvider is ShiftersFury)) {
                            Main.Verbose($"      SKIP activation-disabled parent: {blueprint.Name} for {dude.CharacterName}", "rejection");
                            continue;
                        }

                        // Deduplicate Shifter's Fury per-weapon conversions — they share the parent's name.
                        if (shifterFuryConversions.Contains(blueprint.AssetGuid)) {
                            Main.Verbose($"      SKIP Shifter's Fury conversion: {blueprint.Name} for {dude.CharacterName}", "rejection");
                            continue;
                        }

                        if (srcItem != null) {
                            if (!SavedState.EquipmentEnabled) continue;
                            // Only gate on charges for items that actually consume them. Permanent-toggle equipment
                            // like Crimson Banner has SpendCharges=false with a nominal Charges=1 that the engine
                            // may not initialise on the live ItemEntity — previously skipped as "charges<=0".
                            if (srcItem.Charges <= 0 && (srcItem.Blueprint as BlueprintItemEquipmentUsable)?.SpendCharges != false) continue;
                            if (blueprint.Buff == null) {
                                Main.Verbose($"        SKIP equipment activatable (no buff): {blueprint.Name} from {srcItem.Name}", "rejection");
                                continue;
                            }
                            Main.Verbose($"      Adding equipment activatable: {blueprint.Name} from {srcItem.Name} for {dude.CharacterName}", "state");
                            AddActivatable(dude, activatable, characterIndex, Category.Equipment, srcItem);
                            continue;
                        }

                        // Class activatables: skip ones without resource cost (Power Attack, Wings, etc.)
                        bool hasResourceLogic = blueprint.GetComponent<Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbilityResourceLogic>() != null;

                        if (PerformanceGroups.Contains(blueprint.Group)) {
                            if (!SavedState.SongsEnabled) continue;
                            Main.Verbose($"      Adding song: {blueprint.Name} for {dude.CharacterName}", "state");
                            AddActivatable(dude, activatable, characterIndex, Category.Song);
                        } else if (hasResourceLogic) {
                            if (!SavedState.ActivatablesEnabled) continue;
                            Main.Verbose($"      Adding activatable: {blueprint.Name} (group={blueprint.Group}) for {dude.CharacterName}", "state");
                            AddActivatable(dude, activatable, characterIndex, Category.Ability);
                        } else {
                            Main.Verbose($"      Adding toggle: {blueprint.Name} (group={blueprint.Group}) for {dude.CharacterName}", "state");
                            AddActivatable(dude, activatable, characterIndex, Category.Toggle);
                        }
                    } catch (Exception ex) {
                        Main.Error(ex, $"scanning activatable {SafeName(activatable)} for {SafeName(dude)}");
                    }
                }
            });

            //foreach (var rejectKey in SpellsWithBeneficialBuffs.Where(kv => kv.Value.EmptyIfNull().Empty()).Select(kv => kv.Key)) {
            //    var name = SpellNames[rejectKey];
            //    Main.Verbose($"Rejected spell: {name}", "spell-rejection");
            //}

            var list = new List<BubbleBuff>(BuffsByKey.Values);
            //list.Sort((a, b) => {
            //    return a.Name.CompareTo(b.Name);
            //});
            //Main.Log("Sorting buffs");
            BuffList = list;

            // Category summary — always logged to diagnose disappearing tabs
            int cBuff = 0, cAbility = 0, cEquip = 0, cSong = 0, cToggle = 0;
            foreach (var b in list) {
                switch (b.Category) {
                    case Category.Buff: cBuff++; break;
                    case Category.Ability: cAbility++; break;
                    case Category.Equipment: cEquip++; break;
                    case Category.Song: cSong++; break;
                    case Category.Toggle: cToggle++; break;
                }
            }
            Main.Log($"Scan complete: {list.Count} buffs (Buff={cBuff}, Ability={cAbility}, Equipment={cEquip}, Song={cSong}, Toggle={cToggle})");

            foreach (var buff in BuffList) {
                try {
                    if (SavedState.Buffs.TryGetValue(buff.Key, out var fromSave)) {
                        buff.InitialiseFromSave(fromSave);
                    } else if (buff.LegacyKey is BuffKey legacy && SavedState.Buffs.TryGetValue(legacy, out fromSave)) {
                        // Fused spell saved under its template-slot key (before 1.21.7): move it over.
                        SavedState.Buffs.Remove(legacy);
                        SavedState.Buffs[buff.Key] = fromSave;
                        buff.InitialiseFromSave(fromSave);
                    }
                } catch (Exception ex) {
                    Main.Error(ex, $"restoring saved config for {buff.Name}");
                }
                buff.SortProviders();
            }



            lastGroup.Clear();
            lastGroup.AddRange(Group.Select(x => x.UniqueId));
            InputDirty = false;


        }


        public SavedBufferState SavedState;

        // True while the save holds character tokens from an imported setup that still
        // wait for their character (SetupTransfer). Kept as a flag so the normal case,
        // no tokens, costs one check per Recalculate.
        internal bool HasPendingTokens;

        public BufferState(SavedBufferState save) {
            this.SavedState = save;
            HasPendingTokens = SetupTransfer.CollectTokens(save).Count > 0;
        }

        // Re-sync cached item credits with the real game inventory.
        // Runs every Recalculate because BubbleBuff.Invalidate() would otherwise refund credits
        // for items that were actually consumed by Inventory.Remove()/Charges-- in the previous
        // cast cycle, causing credits.Value to drift positive relative to real inventory over time.
        private void RefreshItemStock() {
            try {
                foreach (var kv in _sharedItemCredits) {
                    var bp = kv.Key;
                    var credits = kv.Value;
                    int total = 0;
                    foreach (var item in Game.Instance.Player.Inventory) {
                        if (item.Blueprint != bp) continue;
                        total += bp.Type == UsableItemType.Wand ? item.Charges : item.Count;
                    }
                    credits.Value = total;
                }
            } catch (Exception ex) {
                Main.Error(ex, "RefreshItemStock (shared inventory items)");
            }

            if (BuffList == null) return;

            try {
                foreach (var buff in BuffList) {
                    foreach (var caster in buff.CasterQueue) {
                        if (caster == null) continue;
                        if (caster.SourceType != BuffSourceType.Equipment) continue;
                        if (caster.SourceItem == null) continue;
                        // Skip shared-credits providers (inventory wands handled above).
                        if (caster.SourceItem.Blueprint is BlueprintItemEquipmentUsable ubp && _sharedItemCredits.ContainsKey(ubp)) continue;
                        if (!caster.SourceItem.IsSpendCharges) continue;
                        caster.ResetCredits(caster.SourceItem.Charges);
                    }
                }
            } catch (Exception ex) {
                Main.Error(ex, "RefreshItemStock (per-item quickslot equipment)");
            }
        }

        internal int ClearAllAssignments() {
            int cleared = 0;
            foreach (var buff in BuffsByKey.Values) {
                if (buff.Requested > 0) cleared++;
                buff.ClearAllAssignments();
            }
            // Mirror the clear into SavedState so a later RecalculateAvailableBuffs()
            // (triggered by group changes like the reserve toggle) doesn't rehydrate
            // the stale Wanted set via InitialiseFromSave.
            foreach (var saved in SavedState.Buffs.Values) {
                saved.Wanted?.Clear();
            }
            Save(true);
            Recalculate(true);
            return cleared;
        }

        internal void Recalculate(bool updateUi, BuffGroup? priorityGroup = null) {
            Bubble.RefreshGroup();
            // An imported setup is applied to a character once, when it is first in the
            // party. This has to happen before the buff list is built and before the
            // Save() below, so the buffs are rebuilt from the save right away.
            if (HasPendingTokens && SetupTransfer.ResolvePending(this) > 0)
                InputDirty = true;
            var group = Bubble.ConfigGroup;
            if (InputDirty || GroupIsDirty(group)) {
                AbilityCache.Revalidate();
                RecalculateAvailableBuffs(group);
            }

            RefreshItemStock();

            var ordered = priorityGroup.HasValue
                ? BuffList.OrderByDescending(b => b.InGroups.Contains(priorityGroup.Value))
                : BuffList;

            foreach (var gbuff in ordered)
                gbuff.Invalidate();
            // Per-buff guard: a throwing buff (typically another mod's patch on an engine getter)
            // must not abort validation of every buff after it and keep the buff window from opening.
            foreach (var gbuff in ordered) {
                try {
                    gbuff.Validate();
                } catch (Exception ex) {
                    Main.Error(ex, $"validating {gbuff.Name}");
                }
            }
            foreach (var gbuff in BuffList)
                gbuff.OnUpdate?.Invoke();

            if (updateUi) {
                OnRecalculated?.Invoke();
            }

            Save();
        }

        public bool GroupIsDirty(List<UnitEntityData> group) {
            if (lastGroup.Count != group.Count)
                return true;

            for (int i = 0; i < lastGroup.Count; i++) {
                if (lastGroup[i] != group[i].UniqueId)
                    return true;
            }

            return false;
        }

        public ShortcutBinding GetShortcut(BuffGroup group) =>
            SavedState.ShortcutKeys.TryGetValue(group, out var binding) ? binding : ShortcutBinding.None;

        public void SetShortcut(BuffGroup group, ShortcutBinding binding) {
            if (binding.IsNone)
                SavedState.ShortcutKeys.Remove(group);
            else
                SavedState.ShortcutKeys[group] = binding;
            Save(true);
        }

        public ShortcutBinding GetOpenBuffMenuShortcut() => SavedState.OpenBuffMenuKey;

        public void SetOpenBuffMenuShortcut(ShortcutBinding binding) {
            SavedState.OpenBuffMenuKey = binding;
            Save(true);
        }

        private static readonly HashSet<BuffGroup> DefaultGroups = new HashSet<BuffGroup> { BuffGroup.Long };

        public void Save(bool shallow = false) {
            static void updateSavedBuff(BubbleBuff buff, SavedBuffState save) {
                save.Wanted ??= new HashSet<string>();
                save.Blacklisted = buff.HideBecause(HideReason.Blacklisted);
                save.InGroups = new HashSet<BuffGroup>(buff.InGroups);
                save.InGroup = buff.InGroups.Count > 0 ? buff.InGroups.First() : BuffGroup.Long;

                if (buff.IgnoreForOverwriteCheck.Count > 0) {
                    save.IgnoreForOverwriteCheck = buff.IgnoreForOverwriteCheck.Select(g => g.ToString()).ToArray();
                } else {
                    save.IgnoreForOverwriteCheck = null;
                }

                foreach (var u in Bubble.ConfigGroup) {
                    if (buff.UnitWants(u)) {
                        save.Wanted.Add(u.UniqueId);
                    } else if (buff.UnitWantsRemoved(u)) {
                        save.Wanted.Remove(u.UniqueId);
                    }
                }
                foreach (var caster in buff.CasterQueue) {
                    if (!save.Casters.TryGetValue(caster.Key, out var state)) {
                        state = new SavedCasterState();
                        save.Casters[caster.Key] = state;
                    }
                    state.Banned = caster.Banned;
                    state.Cap = caster.CustomCap;
                    state.PriorityOverride = caster.PriorityOverride;
                    state.ShareTransmutation = caster.ShareTransmutation;
                    state.PowerfulChange = caster.PowerfulChange;
                    state.ReservoirCLBuff = caster.ReservoirCLBuff;
                    state.UseAzataZippyMagic = caster.AzataZippyMagic;
                }
                save.SourcePriorityOverride = buff.SourcePriorityOverride;
                save.UseSpells = buff.UseSpells;
                save.UseScrolls = buff.UseScrolls;
                save.UsePotions = buff.UsePotions;
                save.UseEquipment = buff.UseEquipment;
                save.UseExtendRod = buff.UseExtendRod;
                save.CastOnCombatStart = buff.CastOnCombatStart;
                save.DeactivateAfterRounds = buff.DeactivateAfterRounds;
                save.DeactivateAfterCombat = buff.DeactivateAfterCombat;
            }


            // Per-caster config (ban, cap, arcanist flags) lives only in save.Casters —
            // it must create AND retain a SavedBuffState even when no target wants the
            // buff yet, otherwise bans evaporate on the next provider rebuild.
            bool hasCasterConfig(BubbleBuff buff) => buff.CasterQueue.Any(c =>
                c.Banned || c.CustomCap != -1 || c.PriorityOverride != null
                || c.ShareTransmutation || c.PowerfulChange
                || c.ReservoirCLBuff || c.AzataZippyMagic);
            // For retention, check the SAVED dict, not the current queue: it also holds
            // config for providers temporarily absent (scrolls depleted, caster benched).
            bool hasSavedCasterConfig(SavedBuffState save) => save.Casters.Values.Any(c =>
                c.Banned || c.Cap != -1 || c.PriorityOverride != null
                || c.ShareTransmutation || c.PowerfulChange
                || c.ReservoirCLBuff || c.UseAzataZippyMagic);

            if (!shallow) {
                foreach (var buff in BuffList) {
                    var key = buff.Key;
                    if (SavedState.Buffs.TryGetValue(key, out var save)) {
                        updateSavedBuff(buff, save);
                        if (save.Wanted.Empty() && save.IgnoreForOverwriteCheck.Empty()
                            && !buff.HideBecause(HideReason.Blacklisted)
                            && buff.InGroups.SetEquals(DefaultGroups)
                            && !hasSavedCasterConfig(save)) {
                            SavedState.Buffs.Remove(key);
                        }
                    } else if (buff.Requested > 0 || buff.IgnoreForOverwriteCheck.Count > 0
                               || buff.HideBecause(HideReason.Blacklisted)
                               || !buff.InGroups.SetEquals(DefaultGroups)
                               || hasCasterConfig(buff)) {
                        save = new();
                        save.Wanted = new HashSet<string>();
                        updateSavedBuff(buff, save);
                        SavedState.Buffs[key] = save;
                    }
                }
            }

            SavedState.Version = 1;
            using var settingsWriter = File.CreateText(BubbleBuffSpellbookController.SettingsPath);
            JsonSerializer.CreateDefault().Serialize(settingsWriter, SavedState);
        }

        // Extend Rod blueprint GUIDs (Lesser → Normal → Greater, sorted by MaxSpellLevel)
        private static readonly (string guid, int maxSpellLevel)[] ExtendRodBlueprints = {
            ("1cf04842d5dbd0f49946b1af1022cd1a", 3),  // Lesser Extend Rod
            ("1b2a09528da9e9948aa9026037bada90", 6),  // Normal Extend Rod
            ("9bab0e37c72be78418516e57a5e78a99", 9),   // Greater Extend Rod
        };

        /// <summary>
        /// Find the weakest Extend Rod in party inventory that can affect a spell of the given level.
        /// Uses remainingCharges to track charges within a single Execute() pass.
        /// Returns the item, or null if no suitable rod is available.
        /// </summary>
        public static Kingmaker.Items.ItemEntity FindBestExtendRod(int spellLevel, Dictionary<Kingmaker.Items.ItemEntity, int> remainingCharges) {
            foreach (var (guid, maxSpellLevel) in ExtendRodBlueprints) {
                if (spellLevel > maxSpellLevel) continue;

                foreach (var item in Game.Instance.Player.Inventory) {
                    if (item.Blueprint.AssetGuidThreadSafe != guid) continue;

                    int charges;
                    if (remainingCharges.TryGetValue(item, out charges)) {
                        if (charges <= 0) continue;
                    } else {
                        charges = item.Charges;
                        if (charges <= 0) continue;
                        remainingCharges[item] = charges;
                    }

                    return item;
                }
            }
            return null;
        }

        private static Dictionary<Guid, AbilityCombinedEffects> SpellsWithBeneficialBuffs = new();
        private static Dictionary<Guid, string> SpellNames = new();
        private static Guid MageArmorGuid = Guid.Parse("9e1ad5d6f87d19e4d8883d63a6e35568");
        private static BlueprintFeature ArchmageArmorFeature => Resources.GetBlueprint<BlueprintFeature>("c3ef5076c0feb3c4f90c229714e62cd0");

        public bool AllowInCombat {
            get => SavedState.AllowInCombat;
            set {
                SavedState.AllowInCombat = value;
                Save(true);
            }
        }

        public bool BypassArcaneSpellFailure {
            get => SavedState.BypassArcaneSpellFailure;
            set {
                SavedState.BypassArcaneSpellFailure = value;
                Save(true);
            }
        }

        public bool OverwriteBuff {
            get => SavedState.OverwriteBuff;
            set {
                SavedState.OverwriteBuff = value;
                Save(true);
            }
        }
        public bool VerboseCasting {
            get => SavedState.VerboseCasting;
            set {
                SavedState.VerboseCasting = value;
                Save(true);
            }
        }
        public bool SkipAnimationsOnCombatStart {
            get => SavedState.SkipAnimationsOnCombatStart;
            set {
                SavedState.SkipAnimationsOnCombatStart = value;
                Save(true);
            }
        }
        public bool CastAllOnCombatStart {
            get => SavedState.CastAllOnCombatStart;
            set {
                SavedState.CastAllOnCombatStart = value;
                Save(true);
            }
        }

        //private static Dictionary<Guid, List<ContextActionApplyBuff>> CachedBuffEffects;

        public void AddBuff(UnitEntityData dude, Kingmaker.UnitLogic.Spellbook book, AbilityData spell, AbilityData baseSpell, IReactiveProperty<int> credits, bool newCredit, int creditClamp, int charIndex, bool archmageArmor = false, Category category = Category.Buff, BuffSourceType sourceType = BuffSourceType.Spell, ItemEntity sourceItem = null) {
            //if (spell.TargetAnchor == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityTargetAnchor.Point)
            //    Main.Log($"Rejecting {spell.Name} due to being cast-at-point");

            //bool anyTargets = Bubble.Group.Any(t => spell.CanTarget(new TargetWrapper(t)));
            //if (!anyTargets) {
            //    return;
            //} 

            if (spell.Blueprint.AssetGuid.m_Guid == MageArmorGuid && !archmageArmor && dude.HasFact(ArchmageArmorFeature)) {
                Main.Verbose($"        Adding archmage armor", "state");
                AddBuff(dude, book, spell, null, credits, false, creditClamp, charIndex, true, category, BuffSourceType.Spell, null);
            }


            if (spell.Blueprint.HasVariants) {
                var variantsComponent = spell.Blueprint.AbilityVariants;
                Main.Verbose($"        Adding variants...", "state");

                //Only credit the first variant each time (they act like spontaneous and should share the same credit)
                bool addCredit = true;

                foreach (var variant in variantsComponent.Variants) {
                    AbilityData data= new AbilityData(spell, variant);
                    Main.Verbose($"          Variant: {variant.Name}", "state");

                    AddBuff(dude: dude,
                            book: book,
                            spell: data,
                            baseSpell: spell,
                            credits: credits,
                            newCredit: addCredit,
                            creditClamp: creditClamp,
                            charIndex: charIndex,
                            archmageArmor: archmageArmor,
                            category: category,
                            sourceType: sourceType,
                            sourceItem: sourceItem);

                    addCredit = false;
                }
                return;
            }

            int clamp = int.MaxValue;
            if (archmageArmor || spell.TargetAnchor == AbilityTargetAnchor.Owner) {
                clamp = 1;
            }

            var key = new BuffKey(spell, archmageArmor);
            if (BuffsByKey.TryGetValue(key, out var buff)) {
                buff.AddProvider(dude, book, spell, baseSpell, credits, newCredit, clamp, charIndex, sourceType, sourceItem);
            } else {
                bool isAbilityCategory = category == Category.Ability;
                bool isClassAbility = isAbilityCategory && sourceItem == null;

                // key.Guid, not the blueprint guid: fused spells share template blueprints
                if (!SpellsWithBeneficialBuffs.TryGetValue(key.Guid, out var abilityEffect)) {
                    if (spell.MagicHackData != null) {
                        // Fused spells (Magic Deceiver): template blueprint has empty actions.
                        // Check component spells instead.
                        var components = new List<AbilityCombinedEffects>();
                        var allEffects = new List<IBeneficialEffect>();
                        var absenceChecked = new HashSet<Guid>();
                        foreach (var component in new[] { spell.MagicHackData.Spell1, spell.MagicHackData.Spell2 }) {
                            if (component == null) continue;
                            var effects = component.GetBeneficialBuffs(skipDamageFilter: isAbilityCategory).ToList();
                            var componentAbsence = component.GetAbsenceCheckedFacts();
                            components.Add(new AbilityCombinedEffects(effects, componentAbsence));
                            allEffects.AddRange(effects);
                            absenceChecked.UnionWith(componentAbsence);
                        }
                        abilityEffect = new AbilityCombinedEffects(allEffects, absenceChecked);
                        abilityEffect.SetFusionComponents(components);
                        Main.Verbose($"        Fused spell {spell.Name}: checking components {spell.MagicHackData.Spell1?.Name} + {spell.MagicHackData.Spell2?.Name}", "state");
                    } else {
                        abilityEffect = new AbilityCombinedEffects(
                            spell.Blueprint.GetBeneficialBuffs(skipDamageFilter: isAbilityCategory),
                            spell.Blueprint.GetAbsenceCheckedFacts());
                    }
                    SpellsWithBeneficialBuffs[key.Guid] = abilityEffect;
                    SpellNames[key.Guid] = spell.Name;
                }

                if (abilityEffect.Empty) {
                    // Fallback for self-target class abilities (e.g. Dimension Strike) that have no detectable buff effects
                    if (isClassAbility && spell.TargetAnchor == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityTargetAnchor.Owner) {
                        Main.Verbose($"Allowing self-target ability {spell.Name} despite no detected effects", "state");
                    } else {
                        Main.Verbose($"Rejecting {spell.Name} because it has no applied effects", "rejection");
                        return;
                    }
                }


                buff = new BubbleBuff(spell, archmageArmor) {
                    BuffsApplied = abilityEffect
                };

                buff.IsMass = spell.Blueprint.IsMass();

                buff.Category = category;

                buff.SetHidden(HideReason.Short, !abilityEffect.IsLong);

                if (dude != null) {
                    buff.AddProvider(dude, book, spell, baseSpell, credits, newCredit, clamp, charIndex, sourceType, sourceItem);
                }

                BuffsByKey[key] = buff;
            }
        }


        private static readonly HashSet<ActivatableAbilityGroup> PerformanceGroups = new() {
            ActivatableAbilityGroup.BardicPerformance,
            ActivatableAbilityGroup.AzataMythicPerformance
        };

        // ResourceCount can throw when another mod patches it or strips the resource
        // (e.g. a "Limitless Performance" feat: NRE in ActivatableAbilityResourceLogic.IsFreeBecauseOfFact).
        // Treat that as unlimited-but-castable instead of dropping the activatable.
        private static int SafeResourceCount(ActivatableAbility activatable) {
            try {
                return activatable.ResourceCount ?? 1;
            } catch (Exception ex) {
                Main.Verbose($"ResourceCount threw for {activatable.Blueprint?.Name} ({ex.GetType().Name}), assuming 1", "state");
                return 1;
            }
        }

        public void AddActivatable(UnitEntityData dude, ActivatableAbility activatable, int charIndex, Category category, ItemEntity sourceItem = null) {
            var blueprint = activatable.Blueprint;
            var key = new BuffKey(blueprint.AssetGuid);

            // Another mod's patch on the resource logic (e.g. a "Limitless Performance" feat) can make
            // IsAvailable throw on every call. Such a toggle can't be validated or activated — drop it here.
            try {
                _ = activatable.IsAvailable;
            } catch (Exception ex) {
                Main.Log($"Skipping activatable {blueprint.Name} for {dude.CharacterName}: IsAvailable throws ({ex.GetType().Name}), likely another mod's patch");
                return;
            }

            BuffSourceType sourceType;
            if (category == Category.Song) sourceType = BuffSourceType.Song;
            else if (sourceItem != null) sourceType = BuffSourceType.Equipment;
            else sourceType = BuffSourceType.Activatable;

            BubbleBuff buff;
            if (BuffsByKey.TryGetValue(key, out var existing)) {
                // Same activatable already registered by another party member. Don't drop the new
                // dude — append a per-character provider so the UI exposes them as a self-toggle
                // target and the executor can flip IsOn on the right per-unit fact instance.
                if (existing.CasterQueue.Any(p => p.who == dude && p.SourceType == sourceType)) {
                    return;
                }
                buff = existing;
            } else {
                buff = new BubbleBuff(activatable);
                buff.Category = category;
                BuffsByKey[key] = buff;
            }

            // Item-backed activatables use the item's charges; class activatables use ResourceCount
            int initialCredits = sourceItem != null ? sourceItem.Charges : SafeResourceCount(activatable);

            var credits = new ReactiveProperty<int>(initialCredits);
            var provider = new BuffProvider(credits) {
                who = dude,
                spent = 0,
                clamp = 1,
                book = null,
                spell = null,
                baseSpell = null,
                CharacterIndex = charIndex,
                SourceType = sourceType,
                SourceItem = sourceItem,
                ActivatableSource = activatable
            };
            buff.CasterQueue.Add(provider);
        }

        private bool CanUseItemWithUmd(UnitEntityData dude, BlueprintAbility spell, int dc) {
            bool onClassList = dude.Spellbooks.Any(book =>
                book.Blueprint.SpellList?.SpellsByLevel?.Any(level =>
                    level.Spells.Any(s => s == spell)) == true);
            if (onClassList) return true;

            if (SavedState.UmdMode == UmdMode.SafeOnly) return false;

            var umdBonus = dude.Stats.SkillUseMagicDevice.ModifiedValue;
            if (SavedState.UmdMode == UmdMode.AlwaysTry) return umdBonus > 0;
            return (umdBonus + 20) >= dc;
        }

        /// <summary>
        /// Caster level of an item cast, mirroring AbilityData.GetParamsFromItem.
        /// Our synthetic AbilityData has no SourceItem (it isn't backed by an item-granted
        /// Ability fact), so CalculateParams takes the generic RuleCalculateAbilityParams
        /// path and only ever sees OverrideCasterLevel — every caster-dependent bonus the
        /// engine would apply for an item cast has to be reproduced here:
        ///   ItemStatHelper.GetCasterLevel — crafted CL, Scroll Savant, potion enhancement
        ///   + mythic rank when the caster has Trickster's "Infuse Magic Device"
        ///   + UnitPartItemCasterLevelBonus (per usable type).
        /// Because of that this is per-character, not per-item.
        /// </summary>
        private static int GetItemCasterLevel(ItemEntity item, UnitEntityData dude) {
            int casterLevel = ItemStatHelper.GetCasterLevel(item, dude);

            if (dude.Descriptor.State.Features.TricksterUseMagicDeviceCasterLevelBoost)
                casterLevel += dude.Descriptor.Progression.MythicLevel;

            var bonusPart = dude.Descriptor.Get<UnitPartItemCasterLevelBonus>();
            if (bonusPart != null)
                casterLevel += bonusPart.GetBonus((item.Blueprint as BlueprintItemEquipmentUsable)?.Type);

            return casterLevel;
        }

        // Names for log lines about units/facts that may be broken: a stale unit or a fact
        // whose blueprint no longer resolves can throw on CharacterName/Blueprint — fall back
        // to the id rather than letting a catch handler throw.
        private static string SafeName(UnitEntityData unit) {
            if (unit == null) return "<null unit>";
            try { return unit.CharacterName; } catch { return unit.UniqueId ?? "<unit>"; }
        }

        private static string SafeName(Kingmaker.EntitySystem.EntityFact fact) {
            if (fact == null) return "<null fact>";
            try { return fact.Blueprint?.name ?? "<null blueprint>"; } catch { return "<unreadable blueprint>"; }
        }

        private static string SafeName(Kingmaker.UnitLogic.Spellbook book) {
            if (book == null) return "<null spellbook>";
            try { return book.Blueprint?.name ?? "<null blueprint>"; } catch { return "<unreadable spellbook>"; }
        }

        private List<string> lastGroup = new();
        internal bool InputDirty = true;

    }

}
