using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace RiMCP.Read
{
    // Three small facts every pawn row carries when they apply: the developmental stage of a
    // humanlike, the quest a lodger stays for, and the pawn's inspiration. All come from the game's
    // own state; the pure parts take plain values so they can be checked without a map.
    internal static class PawnRowFacts
    {
        public const int TicksPerDay = 60000;

        // The game's own name for the stage (Newborn, Baby, Child, Adult). The game defaults a pawn
        // without life stage data to Adult; a stage that is not exactly one of the four has no name.
        public static string StageName(DevelopmentalStage stage)
        {
            switch (stage)
            {
                case DevelopmentalStage.Newborn:
                case DevelopmentalStage.Baby:
                case DevelopmentalStage.Child:
                case DevelopmentalStage.Adult:
                    return stage.ToString();
                default:
                    return null;
            }
        }

        // Null for a non-humanlike, so the row leaves the field out.
        public static string DevelopmentalStageOf(Pawn pawn)
        {
            if (pawn == null || pawn.RaceProps == null || !pawn.RaceProps.Humanlike)
            {
                return null;
            }
            return StageName(pawn.DevelopmentalStage);
        }

        // Ticks an inspiration has left, as the game's own InspectLine computes them. The game ends
        // the inspiration when AgeDays reaches baseDurationDays, so the value never goes below 0.
        public static int InspirationTicksLeft(float baseDurationDays, int ageTicks)
        {
            return Math.Max(0, (int)((baseDurationDays - (float)ageTicks / TicksPerDay) * TicksPerDay));
        }

        // Null unless the pawn is inspired.
        public static object InspirationOf(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || pawn.mindState == null || pawn.mindState.inspirationHandler == null)
            {
                return null;
            }
            Inspiration state = pawn.mindState.inspirationHandler.CurState;
            if (state == null || state.def == null)
            {
                return null;
            }
            return Dto.Obj(
                Dto.Field("defName", state.def.defName),
                Dto.Field("label", ReadUtil.DefLabel(state.def)),
                Dto.Field("ticksLeft", InspirationTicksLeft(state.def.baseDurationDays, state.Age)));
        }

        // Smallest positive time left, null when there is none. A delay that is not running reports
        // 0 or less and says nothing about when the lodger leaves.
        public static int? SoonestTicks(IEnumerable<int> ticksLeft)
        {
            int? best = null;
            foreach (int ticks in ticksLeft)
            {
                if (ticks > 0 && (best == null || ticks < best.Value))
                {
                    best = ticks;
                }
            }
            return best;
        }

        // The game's own rule for which quests give a pawn an extra faction
        // (QuestUtility.GetExtraFactionsFromQuestParts): the quest is Ongoing, or it is a
        // Hospitality_Refugee quest and the pawn is not a colonist (the refugee exception).
        public static bool QuestCounts(bool ongoing, bool refugeeRoot, bool pawnIsColonist)
        {
            return ongoing || refugeeRoot && !pawnIsColonist;
        }

        // The Leave part a delay signals: the delay's completion signals include the signal the
        // part waits on (Quest.Delay runs its inner nodes with that signal as their inSignal).
        public static bool DelaySignals(IList<string> outSignalsCompleted, string leaveInSignal)
        {
            return !string.IsNullOrEmpty(leaveInSignal) && outSignalsCompleted != null && outSignalsCompleted.Contains(leaveInSignal);
        }

        // Ticks left on a ShipJob_WaitTime: the wait ends at startTick + duration, and a wait that has
        // not started (startTick below 0) has no end yet.
        public static int? WaitTicksLeft(int startTick, int duration, int now)
        {
            return startTick < 0 ? (int?)null : startTick + duration - now;
        }

        // Present only for a quest lodger (QuestUtility.IsQuestLodger: the pawn has an extra home or
        // mini faction from a quest). The quest is the one whose QuestPart_ExtraFaction lists the pawn,
        // chosen by the game's own rule (QuestCounts); an Ongoing quest wins over the refugee exception.
        public static object LodgerOf(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || Find.QuestManager == null || !pawn.IsQuestLodger())
            {
                return null;
            }
            Quest quest = null;
            bool questOngoing = false;
            List<QuestPart_ExtraFaction> parts = Find.QuestManager.ExtraFactionQuestParts;
            for (int i = 0; i < parts.Count; i++)
            {
                QuestPart_ExtraFaction part = parts[i];
                if (part.quest == null || part.extraFaction == null || part.extraFaction.faction == null || part.affectedPawns == null || !part.affectedPawns.Contains(pawn) ||
                    part.extraFaction.factionType != ExtraFactionType.HomeFaction && part.extraFaction.factionType != ExtraFactionType.MiniFaction)
                {
                    continue;
                }
                bool ongoing = part.quest.State == QuestState.Ongoing;
                if (!QuestCounts(ongoing, part.quest.root == QuestScriptDefOf.Hospitality_Refugee, pawn.IsColonist))
                {
                    continue;
                }
                if (quest == null || ongoing && !questOngoing)
                {
                    quest = part.quest;
                    questOngoing = ongoing;
                }
            }
            if (quest == null)
            {
                return null;
            }
            return Dto.Obj(
                Dto.Field("quest", quest.name),
                Dto.Field("questId", quest.id),
                Dto.Field("leavesInTicks", LeavesInTicks(quest, pawn)));
        }

        // Timers the game itself runs for a lodger, soonest first:
        // - A QuestPart_Delay (refugees: "GuestsDepartsIn" in the Quests tab; helpers have a delay
        //   of their own) that is Enabled and whose completion signal is the inSignal of a
        //   QuestPart_Leave naming the pawn.
        // - A running QuestPart_ShuttleDelay naming the pawn in lodgers is the shuttle's ARRIVAL; the
        //   pickup then waits (QuestPart_AddShipJob_WaitTime.duration, for the ship whose shuttle
        //   requires the pawn) unless sent early, so the wait is added: the latest they leave.
        //   Without that wait part only the arrival is known and is reported.
        // - After the shuttle lands, the ShipJob_WaitTime of the transport ship whose shuttle requires
        //   the pawn (Util_TransportShip_Pickup): startTick + duration minus now.
        // Null when none is found: "no known timer", not "no deadline".
        public static int? LeavesInTicks(Quest quest, Pawn pawn)
        {
            if (quest == null || pawn == null)
            {
                return null;
            }
            List<int> candidates = new List<int>();
            if (quest.State == QuestState.Ongoing)
            {
                List<QuestPart> parts = quest.PartsListForReading;
                for (int i = 0; i < parts.Count; i++)
                {
                    QuestPart_ShuttleDelay arrival = parts[i] as QuestPart_ShuttleDelay;
                    if (arrival != null && arrival.State == QuestPartState.Enabled && arrival.lodgers != null && arrival.lodgers.Contains(pawn))
                    {
                        candidates.Add(arrival.TicksLeft + PickupWaitDuration(parts, pawn));
                        continue;
                    }
                    QuestPart_Delay delay = parts[i] as QuestPart_Delay;
                    if (delay == null || delay.State != QuestPartState.Enabled || delay.outSignalsCompleted == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < parts.Count; j++)
                    {
                        QuestPart_Leave leave = parts[j] as QuestPart_Leave;
                        if (leave != null && leave.pawns != null && leave.pawns.Contains(pawn) && DelaySignals(delay.outSignalsCompleted, leave.inSignal))
                        {
                            candidates.Add(delay.TicksLeft);
                            break;
                        }
                    }
                }
            }
            int? pickup = PickupWaitTicksLeft(pawn);
            if (pickup.HasValue)
            {
                candidates.Add(pickup.Value);
            }
            return SoonestTicks(candidates);
        }

        // The duration of the pickup wait the quest will give the ship that comes for the pawn, 0 when
        // the quest has no such part (QuestPart_AddShipJob_WaitTime on a ship whose shuttle requires
        // the pawn), so the arrival alone is reported.
        private static int PickupWaitDuration(List<QuestPart> parts, Pawn pawn)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                RimWorld.QuestGen.QuestPart_AddShipJob_WaitTime wait = parts[i] as RimWorld.QuestGen.QuestPart_AddShipJob_WaitTime;
                if (wait == null || wait.transportShip == null)
                {
                    continue;
                }
                CompShuttle shuttle = wait.transportShip.ShuttleComp;
                if (shuttle != null && shuttle.requiredPawns != null && shuttle.requiredPawns.Contains(pawn))
                {
                    return Math.Max(0, wait.duration);
                }
            }
            return 0;
        }

        private static System.Reflection.FieldInfo waitStartTick;
        private static bool waitStartTickLooked;

        // The pickup shuttle's wait for a pawn, read from the ship's current job. startTick is
        // private in the game, so it is read by reflection and any failure reads as unknown.
        private static int? PickupWaitTicksLeft(Pawn pawn)
        {
            try
            {
                if (Current.Game == null || Find.TransportShipManager == null || Find.TickManager == null)
                {
                    return null;
                }
                List<TransportShip> ships = Find.TransportShipManager.AllTransportShips;
                for (int i = 0; i < ships.Count; i++)
                {
                    ShipJob_WaitTime wait = ships[i].curJob as ShipJob_WaitTime;
                    CompShuttle shuttle = wait == null ? null : ships[i].ShuttleComp;
                    if (wait == null || shuttle == null || shuttle.requiredPawns == null || !shuttle.requiredPawns.Contains(pawn))
                    {
                        continue;
                    }
                    if (!waitStartTickLooked)
                    {
                        waitStartTickLooked = true;
                        System.Reflection.FieldInfo field = typeof(ShipJob_WaitTime).GetField("startTick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (field == null || field.FieldType != typeof(int))
                        {
                            Log.ErrorOnce("RimMCP could not find ShipJob_WaitTime.startTick; lodgers waiting for a pickup shuttle report no leavesInTicks.", 0x52694d44);
                        }
                        else
                        {
                            waitStartTick = field;
                        }
                    }
                    if (waitStartTick == null)
                    {
                        return null;
                    }
                    return WaitTicksLeft((int)waitStartTick.GetValue(wait), wait.duration, Find.TickManager.TicksGame);
                }
            }
            catch (Exception)
            {
            }
            return null;
        }
    }
}
