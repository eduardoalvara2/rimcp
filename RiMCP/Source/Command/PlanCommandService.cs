using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using RimWorld;
using RiMCP.Bridge;
using RiMCP.Read;
using Verse;

namespace RiMCP.Command
{
    // The planning overlay (Architect, Orders, Plan), painted with the game's own Plan tools:
    // Designator_Plan_Add to paint a colour (it joins touching cells of that colour into one plan
    // and takes a cell from a plan of another colour) and Designator_Plan_Remove to take cells out.
    // A plan changes nothing in the colony; it is only an overlay for the player.
    internal static class PlanCommandService
    {
        public static BridgeResponse SetPlan(BridgeRequest request, RouteMatch route)
        {
            SetPlanBody body = CommandUtil.ReadBody<SetPlanBody>(request);
            string requestId = CommandUtil.ValidateRequestId(body.RequestId);
            bool adding = body.Add != null && body.Add.Length > 0;
            bool removing = body.Remove != null && body.Remove.Length > 0;
            if (!adding && !removing)
            {
                throw new CommandException(400, "Give add or remove rectangles. " + ColorsSentence());
            }
            ColorDef color = null;
            if (!string.IsNullOrWhiteSpace(body.Color))
            {
                color = FindColor(body.Color.Trim());
            }
            else if (adding)
            {
                throw new CommandException(400, "Field 'color' is required to add plan cells. " + ColorsSentence());
            }
            CommandContext context = CommandUtil.ContextFor(body.MapId);
            CommandUtil.RequireCurrentMap(context);
            Map map = context.Map;

            // Everything is checked before anything changes, so a refused request changes nothing.
            int addOutside, removeOutside;
            List<IntVec3> addCells = CommandCells.FromRects(body.Add, map, "add", out addOutside);
            List<IntVec3> removeCells = CommandCells.FromRects(body.Remove, map, "remove", out removeOutside);
            RequestKey key = RequestKey.For("set_plan", requestId, map, color == null ? null : color.defName, body.Add, body.Remove);
            return CommandReceipts.Once(context, key, () => Paint(map, color, addCells, addOutside, adding, removeCells, removeOutside, removing));
        }

        // The colours the game's Plan tool offers, in its order.
        internal static List<ColorDef> Colors()
        {
            return Designator_Plan_Add.Colors.ToList();
        }

        // By defName or by the label the menu shows, in any case.
        internal static ColorDef FindColor(string name)
        {
            List<ColorDef> colors = Colors();
            ColorDef found = colors.FirstOrDefault(c => string.Equals(c.defName, name, StringComparison.OrdinalIgnoreCase))
                ?? colors.FirstOrDefault(c => string.Equals(c.LabelCap.ToString(), name, StringComparison.OrdinalIgnoreCase));
            if (found == null)
            {
                throw new CommandException(400, "Unknown plan colour '" + name + "'. " + ColorsSentence());
            }
            return found;
        }

        private static string ColorsSentence()
        {
            return "Valid colours: " + string.Join(", ", Colors().Select(c => c.defName + " (" + c.LabelCap + ")").ToArray()) + ".";
        }

        private static CommandResult Paint(Map map, ColorDef color, List<IntVec3> addCells, int addOutside, bool adding, List<IntVec3> removeCells, int removeOutside, bool removing)
        {
            // The Plan tool works on the selected plan and keeps it selected, so the player's
            // selection is put back afterwards, and nothing is selected while it paints.
            List<object> saved = new List<object>(Find.Selector.SelectedObjectsListForReading);
            Find.Selector.ClearSelection();
            Dictionary<string, object> added = null;
            Dictionary<string, object> removed = null;
            bool changed = false;
            try
            {
                if (adding)
                {
                    int applied;
                    added = AddCells(map, color, addCells, addOutside, out applied);
                    changed |= applied > 0;
                }
                if (removing)
                {
                    int applied;
                    removed = RemoveCells(map, color, removeCells, removeOutside, out applied);
                    changed |= applied > 0;
                }
            }
            finally
            {
                Find.Selector.ClearSelection();
                foreach (object item in saved.Where(StillSelectable))
                {
                    Find.Selector.Select(item, false, false);
                }
            }
            return new CommandResult(changed, Dto.Obj(
                Dto.Field("color", color == null ? null : ColorDto(color)),
                Dto.Field("added", added),
                Dto.Field("removed", removed),
                Dto.Field("plans", PlansByColor(map)),
                Dto.Field("colors", Colors().Select(ColorDto).ToArray())));
        }

