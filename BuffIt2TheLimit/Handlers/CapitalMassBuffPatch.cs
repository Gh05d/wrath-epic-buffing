using HarmonyLib;
using Kingmaker;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.Utility;
using System.Collections.Generic;
using System.Linq;

namespace BuffIt2TheLimit.Handlers {

    // In the capital the companions stand hundreds of meters apart, so a mass buff would hit
    // only its caster and still cost the slot. While the mod casts there, every party member
    // counts as in range, like for single-target buffs. The game's own target rules still apply.
    internal static class CapitalMassBuff {
        // > 0 while the mod's own cast routine runs in the capital
        internal static int Active;
        private static bool selecting;

        internal static bool Applies => Active > 0 && !selecting && Game.Instance.Player.CapitalPartyMode;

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
            if (!CapitalMassBuff.Applies || context?.MaybeCaster == null || !Bubble.Group.Contains(context.MaybeCaster)) return;
            __result = CapitalMassBuff.AddParty(__instance, context, __result);
        }
    }

    // The effect spreads outwards at this speed; across the city it would arrive much later.
    [HarmonyPatch(typeof(AbilityTargetsAround), nameof(AbilityTargetsAround.GetSpreadSpeed))]
    internal static class CapitalMassBuffSpreadPatch {
        private static void Postfix(ref Feet __result) {
            if (CapitalMassBuff.Applies)
                __result = 0.Feet();
        }
    }
}
