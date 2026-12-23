using HarmonyLib;
using Kingmaker;
using Kingmaker.Controllers;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.Utility;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace BuffIt2TheLimit.Handlers {

    // In the capital the companions stand hundreds of meters apart, so a mass buff would hit
    // only its caster and still cost the slot. For the mod's own casts every party member
    // counts as in range there, like for single-target buffs. The game's target rules still apply.
    // The mark sits on the cast itself: it is delivered after the cast routine may have ended
    // (the game does not tick casts while paused), and no other cast can be affected.
    internal static class CapitalMassBuff {
        private static readonly ConditionalWeakTable<AbilityExecutionContext, object> marked = new();
        private static bool selecting;

        internal static void Mark(AbilityExecutionContext context) {
            if (context != null && Game.Instance.Player.CapitalPartyMode)
                marked.GetValue(context, _ => new object());
        }

        internal static bool Applies(AbilityExecutionContext context) =>
            !selecting && context != null && marked.TryGetValue(context, out _);

        internal static List<TargetWrapper> AddParty(AbilityTargetsAround select, AbilityExecutionContext context, IEnumerable<TargetWrapper> inRange) {
            var targets = inRange.ToList();
            selecting = true;
            try {
                foreach (var unit in Bubble.Group) {
                    if (targets.Any(t => t.Unit == unit)) continue;
                    // Ask the game for the targets around this member and take only the member
                    var self = select.Select(context, new TargetWrapper(unit)).FirstOrDefault(t => t.Unit == unit);
                    if (self != null)
                        targets.Add(self);
                }
            } finally {
                selecting = false;
            }
            return targets;
        }
    }

    [HarmonyPatch(typeof(AbilityTargetsAround), nameof(AbilityTargetsAround.Select))]
    internal static class CapitalMassBuffSelectPatch {
        private static void Postfix(AbilityTargetsAround __instance, AbilityExecutionContext context, ref IEnumerable<TargetWrapper> __result) {
            if (CapitalMassBuff.Applies(context))
                __result = CapitalMassBuff.AddParty(__instance, context, __result);
        }
    }

    // The effect normally spreads outwards at a fixed speed; across the city it would arrive much later.
    [HarmonyPatch(typeof(AbilityExecutionProcess), "ApplyEffect", typeof(AbilityExecutionContext), typeof(TargetWrapper),
        typeof(AbilityApplyEffect), typeof(AbilitySelectTarget), typeof(bool))]
    internal static class CapitalMassBuffSpreadPatch {
        private static void Prefix(AbilityExecutionContext context, ref bool instant) {
            if (CapitalMassBuff.Applies(context))
                instant = true;
        }
    }
}