        private static Dictionary<string, object> AddCells(Map map, ColorDef color, List<IntVec3> cells, int outside, out int applied)
        {
            Designator_Plan_Add tool = new PlanBrush(color);
            CellOutcomes outcomes = new CellOutcomes { Outside = outside };
            List<IntVec3> toPaint = new List<IntVec3>();
            int recoloured = 0;
            foreach (IntVec3 cell in cells)
            {
                AcceptanceReport report = tool.CanDesignateCell(cell);
                Plan there = map.planManager.PlanAt(cell);
                if (!report.Accepted)
                {
                    outcomes.Reject(cell, string.IsNullOrEmpty(report.Reason) ? "The Plan tool does not accept this cell." : report.Reason);
                }
                else if (there != null && there.Color == color)
                {
                    outcomes.AlreadySatisfied++;
                }
                else
                {
                    toPaint.Add(cell);
                    outcomes.Applied++;
                    recoloured += there != null ? 1 : 0;
                }
            }
            if (toPaint.Count > 0)
            {
                tool.DesignateMultiCell(toPaint);
            }
            applied = outcomes.Applied;
            Dictionary<string, object> dto = (Dictionary<string, object>)outcomes.ToDto();
            if (recoloured > 0)
            {
                dto["takenFromOtherColours"] = recoloured;
            }
            return dto;
        }

        private static Dictionary<string, object> RemoveCells(Map map, ColorDef color, List<IntVec3> cells, int outside, out int applied)
        {
            Designator_Plan_Remove tool = new Designator_Plan_Remove();
            CellOutcomes outcomes = new CellOutcomes { Outside = outside };
            List<IntVec3> toRemove = new List<IntVec3>();
            foreach (IntVec3 cell in cells)
            {
                Plan there = map.planManager.PlanAt(cell);
                if (!tool.CanDesignateCell(cell).Accepted)
                {
                    // The tool accepts a cell exactly when a plan covers it.
                    outcomes.AlreadySatisfied++;
                }
                else if (color != null && there.Color != color)
                {
                    outcomes.Reject(cell, "Planned in " + there.Color.LabelCap + ", not " + color.LabelCap + ".");
                }
                else
                {
                    toRemove.Add(cell);
                    outcomes.Applied++;
                }
            }
            if (toRemove.Count > 0)
            {
                tool.DesignateMultiCell(toRemove);
            }
            applied = outcomes.Applied;
            return (Dictionary<string, object>)outcomes.ToDto();
        }

        // What the map's overlay holds now: each colour's plans and cells.
        private static object[] PlansByColor(Map map)
        {
            return map.planManager.AllPlans
                .GroupBy(plan => plan.Color)
                .OrderBy(group => group.Key.displayOrder)
                .Select(group => (object)Dto.Obj(
                    Dto.Field("color", group.Key.defName),
                    Dto.Field("label", group.Key.LabelCap.ToString()),
                    Dto.Field("plans", group.Count()),
                    Dto.Field("cells", group.Sum(plan => plan.CellCount))))
                .ToArray();
        }

        private static object ColorDto(ColorDef color)
        {
            return Dto.Obj(Dto.Field("defName", color.defName), Dto.Field("label", color.LabelCap.ToString()));
        }

        // A selection survives only while what it holds does.
        private static bool StillSelectable(object item)
        {
            Thing thing = item as Thing;
            if (thing != null)
            {
                return !thing.Destroyed && thing.Spawned;
            }
            Zone zone = item as Zone;
            if (zone != null)
            {
                return zone.Map != null && zone.Map.zoneManager.AllZones.Contains(zone);
            }
            Plan plan = item as Plan;
            return plan != null && plan.planManager.AllPlans.Contains(plan) && plan.CellCount > 0;
        }

        // The game's Plan tool with its colour already chosen, as the colour menu does by setting it.
        private sealed class PlanBrush : Designator_Plan_Add
        {
            public PlanBrush(ColorDef color)
            {
                colorDef = color;
            }
        }

        [DataContract]
        private sealed class SetPlanBody
        {
            [DataMember(Name = "mapId")]
            public string MapId { get; set; }

            [DataMember(Name = "color")]
            public string Color { get; set; }

            [DataMember(Name = "add")]
            public CellRectBody[] Add { get; set; }

            [DataMember(Name = "remove")]
            public CellRectBody[] Remove { get; set; }

            [DataMember(Name = "requestId")]
            public string RequestId { get; set; }
        }
    }
}
