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

        // Present only for a quest lodger (QuestUtility.IsQuestLodger: the pawn has an extra home or
        // mini faction from an ongoing quest). The quest is the one whose QuestPart_ExtraFaction
        // lists the pawn, named as the Quests tab shows it.
        public static object LodgerOf(Pawn pawn)
        {
            if (pawn == null || pawn.Dead || Find.QuestManager == null || !pawn.IsQuestLodger())
            {
                return null;
            }
            Quest quest = null;
            List<QuestPart_ExtraFaction> parts = Find.QuestManager.ExtraFactionQuestParts;
            for (int i = 0; i < parts.Count; i++)
            {
                QuestPart_ExtraFaction part = parts[i];
                if (part.quest == null || part.extraFaction == null || part.affectedPawns == null || !part.affectedPawns.Contains(pawn) ||
                    part.extraFaction.factionType != ExtraFactionType.HomeFaction && part.extraFaction.factionType != ExtraFactionType.MiniFaction)
                {
                    continue;
                }
                if (quest == null || part.quest.State == QuestState.Ongoing && quest.State != QuestState.Ongoing)
                {
                    quest = part.quest;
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

        // The game itself tells a lodger when the shuttle comes: QuestPart_ShuttleDelay lists the
        // lodgers and QuestPart_ShuttleLeaveDelay (a shuttle already here) lists them through the
        // shuttle's required pawns. Other quest delays are not tied to a pawn, so a lodger of a quest
        // with neither running gets null rather than a guess.
        public static int? LeavesInTicks(Quest quest, Pawn pawn)
        {
            if (quest == null || quest.State != QuestState.Ongoing)
            {
                return null;
            }
            List<int> candidates = new List<int>();
            List<QuestPart> parts = quest.PartsListForReading;
            for (int i = 0; i < parts.Count; i++)
            {
                QuestPart_ShuttleDelay arrival = parts[i] as QuestPart_ShuttleDelay;
                if (arrival != null && arrival.State == QuestPartState.Enabled && arrival.lodgers != null && arrival.lodgers.Contains(pawn))
                {
                    candidates.Add(arrival.TicksLeft);
                    continue;
                }
                QuestPart_ShuttleLeaveDelay leave = parts[i] as QuestPart_ShuttleLeaveDelay;
                if (leave != null && leave.State == QuestPartState.Enabled && leave.shuttle != null)
                {
                    CompShuttle shuttle = leave.shuttle.TryGetComp<CompShuttle>();
                    if (shuttle != null && shuttle.requiredPawns != null && shuttle.requiredPawns.Contains(pawn))
                    {
                        candidates.Add(leave.TicksLeft);
                    }
                }
            }
            return SoonestTicks(candidates);
        }
    }
}
