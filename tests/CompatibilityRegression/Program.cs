using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using RimWorld;
using Verse;

internal static class Program
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static Assembly mod;
    private static int passed;
    private static int failed;

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: CompatibilityRegression.exe <RimWorld 1.6 managed directory> <RiMCP.dll>");
            return 2;
        }
        string managed = Path.GetFullPath(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
        {
            string path = Path.Combine(managed, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        try
        {
            return Run(Path.GetFullPath(args[1]));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 2;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string modPath)
    {
        mod = Assembly.LoadFrom(modPath);
        Console.WriteLine("Testing " + mod.GetName().Version + " with RimWorld " + typeof(Game).Assembly.GetName().Version);
        // All state belongs to this test process. No game startup, networking,
        // player config, or native Unity initialization is performed.
        Current.Game = null;
        Current.CreatingWorld = null;
        Current.ProgramState = ProgramState.Entry;
        typeof(DefOfHelper).GetField("bindingNow", Static).SetValue(null, true);
        SetAccess("full", AllGroups());
        ResearchProjectDef alpha = Project("RegressionAlpha");
        Project("RegressionBeta");
        Project("RegressionGamma");
        foreach (string suffix in new[] { "Alpha", "Beta", "Gamma" })
            DefDatabase<WorkTypeDef>.Add(new WorkTypeDef { defName = "RegressionWork" + suffix, label = "Regression work " + suffix });

        Test("research listing at main menu retains definitions without colony progress", () =>
        {
            Dictionary<string, object> data = Data(Call("ResearchReadService", "GetResearch", "/v1/research?detail=full"));
            var rows = Rows(data["projects"]);
            Check(rows.Count == 3, "expected three seeded research definitions");
            foreach (Dictionary<string, object> row in rows) CheckResearchMetadata(row);
            Check(!data.ContainsKey("current"), "no selected colony project exists");
            Check(!data.ContainsKey("blockers"), "blockers describe a colony, so there are none at the main menu");
            ExpectBridgeError(409, () => Invoke("RiMCP.Read.ResearchReadService", "GetResearch", Request("/v1/research?availableOnly=true"), Route(null, null)));
        });
        Test("research definition lookup at main menu", () =>
        {
            var data = Data(Call("DefReadService", "GetDef", "/v1/defs/RegressionAlpha?kind=research", "defName", alpha.defName));
            CheckResearchMetadata((Dictionary<string, object>)data["research"]);
        });
        Test("research definition search at main menu", () =>
        {
            var data = Data(Call("DefReadService", "SearchDefs", "/v1/defs?kind=ResearchProject&query=Regression&limit=10"));
            var rows = Rows(data["defs"]);
            Check(rows.Count == 3, "research search must include every seeded match");
            foreach (Dictionary<string, object> row in rows) CheckResearchMetadata((Dictionary<string, object>)row["research"]);
        });
        Test("quest listing at main menu is empty", () =>
        {
            Check(Rows(Data(Call("QuestWorldReadService", "ListQuests", "/v1/quests"))["quests"]).Count == 0, "quests must be empty");
            Check(Rows(Data(Call("QuestWorldReadService", "ListQuests", "/v1/quests?tab=available"))["quests"]).Count == 0, "a tab of no quests must be empty");
            ExpectBridgeError(400, () => Invoke("RiMCP.Read.QuestWorldReadService", "ListQuests", Request("/v1/quests?tab=finished"), Route()));
        });
        Test("events need a loaded game", () =>
        {
            ExpectBridgeError(409, () => Invoke("RiMCP.Read.EventReadService", "GetEvents", Request("/v1/events"), Route()));
        });
        Test("History pages by message id and by tick, reports repeats once, starts over after a load, and flags recorded losses after the cursor", CheckHistoryPaging);
        Test("the History watch, on the game's own archive, sees culled entries go and flags arrivals culled between looks", CheckHistoryWatch);
        Test("dialog answers name the page they read, and the player answering, closing, cancel, and revoked access end the interaction", CheckInteractionPages);
        Test("a count dialog takes a value within its range, and other dialogs take none", CheckCountDialog);
        Test("a player's answer that leaves the dialog open ends the agent's part, and changed options make a new page", CheckDialogTakeover);
        Test("dialog answers follow the press rules and keep their receipts after the dialog is forgotten", CheckDialogPressRules);
        Test("an answer to options that shrank since they were read is refused before its option's code is looked up", CheckLateAnswer);
        Test("a press that fails cancels the targeting it started and settles its dialog, and none runs while the player targets", CheckPressFailure);
        Test("letter revisions belong to one loaded game", CheckLetterRevision);
        Test("every right-click menu provider and button type in the game is classified", CheckGameActionTables);
        Test("options and buttons are the game's only when their code is, and the audited ones are refused", CheckActionOrigins);
        Test("the audit tables name launching, comms calls, ceremonies, and permits", CheckAuditedOrigins);
        Test("game buttons and options are refused by the code they compose: ritual ability parts, a sealable, a bed's owner code, and a comms call", CheckComposedAudit);
        Test("ideology enumeration without a world is empty", () =>
        {
            // This is the exact enumerable used by both ideology endpoints.
            // Calling it directly avoids ModsConfig's native-engine startup.
            var ideos = (IEnumerable)Invoke("RiMCP.Read.IdeoligionReadService", "Ideos");
            Check(!ideos.Cast<object>().Any(), "ideologies must be empty");
        });
        Test("world listing at main menu is empty", () =>
        {
            var data = Data(Call("QuestWorldReadService", "ListWorld", "/v1/world"));
            Check(!data.ContainsKey("playerFaction"), "no player faction exists");
            Check(Rows(data["factions"]).Count == 0, "factions must be empty");
            Check(Rows(data["worldObjects"]).Count == 0, "world objects must be empty");
        });
        Test("research write at main menu rejects with 409", () =>
        {
            ExpectCommandError(409, () => Invoke("RiMCP.Command.ResearchCommandService", "SetCurrent",
                Request("/v1/research/current", "PUT", "{\"projectDefName\":\"RegressionAlpha\"}"), Route()));
        });
        Test("numeric cursor survives JSON and selects the next page", () =>
        {
            const string path = "/v1/defs?kind=workType&query=RegressionWork&limit=1";
            var first = Call("DefReadService", "SearchDefs", path);
            Check(first["nextCursor"] is int, "nextCursor must be a JSON number, not a string");
            Check((bool)first["truncated"], "first page must be truncated");
            int cursor = (int)first["nextCursor"];
            var second = Call("DefReadService", "SearchDefs", path + "&cursor=" + cursor);
            var firstRow = (Dictionary<string, object>)Rows(Data(first)["defs"])[0];
            var secondRow = (Dictionary<string, object>)Rows(Data(second)["defs"])[0];
            Check((string)firstRow["defName"] == "RegressionWorkAlpha" && (string)secondRow["defName"] == "RegressionWorkBeta", "cursor skipped or repeated a definition");
            var last = Call("DefReadService", "SearchDefs", path + "&cursor=" + (int)second["nextCursor"]);
            Check(!(bool)last["truncated"] && !last.ContainsKey("nextCursor"), "last page must finish pagination");
        });
        Test("def subclass kinds search their ancestor's database", () =>
        {
            // Subclass defs live in DefDatabase<WorkTypeDef>; DefDatabase<ProbeWorkTypeDef> stays empty.
            // Adding after earlier searches also checks that cached def indexes pick up new defs.
            DefDatabase<WorkTypeDef>.Add(new ProbeWorkTypeDef { defName = "SubclassProbe", label = "Subclass probe" });
            var rows = Rows(Data(Call("DefReadService", "SearchDefs", "/v1/defs?kind=probeWorkType&limit=10"))["defs"]);
            Check(rows.Count == 1 && (string)((Dictionary<string, object>)rows[0])["defName"] == "SubclassProbe", "subclass kind must find its defs");
            Check(Rows(Data(Call("DefReadService", "SearchDefs", "/v1/defs?kind=workType&query=SubclassProbe"))["defs"]).Count == 1, "parent kind must include subclass defs");
            Data(Call("DefReadService", "GetDef", "/v1/defs/SubclassProbe?kind=probeWorkType", "defName", "SubclassProbe"));
        });
        Test("dispatcher spreads a burst across frames within its time budget", CheckDispatcherBudget);
        Test("advance runs complete at the target and end on outside changes", () =>
        {
            object game = new object();
            object done = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast), null);
            Step(done, Observation(game, 150, TimeSpeed.Superfast));
            Check(Field<string>(done, "Status") == "running", "a run must keep going before its target");
            Step(done, Observation(game, 200, TimeSpeed.Superfast));
            Check(Field<string>(done, "Status") == "completed" && Field<int>(done, "EndTick") == 200, "a run must complete at its target tick");

            object paused = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast), null);
            Step(paused, Observation(game, 150, TimeSpeed.Paused));
            Check(Field<string>(paused, "Status") == "interrupted" && Field<string>(paused, "EndReason") == "paused", "an outside pause must interrupt the run");

            object reloaded = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast), null);
            Step(reloaded, Observation(new object(), 150, TimeSpeed.Superfast));
            Check(Field<string>(reloaded, "EndReason") == "gameUnloaded", "loading another game must interrupt the run");
        });
        Test("advance stop conditions fire on changes during the run, not on the starting state", () =>
        {
            object game = new object();
            object start = Observation(game, 100, TimeSpeed.Superfast, null,
                new[] { Colonist("A", bleeding: true), Colonist("B") }, new[] { Letter(1, "Old raid", true) });
            object run = AdvanceRun(game, start, null);
            Step(run, Observation(game, 110, TimeSpeed.Superfast, null,
                new[] { Colonist("A", bleeding: true), Colonist("B") }, new[] { Letter(1, "Old raid", true), Letter(2, "Trader", false) }));
            Check(Field<string>(run, "Status") == "running", "existing injuries, old letters, and unrequested conditions must not stop the run");
            Check(Events(run).Single() == "letter", "unrequested conditions must still be recorded");
            Step(run, Observation(game, 120, TimeSpeed.Superfast, null,
                new[] { Colonist("A", bleeding: true), Colonist("B", injuries: 1) }, new[] { Letter(1, "Old raid", true), Letter(2, "Trader", false) }));
            object stoppedBy = Field<object>(run, "StoppedBy");
            Check(Field<string>(run, "Status") == "stopped" && Field<string>(stoppedBy, "Kind") == "injured" && Field<string>(stoppedBy, "PawnId") == "B", "a new injury must stop the run");
        });
        Test("advance stops when stored food drops low during the run, not when it starts low", () =>
        {
            object game = new object();
            object lowAtStart = AdvanceRun(game, LowFood(Observation(game, 100, TimeSpeed.Superfast), "low"), null);
            Step(lowAtStart, LowFood(Observation(game, 110, TimeSpeed.Superfast), "low"));
            Check(Field<string>(lowAtStart, "Status") == "running", "food that was already low must not stop the run");

            object run = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast), null);
            Step(run, LowFood(Observation(game, 110, TimeSpeed.Superfast), "stored food is low"));
            object stoppedBy = Field<object>(run, "StoppedBy");
            Check(Field<string>(run, "Status") == "stopped" && Field<string>(stoppedBy, "Kind") == "lowFood" && Field<string>(stoppedBy, "Detail") == "stored food is low", "food dropping low must stop the run by default");
        });
        Test("advance stops when a fire starts in the Home area and again as it grows, not on one burning at the start", CheckFireStops);
        Test("advance stops when a colonist starts starving, malnutrition worsens, or a colonist becomes stuck", CheckColonistStops);
        Test("a colonist is stuck only after an hour trapped, and starts over when freed or after a gap", CheckStuckTimer);
        Test("a fire episode stops once per size however it flickers, and ends only once it has been out a while", CheckFireEpisode);
        Test("a stuck check tries one target per place, nearest first, up to a cap", CheckStuckTargets);
        Test("fire, starving, stuck, and bleedingCritical stop by default, and the schema offers exactly the run's conditions", CheckStopConditions);
        Test("pawn row facts: stage names, inspiration ticks left, the soonest lodger timer, and what the tool text promises", () =>
        {
            const string type = "RiMCP.Read.PawnRowFacts";
            Check((string)Invoke(type, "StageName", DevelopmentalStage.Newborn) == "Newborn" && (string)Invoke(type, "StageName", DevelopmentalStage.Baby) == "Baby" && (string)Invoke(type, "StageName", DevelopmentalStage.Child) == "Child" && (string)Invoke(type, "StageName", DevelopmentalStage.Adult) == "Adult" && Invoke(type, "StageName", DevelopmentalStage.None) == null, "the stage is named as the game names it");
            Check((int)Invoke(type, "InspirationTicksLeft", 1f, 15000) == 45000 && (int)Invoke(type, "InspirationTicksLeft", 1f, 90000) == 0, "inspiration ticks left are the duration minus the age, never below 0");
            Check((int?)Invoke(type, "SoonestTicks", new[] { 900, 0, 300, -5 }) == 300 && Invoke(type, "SoonestTicks", new[] { 0, -1 }) == null && Invoke(type, "SoonestTicks", new int[0]) == null, "leavesInTicks is the soonest running timer, null when none runs");
            FieldInfo startTick = typeof(ShipJob_WaitTime).GetField("startTick", BindingFlags.Instance | BindingFlags.NonPublic);
            Check(startTick != null && startTick.FieldType == typeof(int), "ShipJob_WaitTime.startTick is a non-public instance int in the referenced assembly");
            Check(typeof(RimWorld.QuestGen.QuestPart_AddShipJob_WaitTime).GetField("duration", BindingFlags.Instance | BindingFlags.Public) != null && typeof(RimWorld.QuestGen.QuestPart_AddShipJob).GetField("transportShip", BindingFlags.Instance | BindingFlags.Public) != null, "the pickup wait part keeps its public duration and transportShip");
            Check((bool)Invoke(type, "QuestCounts", true, false, true) && (bool)Invoke(type, "QuestCounts", false, true, false) && !(bool)Invoke(type, "QuestCounts", false, true, true) && !(bool)Invoke(type, "QuestCounts", false, false, false), "a quest counts when Ongoing, or as a refugee quest for a pawn who is not a colonist");
            Check((bool)Invoke(type, "DelaySignals", new List<string> { "a", "b" }, "b") && !(bool)Invoke(type, "DelaySignals", new List<string> { "a" }, "b") && !(bool)Invoke(type, "DelaySignals", new List<string> { "a" }, null) && !(bool)Invoke(type, "DelaySignals", null, "a"), "a delay is the one whose completion signal a Leave part waits on");
            Check((int?)Invoke(type, "WaitTicksLeft", 1000, 600, 1200) == 400 && Invoke(type, "WaitTicksLeft", -1, 600, 1200) == null, "a pickup wait ends at startTick plus duration and has no end before it starts");
            Check(Invoke(type, "DevelopmentalStageOf", (Pawn)null) == null && Invoke(type, "LodgerOf", (Pawn)null) == null && Invoke(type, "InspirationOf", (Pawn)null) == null, "no pawn, no facts");
            foreach (string tool in new[] { "list_pawns", "get_pawn" })
            {
                string text = Field<string>(Tool(tool), "Description");
                Check(text.Contains("`developmentalStage`") && text.Contains("`lodger`") && text.Contains("`leavesInTicks`") && text.Contains("`inspiration`"), tool + " documents the stage, lodger and inspiration fields");
            }
        });
        Test("guest facts: the tab's resistance, the recruit state, who carries a guest object, and what the descriptions promise", CheckGuestFacts);
        Test("beds count free slots by owner, or by patient for a medical bed, and list_buildings documents them", CheckBedFacts);
        Test("bleeding reads as the Health tab shows it: rate per day, hours until blood loss kills, most urgent first", CheckBleedingReads);
        Test("advance stops when a colonist's bleeding turns critical, even between short runs, once per bleeding, and again only after it stops", CheckBleedingStops);
        Test("advance retries are recognised across recent runs and need matching arguments", CheckAdvanceReceipts);
        Test("get_advance answers for the requested run, and a deferred reply stays bound to it", CheckAdvanceWaitBinding);
        Test("a waiting request returns when its run ends, with that run's result", CheckDeferredDispatch);
        Test("an observation failure ends the run and pauses, while an outside pause is left alone", CheckObserverFailure);
        Test("get_advance only defaults to a run from the loaded game", () =>
        {
            FieldInfo latest = mod.GetType("RiMCP.Command.AdvanceRunner", true).GetField("latest", Static);
            object game = new object();
            latest.SetValue(null, AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast)));
            try
            {
                Check(!Data(Call("TimeCommandService", "GetAdvance", "/v1/time/advance", null, null, "RiMCP.Command.")).ContainsKey("run"), "a run from another save must not be reported as current");
            }
            finally
            {
                latest.SetValue(null, null);
            }
        });
        Test("load ids change with every loaded game and guard commands", CheckLoadGuard);
        Test("every tool has an access group, and the groups match the plan", () =>
        {
            IEnumerable tools = (IEnumerable)mod.GetType("RiMCP.Shared.ToolManifest", true).GetProperty("McpTools", Static).GetValue(null);
            Dictionary<string, int> counts = tools.Cast<object>().GroupBy(tool => Field<string>(tool, "Group") ?? "(none)").ToDictionary(group => group.Key, group => group.Count());
            var expected = new Dictionary<string, int> { { "observe", 46 }, { "diagnostics", 4 }, { "time", 2 }, { "administration", 14 }, { "orders", 5 }, { "pawnControl", 6 }, { "decisions", 3 }, { "gameSettings", 2 }, { "gameSetup", 14 } };
            int count;
            Check(counts.Count == expected.Count && expected.All(pair => counts.TryGetValue(pair.Key, out count) && count == pair.Value),
                "group sizes: " + string.Join(", ", counts.Select(pair => pair.Key + "=" + pair.Value).ToArray()));
        });
        Test("the dialog, surgery, and mechanitor tools reach their handlers on their routes and groups", CheckForkTools);
        Test("the chat tools are declared and validated, the log keeps its order, and a waiting read returns when the player writes", CheckChat);
        Test("prepare_gravship_launch is declared and validated, finds what it reads in the game, and never reaches the window's Begin", CheckGravshipLaunch);
        Test("the launch window is the player's to begin, and list_gizmos and list_dialogs say so", CheckGravshipLaunchListings);
        Test("game dialogs are answered under dismiss_dialog's access, and dismiss_dialog closes only listed windows", CheckGameDialogs);
        Test("surgery and mech commands refuse bad input and a missing map before anything changes", CheckForkRefusals);
        Test("only windows the game opened on its own are the agents' to answer or close", CheckWindowClassification);
        Test("a dialog adapted again still finds its own code, so a mod's stays a mod's", CheckDialogUnwrap);
        Test("dismissing a window again is already satisfied", CheckIdempotentDismiss);
        Test("a dialog that cannot be read is left to the player", CheckUnreadableDialog);
        Test("the faction and settlement naming dialogs list their names and check them with their own rules", CheckNamingDialogs);
        Test("a naming dialog's OK applies the trimmed names with the dialog's own code", CheckNamingApply);
        Test("answer_dialog types a naming dialog's names, refusing missing or refused ones before anything runs", CheckNamingAnswers);
        Test("research defs show what they need to start, and a refusal names the unmet requirement", CheckResearchRequirements);
        Test("presets choose groups, and settings saved before presets migrate", CheckAccessPresets);
        Test("operations run one at a time, a step per frame, and stop at a safe step when cancelled or revoked", CheckOperationRunner);
        Test("operation retries return the original operation or an expired answer, for the last 1,000 requests", CheckOperationRetries);
        Test("replacing a loaded colony needs a save or a discard, and commitment mode keeps the game's rules", CheckReplaceRefusal);
        Test("a save file passes only when written by the save, complete, and plain XML with its header", CheckSaveFileCheck);
        Test("the save log watch counts errors on the saving thread and sees its marker", CheckSaveLogWatch);
        Test("save headers give version, mods, and commitment mode, and mods match as the game checks", CheckSaveHeader);
        Test("while the game changes only operation status answers, and cancelling follows the target's group", CheckBusyRouterAndCancel);
        Test("starting sites are filtered on the tile's own facts, longest growing period first", CheckSiteFilters);
        Test("settlement distances bound the nearest counted settlement, and a maximum needs one", CheckSettlementDistance);
        Test("custom difficulty settings read and write as the panel's controls show them", CheckDifficultySettings);
        Test("setup commands need an open setup and its current revision", CheckSetupOutsideSetup);
        Test("only unattended setup lets agents answer the game, and only the question asked", CheckAnswerConfirmation);
        Test("ideoligion names follow the dialogs' rules, and precepts sort into the screen's sections", CheckIdeoligionRules);
        Test("disabled groups are refused, and the access endpoint stays reachable", CheckAccessEnforcement);
        Test("single tools turn on or off as exceptions to their group, and settle back into presets", CheckToolAccess);
        Test("a stop asked for during an operation's last native step is reported, not lost", CheckStopAtLastNativeStep);
        Test("the master switch stops every operation, and stopping one follows its own tool", CheckOperationStopsFollowAccess);
        Test("while the game is held for a replacement, changes wait, and retries pass the load guard", CheckHeldGameAndRetries);
        Test("turning off Time ends and pauses a running advance", CheckTimeRevocation);
        Test("cell rectangles are bounded, clipped to the map, and de-duplicated", CheckCellRects);
        Test("rejected cells are all counted but listed only up to a cap", () =>
        {
            object outcomes = Activator.CreateInstance(mod.GetType("RiMCP.Command.CellOutcomes", true), true);
            MethodInfo reject = outcomes.GetType().GetMethod("Reject");
            for (int i = 0; i < 250; i++) reject.Invoke(outcomes, new object[] { new IntVec3(i, 0, 0), "blocked" });
            var dto = (Dictionary<string, object>)outcomes.GetType().GetMethod("ToDto").Invoke(outcomes, null);
            Check((int)dto["rejectedCount"] == 250 && ((object[])dto["rejected"]).Length == 200 && (bool)dto["rejectedListTruncated"], "every rejection must be counted and the list capped");
        });
        Test("a retry returns the first result whatever its outcome, without running again, and refuses a reused id", CheckReceipts);
        Test("list query fields split on commas, and unknown defNames are refused", () =>
        {
            DefDatabase<ThingCategoryDef>.Add(Category("RegressionChunks"));
            MethodInfo fromUri = mod.GetType("RiMCP.Read.ReadRequest", true).GetMethod("FromUri", Static);
            Func<string, object> request = query => fromUri.Invoke(null, new object[] { new Uri("http://127.0.0.1/v1/things?" + query) });
            object known = request("excludeCategory=RegressionChunks,%20RegressionChunks&layers=");
            string[] items = (string[])known.GetType().GetMethod("List").Invoke(known, new object[] { "excludeCategory" });
            Check(items.Length == 2 && items.All(item => item == "RegressionChunks"), "list items must be split and trimmed");
            Check(((string[])known.GetType().GetMethod("List").Invoke(known, new object[] { "layers" })).Length == 0, "an empty list field has no items");
            MethodInfo defList = known.GetType().GetMethod("DefList").MakeGenericMethod(typeof(ThingCategoryDef));
            Check(((IList)defList.Invoke(known, new object[] { "excludeCategory" })).Count == 2, "known categories must resolve");
            object unknown = request("excludeCategory=RegressionChunks,NoSuchCategory");
            ExpectBridgeError(400, () => defList.Invoke(unknown, new object[] { "excludeCategory" }));
        });
        Test("storage accepts lists the top-level categories it takes fully, partly, or not at all", CheckStorageAccepts);
        Test("storage accepts names the building's own refusals and the ranges it takes", CheckStorageLimits);
        Test("growing zones read the game's own growth, rest, and light for each plant", () =>
        {
            Type growing = mod.GetType("RiMCP.Read.GrowingSummary", true);
            foreach (string name in new[] { "Resting", "HasEnoughLight", "GrowthPerTick" })
            {
                Delegate getter = (Delegate)growing.GetField(name, Static).GetValue(null);
                Check(getter.Method.DeclaringType == typeof(Plant), name + " must read the game's Plant member, not the fallback");
            }
        });
        Test("map layers leave out their rows when they mark nothing", CheckMapLayers);
        Test("set_area paints the roof areas with the game's roof tools' checks, and each takes its cells out of the other", CheckRoofAreaPaint);
        Test("growing zones count roofed cells, overhead mountain, and roofs waiting for removal", CheckRoofCounts);
        Test("get_map_view offers exactly its layers, and set_area names both roof areas", CheckRoofSchemas);
        Test("a growing zone mostly under a roof gets a warning with the counts, and is never refused for it", CheckRoofWarning);
        Test("fishing zones are a kind of set_zone and the zone reads, and refuse without Odyssey, research, or the same kind of water", CheckFishingZones);
        Test("the trade tools reach their handlers on their routes and groups, and document the tradeable key", CheckTradeTools);
        Test("fire_incident reaches its handler in the game settings group and offers exactly the allow-listed incidents", CheckIncidentTool);
        Test("trade tools refuse bad input before anything runs, and each needs a loaded game", CheckTradeInputs);
        Test("goods a deal brings are read from the map under their own def, minified boxes and grown stacks included", CheckTradeArrivals);
        Test("a bought item that merged into an existing stack is an arrival, and goods that never come are not", CheckTradeArrival);
        Test("tradeable keys are def, stuff and quality, with a thing number where tradeables share one, and stay the same in a freshly built deal", CheckTradeKeys);
        Test("a trade session puts the game's statics back as it found them and is not blocked by a stale trader", CheckTradeSessionLifecycle);
        Test("fire_incident is off by default, refuses before anything is looked at, and no tool can turn it on", CheckIncidentGate);
        Test("the Trade option points to the trade tools, a trade ship call is supported and other comms calls stay refused", CheckTradeRefusalsPointToTools);
        Test("order_pawn and designate offer exactly the kinds they handle, and queue reaches the handler", () =>
        {
            CheckOfferedKinds("order_pawn", "order", "RiMCP.Command.PawnOrderCommandService", "Orders");
            CheckOfferedKinds("designate", "kind", "RiMCP.Command.DesignationCommandService", "Kinds");
            object spec = Tool("order_pawn");
            Check(ToolProperties(spec).ContainsKey("queue") && Field<string[]>(spec, "BodyKeys").Contains("queue"), "queue must be in the schema and sent in the body");
            Check(new[] { "x", "z" }.All(Field<string[]>(spec, "BodyKeys").Contains), "move's cell must be sent in the body");
        });
        Test("orders that cannot be queued are refused before anything changes", () =>
        {
            foreach (string order in new[] { "move", "attack", "rescue", "tend" })
            {
                ExpectCommandError(400, () => Invoke("RiMCP.Command.PawnOrderCommandService", "OrderPawn",
                    Request("/v1/pawns/Human1/orders", "POST", "{\"order\":\"" + order + "\",\"queue\":true,\"x\":1,\"z\":1,\"targetId\":\"Human2\"}"), Route("pawnId", "Human1")));
            }
        });
        Test("placement rotations parse by name, and blockers keep kind first and drop empty fields", () =>
        {
            Type placement = mod.GetType("RiMCP.Command.BuildPlacement", true);
            MethodInfo parse = placement.GetMethod("ParseRotation", Static);
            Check((Rot4?)parse.Invoke(null, new object[] { " East " }) == Rot4.East, "rotation names are trimmed and case-insensitive");
            Check(parse.Invoke(null, new object[] { "up" }) == null, "an unknown rotation must not parse");
            Check((string)placement.GetMethod("RotationName", Static).Invoke(null, new object[] { Rot4.West }) == "west", "rotations are named as the tools take them");

            Type dto = mod.GetType("RiMCP.Read.Dto", true);
            MethodInfo field = dto.GetMethod("Field", Static);
            Array fields = Array.CreateInstance(field.ReturnType, 2);
            fields.SetValue(field.Invoke(null, new object[] { "defName", "Steel" }), 0);
            fields.SetValue(field.Invoke(null, new object[] { "forbidden", null }), 1);
            var blocker = (Dictionary<string, object>)mod.GetType("RiMCP.Read.Blockers", true).GetMethod("Of", Static).Invoke(null, new object[] { "missingMaterial", "Needs steel.", fields });
            Check(blocker.Keys.SequenceEqual(new[] { "kind", "defName", "message" }), "blocker fields: " + string.Join(", ", blocker.Keys));
        });
        Test("set_plan is an Administration tool on the game's Plan tools, and refuses bad input before the game is touched", CheckPlanTool);
        Test("place_blueprint takes floors and floor rectangles, and remove_floor is an Orders tool, with every check that needs no game", CheckFloorTools);
        Test("a floor rectangle counts each cell once, groups refusals by reason, and takes its corners in either order", CheckCellSweep);
        Test("get_zone reads the terrain under a zone: counts by def, the terrains that deteriorate things faster, water cells, and per-cell terrain on request", CheckZoneTerrain);
        Test("list_rooms is an Observe read with exactly the sections it knows, a summary by default, and room ids built from the anchor cell", CheckRoomTool);
        Test("room measures: bounding box and runs, dark cells under 0.3 glow, what is two cells out from the walls, and floor against natural ground", CheckRoomMeasures);
        Test("food trends need six hours of samples and use the last three days", CheckFoodTrend);
        Test("bill states follow ShouldDoNow without changing the bill", CheckBillStates);
        Test("storage edits keep special filters and report any change to the accepted items", CheckStorageEdits);
        Test("storage entries change a special filter only when named, and say which still refuse what they allow", CheckSpecialFilterEntries);
        Test("a single-kind ingredient needs one kind with enough, and a mixed one adds kinds up", CheckIngredientKinds);
        Test("advance reports the most severe stop when several happen in one frame", () =>
        {
            // The game pauses itself for threat letters, and the target can be reached in the same frame.
            object game = new object();
            object run = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Colonist("A") }, new object[0]), null);
            Step(run, Observation(game, 300, TimeSpeed.Paused, "Raider", new[] { Colonist("A", downed: true) }, new[] { Letter(7, "Raid", true) }));
            Check(Field<string>(run, "Status") == "stopped" && Field<string>(Field<object>(run, "StoppedBy"), "Kind") == "downed", "the downed colonist must be reported as the cause");
            Check(Events(run).SequenceEqual(new[] { "downed", "hostiles", "threatLetter" }), "every change must be recorded in severity order: " + string.Join(", ", Events(run)));
        });
        Test("bill repeatCount appears in summary and full detail", CheckBillRepeatCount);
        Test("bill settings reject values the bill dialog cannot produce", CheckBillSettingsValidation);
        Test("pawn work reads leave uninitialized work settings untouched", () =>
        {
            // Visitors and raiders have a tracker without priorities. Reading priorities
            // from it logs an error and initializes it, mutating the save.
            var pawn = new Pawn();
            pawn.workSettings = new Pawn_WorkSettings(pawn);
            Check(Invoke("RiMCP.Read.PawnReadService", "SerializePawnWork", pawn) == null, "get_pawn must omit work for pawns that never work");
            Check(((object[])Invoke("RiMCP.Read.WorkReadService", "CompactWork", pawn)).Length == 0, "list_work must omit work for pawns that never work");
            Check(!pawn.workSettings.EverWork, "reads must not initialize work settings");
        });
        Test("permanent game conditions report no duration", () =>
        {
            // GameCondition.Duration and TicksLeft log an error for permanent conditions.
            var condition = new GameCondition { def = new GameConditionDef { defName = "RegressionPermanent", label = "regression permanent" }, Permanent = true };
            var row = (Dictionary<string, object>)Invoke("RiMCP.Read.EnvironmentReadService", "SerializeGameCondition", condition, "world");
            Check((bool)row["permanent"] && (string)row["scope"] == "world", "permanent world condition must be labelled");
            Check(!row.ContainsKey("durationTicks") && !row.ContainsKey("ticksLeft"), "permanent conditions have no duration");
        });
        Test("medical care parsing accepts enum names only", () =>
        {
            MethodInfo parse = mod.GetType("RiMCP.Command.PawnAssignmentCommandService", true).GetMethod("ParseEnum", Static).MakeGenericMethod(typeof(MedicalCareCategory));
            Func<string, object> call = value => parse.Invoke(null, new object[] { value, "care", "Medical care" });
            Check((MedicalCareCategory)call("best") == MedicalCareCategory.Best, "names must parse case-insensitively");
            // Enum.TryParse would turn these into other, valid categories.
            foreach (string value in new[] { "3", "NoMeds,HerbalOrWorse" })
                ExpectCommandError(400, () => call(value));
        });
        Test("colony research still reports real finished and progress values", () =>
        {
            // Bypass the Game constructor, which boots native engine systems;
            // use the real manager and its actual progress dictionary.
            Game game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
            game.researchManager = new ResearchManager();
            var progress = (Dictionary<ResearchProjectDef, float>)typeof(ResearchManager)
                .GetField("progress", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(game.researchManager);
            progress[alpha] = 40f;
            Current.Game = game;
            try
            {
                var row = (Dictionary<string, object>)Invoke("RiMCP.Read.ResearchReadService", "SerializeProject", alpha, Detail("Summary"));
                Check((float)row["progress"] == 40f && !(bool)row["finished"], "partial progress must remain available");
                progress[alpha] = 100f;
                row = (Dictionary<string, object>)Invoke("RiMCP.Read.ResearchReadService", "SerializeProject", alpha, Detail("Full"));
                Check((float)row["progress"] == 100f && (bool)row["finished"], "completed research must remain finished");
            }
            finally { Current.Game = null; }
        });
        Console.WriteLine(passed + " passed; " + failed + " failed.");
        return failed == 0 ? 0 : 1;
    }

    private static ResearchProjectDef Project(string name)
    {
        var project = new ResearchProjectDef { defName = name, label = name, baseCost = 100f, description = "Regression research metadata" };
        DefDatabase<ResearchProjectDef>.Add(project);
        return project;
    }

    private static void CheckResearchMetadata(Dictionary<string, object> row)
    {
        Check(row.ContainsKey("defName") && row.ContainsKey("baseCost"), "definition metadata is missing");
        Check(!row.ContainsKey("finished") && !row.ContainsKey("progress"), "unavailable colony research state must be omitted");
    }

    private static void CheckBillRepeatCount()
    {
        BillRepeatModeDefOf.RepeatCount = new BillRepeatModeDef { defName = "RepeatCount" };
        var bill = new Bill_Production
        {
            recipe = new RecipeDef { defName = "RegressionRecipe", label = "Regression recipe" },
            repeatMode = BillRepeatModeDefOf.RepeatCount,
            repeatCount = 7,
            targetCount = 99
        };
        Type recordType = mod.GetType("RiMCP.Read.ProductionReadService+BillRecord", true);
        object record = Activator.CreateInstance(recordType, new object[] { null, null, bill });
        foreach (string detail in new[] { "Summary", "Full" })
        {
            var row = (Dictionary<string, object>)Invoke("RiMCP.Read.ProductionReadService", "SerializeBill", record, Detail(detail), null);
            Check(row.ContainsKey("repeatCount") && (int)row["repeatCount"] == 7, "repeatCount missing/incorrect in " + detail);
            Check((int)row["targetCount"] == 99, "repeatCount must not replace targetCount in " + detail);
        }
    }

    private static void CheckBillSettingsValidation()
    {
        const string service = "RiMCP.Command.ProductionCommandService";
        Type bodyType = mod.GetType(service + "+BillSettingsBody", true);
        var bill = new Bill_Production
        {
            recipe = new RecipeDef { defName = "RegressionSettingsRecipe", label = "Regression settings recipe" },
            targetCount = 10,
            unpauseWhenYouHave = 5
        };
        Func<string, object, object> resolve = (property, value) =>
        {
            object body = Activator.CreateInstance(bodyType, true);
            bodyType.GetProperty(property).SetValue(body, value);
            return Invoke(service, "ResolveBillSettings", bill, body, null);
        };

        // NaN passes a plain range check and makes WorkGiver_DoBill find no ingredients.
        foreach (float radius in new[] { float.NaN, float.PositiveInfinity, 0f, 2.5f, 1000f })
            ExpectCommandError(400, () => resolve("IngredientSearchRadius", (float?)radius));
        object unlimited = resolve("IngredientSearchRadius", (float?)150f);
        Check((float)unlimited.GetType().GetField("IngredientSearchRadius").GetValue(unlimited) == Bill.MaxIngredientSearchRadius, "a radius of 100 or more must be stored as unlimited");

        resolve("UnpauseWhenYouHave", (int?)0);
        ExpectCommandError(400, () => resolve("UnpauseWhenYouHave", (int?)10));

        // Like Dialog_BillConfig, changing the target moves the unpause threshold with it.
        Invoke(service, "ApplyBillSettings", bill, resolve("TargetCount", (int?)20));
        Check(bill.targetCount == 20 && bill.unpauseWhenYouHave == 15, "raising the target must keep the unpause gap");
        Invoke(service, "ApplyBillSettings", bill, resolve("TargetCount", (int?)3));
        Check(bill.targetCount == 3 && bill.unpauseWhenYouHave == 0, "lowering the target must keep unpause below it");
    }

    private static void CheckDispatcherBudget()
    {
        // Three handlers that each take longer than a 4 ms frame budget: every frame must run
        // exactly one of them and record how long it held the main thread.
        Type dispatcherType = mod.GetType("RiMCP.Bridge.MainThreadDispatcher", true);
        Type responseType = mod.GetType("RiMCP.Bridge.BridgeResponse", true);
        Delegate slow = Expression.Lambda(typeof(Func<>).MakeGenericType(responseType), Expression.Block(
            Expression.Call(typeof(Thread).GetMethod("Sleep", new[] { typeof(int) }), Expression.Constant(10)),
            Expression.Call(responseType.GetMethod("Json", Static), Expression.Constant(200), Expression.Constant("{}")))).Compile();
        object dispatcher = Activator.CreateInstance(dispatcherType, true);
        Func<int> queued = () => (int)dispatcherType.GetProperty("QueuedCount").GetValue(dispatcher);
        Task<object>[] callers = Enumerable.Range(0, 3)
            .Select(_ => Task.Run(() => dispatcherType.GetMethod("Invoke").Invoke(dispatcher, new object[] { slow, 10000 })))
            .ToArray();
        for (int wait = 0; queued() < 3 && wait < 500; wait++) Thread.Sleep(10);
        Thread.Sleep(50);
        Check(queued() == 3, "expected three queued requests");
        for (int expected = 2; expected >= 0; expected--)
        {
            dispatcherType.GetMethod("ProcessQueued").Invoke(dispatcher, new object[] { 16, 4.0 });
            Check(queued() == expected, "each frame must stop after the budget is spent; " + queued() + " left, expected " + expected);
        }
        Check(Task.WaitAll(callers, 5000), "callers must complete");
        foreach (Task<object> caller in callers)
        {
            object ms = responseType.GetField("MainThreadMs").GetValue(caller.Result);
            Check(ms != null && (double)ms >= 9, "response must record main-thread time");
        }
    }

    private static object AdvanceRun(object game, object baseline, string[] stopOn = null, string requestId = null, int id = 1)
    {
        Type type = mod.GetType("RiMCP.Command.AdvanceRun", true);
        stopOn = stopOn ?? (string[])type.GetField("DefaultStopOn").GetValue(null);
        int start = Field<int>(baseline, "Tick");
        return Activator.CreateInstance(type, new object[] { id, requestId, game, TimeSpeed.Superfast, start, start + 100, 1f, stopOn, baseline });
    }

    private static void CheckAdvanceReceipts()
    {
        // FindReceipt is what advance_time consults before starting a run.
        Type runType = mod.GetType("RiMCP.Command.AdvanceRun", true);
        MethodInfo find = mod.GetType("RiMCP.Command.AdvanceRunner", true).GetMethod("FindReceipt");
        string[] stopOn = (string[])runType.GetField("DefaultStopOn").GetValue(null);
        object game = new object();
        object first = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast), requestId: "first", id: 1);
        object second = AdvanceRun(game, Observation(game, 200, TimeSpeed.Superfast), requestId: "second", id: 2);
        Array runs = Array.CreateInstance(runType, 2);
        runs.SetValue(first, 0);
        runs.SetValue(second, 1);
        Func<object, string, float, object> receipt = (forGame, requestId, hours) =>
            find.Invoke(null, new object[] { runs, forGame, requestId, hours, TimeSpeed.Superfast, stopOn });

        Check(receipt(game, "first", 1f) == first, "a retry must find a run that is no longer the latest");
        Check(receipt(game, "third", 1f) == null && receipt(game, null, 1f) == null, "new or missing ids must start a run");
        Check(receipt(new object(), "first", 1f) == null, "runs from another loaded game must not match");
        ExpectCommandError(409, () => receipt(game, "first", 2f));
    }

    private static void CheckAdvanceWaitBinding()
    {
        // Two runs where the requested one is not the latest. Runs belong to the loaded game, which
        // is null in this harness.
        Type runner = mod.GetType("RiMCP.Command.AdvanceRunner", true);
        IList history = (IList)runner.GetField("history", Static).GetValue(null);
        FieldInfo latest = runner.GetField("latest", Static);
        object first = AdvanceRun(null, Observation(null, 100, TimeSpeed.Superfast), id: 1);
        object second = AdvanceRun(null, Observation(null, 200, TimeSpeed.Superfast), id: 2);
        history.Add(first);
        history.Add(second);
        latest.SetValue(null, second);
        Func<object, int> runId = response => (int)((Dictionary<string, object>)Data(Json.Deserialize<Dictionary<string, object>>(
            (string)response.GetType().GetField("Body").GetValue(response)))["run"])["id"];
        try
        {
            object response = Invoke("RiMCP.Command.TimeCommandService", "GetAdvance", Request("/v1/time/advance?runId=1&waitSeconds=5"), Route());
            Check(runId(response) == 1, "runId must select that run, not the latest");
            object deferred = response.GetType().GetField("Deferred").GetValue(response);
            Check(deferred != null, "waiting on a running run must defer the reply");
            Check(runId(((Delegate)deferred.GetType().GetField("Reply").GetValue(deferred)).DynamicInvoke()) == 1, "the deferred reply must describe the same run");
            object unknown = Invoke("RiMCP.Command.TimeCommandService", "GetAdvance", Request("/v1/time/advance?runId=9"), Route());
            Check((int)unknown.GetType().GetField("StatusCode").GetValue(unknown) == 404, "an unknown run must be reported");
        }
        finally
        {
            history.Clear();
            latest.SetValue(null, null);
        }
    }

    private static void CheckDeferredDispatch()
    {
        // The whole bridge path: the request waits off the main thread, returns as soon as its run
        // ends, and the reply is built for that run. The test thread plays the main thread.
        Type runner = mod.GetType("RiMCP.Command.AdvanceRunner", true);
        Type bridge = mod.GetType("RiMCP.Bridge.BridgeRuntime", true);
        IList history = (IList)runner.GetField("history", Static).GetValue(null);
        FieldInfo latest = runner.GetField("latest", Static);
        object first = AdvanceRun(null, Observation(null, 100, TimeSpeed.Superfast), id: 1);
        object second = AdvanceRun(null, Observation(null, 200, TimeSpeed.Superfast), id: 2);
        history.Add(first);
        history.Add(second);
        latest.SetValue(null, second);
        try
        {
            System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
            Task<object> call = Task.Run(() => bridge.GetMethod("Dispatch", Static).Invoke(null, new[] { Request("/v1/time/advance?runId=1&waitSeconds=10") }));
            MethodInfo pump = bridge.GetMethod("ProcessMainThreadQueue", Static);
            bool ended = false;
            while (!call.IsCompleted && elapsed.Elapsed.TotalSeconds < 8)
            {
                pump.Invoke(null, null);
                if (!ended && elapsed.Elapsed.TotalMilliseconds > 300)
                {
                    Field<System.Threading.ManualResetEventSlim>(first, "Ended").Set();
                    ended = true;
                }
                Thread.Sleep(5);
            }
            Check(call.IsCompleted && elapsed.Elapsed.TotalSeconds < 3, "the wait must end when its run ends, not at the timeout");
            object response = call.Result;
            string body = (string)response.GetType().GetField("Body").GetValue(response);
            Check((int)((Dictionary<string, object>)Data(Json.Deserialize<Dictionary<string, object>>(body))["run"])["id"] == 1, "the reply must describe the awaited run: " + body);
        }
        finally
        {
            history.Clear();
            latest.SetValue(null, null);
        }
    }

    private static void Step(object run, object observation)
    {
        run.GetType().GetMethod("Step").Invoke(run, new[] { observation });
    }

    private static object Observation(object game, int tick, TimeSpeed speed, string threat = null, object[] colonists = null, object[] letters = null)
    {
        object observation = New("AdvanceObservation", "Game", game, "Playing", true, "Tick", tick, "Speed", speed, "Threat", threat);
        IDictionary colonistsById = Field<IDictionary>(observation, "Colonists");
        foreach (object colonist in colonists ?? new object[0]) colonistsById[Field<string>(colonist, "Id")] = colonist;
        IDictionary lettersById = Field<IDictionary>(observation, "Letters");
        foreach (object letter in letters ?? new object[0]) lettersById[Field<int>(letter, "Id")] = letter;
        return observation;
    }

    private static object LowFood(object observation, string detail)
    {
        observation.GetType().GetField("LowFood").SetValue(observation, detail);
        return observation;
    }

    private static object Colonist(string id, bool downed = false, bool bleeding = false, int injuries = 0)
    {
        return New("ColonistState", "Id", id, "Name", id, "Downed", downed, "Bleeding", bleeding, "Injuries", injuries);
    }

    private static object Letter(int id, string label, bool threat)
    {
        return New("LetterState", "Id", id, "Label", label, "Threat", threat);
    }

    private static string[] Events(object run)
    {
        return Field<IEnumerable>(run, "Events").Cast<object>().Select(change => Field<string>(change, "Kind")).ToArray();
    }

    private static void CheckHistoryPaging()
    {
        // Message_5 was loaded from a save, so its frame is from the session that made it.
        var entries = new List<object> { HistoryEntry("Letter_1", 10), HistoryEntry("Message_5", 12, 5, 999999), HistoryEntry("Letter_2", 20), HistoryEntry("Message_6", 20, 6, 110) };
        object first = HistoryPage(entries, null, 3, "load-a", 200, 20);
        Check(HistoryIds(first, "Entries").SequenceEqual(new[] { "Message_5", "Letter_2", "Message_6" }), "without a cursor, the latest entries come oldest first: " + string.Join(",", HistoryIds(first, "Entries")));
        Check(!Field<bool>(first, "More") && !Field<bool>(first, "Reset"), "the first page covers everything there");

        // Letter_0, a quest's letter numbered early, arrives late; Letter_9 arrives at the cursor's
        // own tick while paused.
        entries.Add(HistoryEntry("Letter_0", 30));
        entries.Add(HistoryEntry("Message_7", 25, 7, 300));
        entries.Add(HistoryEntry("Message_8", 31, 8, 310));
        entries.Add(HistoryEntry("Letter_9", 20));
        object second = HistoryPage(entries, HistoryCursor(first), 2, "load-a", 400, 31);
        Check(HistoryIds(second, "Entries").SequenceEqual(new[] { "Letter_9", "Message_7" }) && Field<bool>(second, "More"), "the first new page, oldest first, with more to come: " + string.Join(",", HistoryIds(second, "Entries")));
        object third = HistoryPage(entries, HistoryCursor(second), 2, "load-a", 410, 31);
        Check(HistoryIds(third, "Entries").SequenceEqual(new[] { "Letter_0", "Message_8" }) && !Field<bool>(third, "More"), "the next page continues without gaps or repeats: " + string.Join(",", HistoryIds(third, "Entries")));
        object quiet = HistoryPage(entries, HistoryCursor(third), 2, "load-a", 420, 31);
        Check(HistoryIds(quiet, "Entries").Length == 0 && HistoryIds(quiet, "Repeated").Length == 0, "with nothing new, nothing is returned");

        // The game repeats Message_6 while it shows: same id, a later tick and frame.
        entries[3] = HistoryEntry("Message_6", 40, 6, 500);
        object repeat = HistoryPage(entries, HistoryCursor(quiet), 20, "load-a", 510, 40);
        Check(HistoryIds(repeat, "Entries").Length == 0 && HistoryIds(repeat, "Repeated").SequenceEqual(new[] { "Message_6" }), "a repeated message comes back as repeated, not as a new entry");
        object after = HistoryPage(entries, HistoryCursor(repeat), 20, "load-a", 520, 40);
        Check(HistoryIds(after, "Entries").Length == 0 && HistoryIds(after, "Repeated").Length == 0, "a repeat is reported once");

        // Paused at the cursor's tick, a repeat moves only the frame; a frame from another
        // session at that tick is not a repeat.
        entries[5] = HistoryEntry("Message_7", 40, 7, 530);
        entries[6] = HistoryEntry("Message_8", 40, 8, 999999);
        object paused = HistoryPage(entries, HistoryCursor(after), 20, "load-a", 540, 40);
        Check(HistoryIds(paused, "Repeated").SequenceEqual(new[] { "Message_7" }), "a repeat while paused shows by its frame, counting only this session's frames: " + string.Join(",", HistoryIds(paused, "Repeated")));

        object other = HistoryPage(entries, HistoryCursor(after), 2, "load-b", 600, 40);
        Check(Field<bool>(other, "Reset") && HistoryIds(other, "Entries").SequenceEqual(new[] { "Message_7", "Message_8" }), "a cursor from another load starts over with the latest entries");

        object loss = Activator.CreateInstance(mod.GetType("RiMCP.Read.HistoryLoss", true));
        MethodInfo record = loss.GetType().GetMethod("Record");
        record.Invoke(loss, new[] { HistoryEntry("Letter_1", 10) });
        record.Invoke(loss, new[] { HistoryEntry("Message_5", 12, 5, 999999) });
        Check(!Field<bool>(HistoryPage(entries, HistoryCursor(after), 20, "load-a", 700, 40, loss), "Incomplete"), "losing entries already read is no gap");
        record.Invoke(loss, new[] { HistoryEntry("Message_9", 41, 9, 600) });
        Check(Field<bool>(HistoryPage(entries, HistoryCursor(after), 20, "load-a", 700, 41, loss), "Incomplete"), "losing a message after the cursor is a gap, though entries read are still there");
        object late = Activator.CreateInstance(mod.GetType("RiMCP.Read.HistoryLoss", true));
        late.GetType().GetMethod("Record").Invoke(late, new[] { HistoryEntry("Letter_20", 45) });
        Check(Field<bool>(HistoryPage(entries, HistoryCursor(after), 20, "load-a", 700, 46, late), "Incomplete"), "losing a letter after the cursor is a gap");
        ExpectBridgeError(400, () => HistoryPage(entries, "not-a-cursor", 20, "load-a", 0, 0));
    }

    private static void CheckInteractionPages()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Func<FakeDialog, object> start = fake => runner.GetMethod("Start", Static).Invoke(null, new object[] { "answer_letter", "Test letter", FakeAdapter(fake), null, null });
        Action<object, int, string> answer = (interaction, page, option) => AnswerPage(interaction, page, option, null);

        var fake = new FakeDialog();
        fake.OnChoose = id => fake.Key = "second";
        object first = start(fake);
        int page1 = Field<int>(first, "Page");
        answer(first, page1, "1");
        int page2 = Field<int>(first, "Page");
        Check(page2 > page1 && Field<string>(first, "State") == "open" && fake.Chosen.SequenceEqual(new[] { "1" }), "answering moves the dialog on to a new page");
        ExpectCommandError(409, () => answer(first, page1, "1"));
        Check(fake.Chosen.Count == 1, "an answer for a page no longer showing chooses nothing");
        ExpectCommandError(400, () => answer(first, page2, "9"));

        fake.Options[0][2] = "Yes, now";
        ExpectCommandError(409, () => answer(first, page2, "1"));
        fake.Options[0][2] = "Yes";
        mod.GetType("RiMCP.Command.Interactions", true).GetMethod("Update", Static).Invoke(null, null);
        int page3 = Field<int>(first, "Page");
        Check(page3 > page2, "options that change, and change back, are new pages to read");
        fake.NotReady = "still counting down";
        ExpectCommandError(409, () => answer(first, page3, "1"));
        fake.NotReady = null;
        fake.Covered = true;
        ExpectCommandError(409, () => answer(first, page3, "1"));
        fake.Covered = false;
        var disabled = new FakeDialog();
        disabled.Options[1][3] = "Nobody can go.";
        object refused = start(disabled);
        ExpectCommandError(409, () => answer(refused, Field<int>(refused, "Page"), "2"));
        Check(fake.Chosen.Count == 1 && disabled.Chosen.Count == 0, "refused answers choose nothing");

        fake.OnChoose = id => fake.Open = false;
        answer(first, page3, "2");
        Check(Field<string>(first, "State") == "answered", "an answer that closes the dialog ends it");
        ExpectCommandError(409, () => answer(first, page3, "2"));

        var taken = new FakeDialog();
        object byPlayer = start(taken);
        taken.Key = "the player's next question";
        ExpectCommandError(409, () => answer(byPlayer, Field<int>(byPlayer, "Page"), "1"));
        Check(Field<string>(byPlayer, "State") == "answeredByPlayer" && taken.Chosen.Count == 0, "the player answering first ends the interaction");
        var closing = new FakeDialog();
        object closed = start(closing);
        closing.Open = false;
        runner.GetMethod("Update", Static).Invoke(null, null);
        Check(Field<string>(closed, "State") == "closed", "a dialog closed by the player ends the interaction");

        var cancelling = new FakeDialog();
        object cancel = start(cancelling);
        ExpectCommandError(409, () => Invoke("RiMCP.Command.Interactions", "Cancel", cancel, Field<int>(cancel, "Page")));
        cancelling.CanCancel = true;
        Invoke("RiMCP.Command.Interactions", "Cancel", cancel, Field<int>(cancel, "Page"));
        Check(Field<string>(cancel, "State") == "cancelled" && cancelling.Cancelled, "a dialog that allows it is cancelled as Escape does");
        object revoked = start(new FakeDialog());
        Type interactionType = mod.GetType("RiMCP.Command.Interaction", true);
        ParameterExpression each = Expression.Parameter(interactionType);
        Delegate all = Expression.Lambda(typeof(Func<,>).MakeGenericType(interactionType, typeof(bool)), Expression.Constant(true), each).Compile();
        runner.GetMethod("Revoke", Static).Invoke(null, new object[] { all, "Turned off." });
        Check(Field<string>(revoked, "State") == "revoked", "turning the tool off revokes its open dialogs");
        ExpectCommandError(409, () => answer(revoked, Field<int>(revoked, "Page"), "1"));
        int newest = Field<int>(start(new FakeDialog()), "Page");
        Check(newest > page3, "page numbers are never reused");
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    private static void CheckCountDialog()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        var fake = new FakeDialog();
        fake.Options = new List<string[]> { new[] { "ok", "0", "OK", null } };
        fake.OnChoose = id => fake.Open = false;
        object adapter = FakeAdapter(fake);
        int set = -1;
        adapter.GetType().GetField("Min").SetValue(adapter, 1);
        adapter.GetType().GetField("Max").SetValue(adapter, 75);
        adapter.GetType().GetField("SetValue").SetValue(adapter, (Action<int>)(value => set = value));
        object count = runner.GetMethod("Start", Static).Invoke(null, new object[] { "choose_pawn_action", "Pick up some", adapter, null, null });
        int page = Field<int>(count, "Page");
        ExpectCommandError(400, () => AnswerPage(count, page, "ok", null));
        ExpectCommandError(400, () => AnswerPage(count, page, "ok", 76));
        Check(set == -1 && fake.Chosen.Count == 0, "a missing or out-of-range count chooses nothing");
        AnswerPage(count, page, "ok", 30);
        Check(set == 30 && fake.Chosen.SequenceEqual(new[] { "ok" }) && Field<string>(count, "State") == "answered", "the count is set, then OK chosen");
        object plain = runner.GetMethod("Start", Static).Invoke(null, new object[] { "answer_letter", "A letter", FakeAdapter(new FakeDialog()), null, null });
        ExpectCommandError(400, () => AnswerPage(plain, Field<int>(plain, "Page"), "1", 3));
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    private static void CheckGameActionTables()
    {
        Type actions = mod.GetType("RiMCP.Command.GameActions", true);
        Type[] types;
        try
        {
            types = typeof(Pawn).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            // Types that need Unity modules this harness does not load are left out.
            types = e.Types.Where(type => type != null).ToArray();
        }
        List<string> providers = types.Where(type => typeof(FloatMenuOptionProvider).IsAssignableFrom(type) && !type.IsAbstract).Select(type => type.Name).ToList();
        List<string> classified = ((IDictionary)actions.GetField("Providers", Static).GetValue(null)).Keys.Cast<string>().ToList();
        Check(providers.Count > 40 && providers.All(classified.Contains), "unclassified providers: " + string.Join(", ", providers.Where(name => !classified.Contains(name)).ToArray()));
        Check(classified.All(providers.Contains), "the audit names providers the game lacks: " + string.Join(", ", classified.Where(name => !providers.Contains(name)).ToArray()));
        List<string> buttons = types.Where(type => typeof(Command).IsAssignableFrom(type) && !type.IsAbstract && !typeof(Designator).IsAssignableFrom(type) && type.IsPublic).Select(type => type.Name).ToList();
        List<string> kinds = ((IDictionary)actions.GetField("ButtonTypes", Static).GetValue(null)).Keys.Cast<string>().ToList();
        Check(buttons.All(kinds.Contains), "unclassified button types: " + string.Join(", ", buttons.Where(name => !kinds.Contains(name)).ToArray()));
    }

    private static void CheckActionOrigins()
    {
        Type actions = mod.GetType("RiMCP.Command.GameActions", true);
        MethodInfo forOption = actions.GetMethod("ForOption", Static);
        MethodInfo forButton = actions.GetMethod("ForButton", Static, null, new[] { typeof(Command) }, null);
        Func<object, string> modOf = origin => Field<string>(origin, "Mod");
        Func<object, string> unsupported = origin => Field<string>(origin, "Unsupported");
        Action fromHere = () => { };
        Action fromGame = Log.Clear;
        FloatMenuOptionProvider strip = (FloatMenuOptionProvider)Activator.CreateInstance(typeof(FloatMenuOptionProvider_Strip));
        FloatMenuOptionProvider trade = (FloatMenuOptionProvider)Activator.CreateInstance(typeof(FloatMenuOptionProvider_Trade));
        // Made without the constructor, which needs the game's own runtime.
        Func<Action, FloatMenuOption> option = action =>
        {
            FloatMenuOption made = (FloatMenuOption)FormatterServices.GetUninitializedObject(typeof(FloatMenuOption));
            made.action = action;
            return made;
        };
        object mine = forOption.Invoke(null, new object[] { strip, option(fromHere), null });
        Check(modOf(mine) != null && unsupported(mine) == null, "an option running a mod's code is mod content, even from a game provider");
        object game = forOption.Invoke(null, new object[] { trade, option(fromGame), null });
        Check(modOf(game) == null && unsupported(game) != null, "trading is the game's own and refused: " + unsupported(game));
        object button = forButton.Invoke(null, new object[] { new Command_Action { action = fromHere } });
        Check(modOf(button) != null, "a button running a mod's code is mod content");
        object designator = forButton.Invoke(null, new object[] { FormatterServices.GetUninitializedObject(typeof(Designator_Cancel)) });
        Check(modOf(designator) == null && unsupported(designator) != null, "designator buttons are refused, for designate");
        object pressed = forButton.Invoke(null, new object[] { new CustomPress { action = fromGame } });
        Check(modOf(pressed) != null, "a button whose own press handling is a mod's is mod content");
    }

    private sealed class CustomPress : Command_Action
    {
        public override void ProcessInput(UnityEngine.Event ev)
        {
        }
    }

    private static void CheckDialogTakeover()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Func<FakeDialog, object> start = fake => runner.GetMethod("Start", Static).Invoke(null, new object[] { "use_gizmo", "A box", FakeAdapter(fake), null, null });
        Action<object, int, string> answer = (interaction, page, option) => AnswerPage(interaction, page, option, null);

        var box = new FakeDialog();
        object taken = start(box);
        box.Activations++;
        ExpectCommandError(409, () => answer(taken, Field<int>(taken, "Page"), "1"));
        Check(Field<string>(taken, "State") == "answeredByPlayer" && box.Chosen.Count == 0, "a player's answer that leaves the box open is still the player's");

        var mine = new FakeDialog();
        object own = start(mine);
        answer(own, Field<int>(own, "Page"), "1");
        runner.GetMethod("Update", Static).Invoke(null, null);
        Check(Field<string>(own, "State") == "open", "the agent's own answer keeps the dialog the agent's");

        var changing = new FakeDialog();
        object dialog = start(changing);
        int first = Field<int>(dialog, "Page");
        changing.Options[1][2] = "No, never";
        runner.GetMethod("Update", Static).Invoke(null, null);
        int second = Field<int>(dialog, "Page");
        Check(second > first, "changed options make a new page");
        var described = (Dictionary<string, object>)runner.GetMethod("Describe", Static).Invoke(null, new[] { dialog });
        Check(((object[])described["options"]).Cast<Dictionary<string, object>>().Any(option => (string)option["text"] == "No, never"), "reading again shows the changed options");
        ExpectCommandError(409, () => answer(dialog, first, "2"));
        answer(dialog, second, "2");
        Check(changing.Chosen.SequenceEqual(new[] { "2" }), "the new page can be answered");
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    private static void CheckDialogPressRules()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Func<object> origin = () => Activator.CreateInstance(mod.GetType("RiMCP.Command.ActionOrigin", true));
        var fake = new FakeDialog();
        object dialog = runner.GetMethod("Start", Static).Invoke(null, new object[] { "answer_letter", "A letter", FakeAdapter(fake), null, null });
        string id = Field<string>(dialog, "Id");
        string body = "{\"page\":" + Field<int>(dialog, "Page") + ",\"option\":\"1\",\"requestId\":\"retry-1\"}";
        Func<object> send = () => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog", Request("/v1/interactions/" + id + "/answer", "POST", body), Route("interactionId", id));
        object first = send();
        Check((int)first.GetType().GetField("StatusCode").GetValue(first) == 200 && fake.Chosen.Count == 1, "the answer runs once");
        runner.GetMethod("Reset", Static).Invoke(null, null);
        object again = send();
        var json = Json.Deserialize<Dictionary<string, object>>((string)again.GetType().GetField("Body").GetValue(again));
        Check((int)again.GetType().GetField("StatusCode").GetValue(again) == 200 && !(bool)json["changed"] && fake.Chosen.Count == 1, "a retry gets its receipt after the dialog is forgotten, without answering again");

        Type runtime = mod.GetType("RiMCP.Bridge.BridgeRuntime", true);
        FieldInfo settingsField = runtime.GetField("settings", Static);
        object saved = settingsField.GetValue(null);
        object settings = Activator.CreateInstance(mod.GetType("RiMCP.Settings.RiMCPSettings", true));
        settings.GetType().GetField("AllowModActions").SetValue(settings, false);
        try
        {
            settingsField.SetValue(null, settings);
            object modded = origin();
            modded.GetType().GetField("Mod").SetValue(modded, "Some mod");
            var modFake = new FakeDialog();
            object modDialog = runner.GetMethod("Start", Static).Invoke(null, new object[] { "use_gizmo", "A mod's menu", FakeAdapter(modFake), null, modded });
            string modId = Field<string>(modDialog, "Id");
            string modBody = "{\"page\":" + Field<int>(modDialog, "Page") + ",\"option\":\"1\"}";
            ExpectCommandError(403, () => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog", Request("/v1/interactions/" + modId + "/answer", "POST", modBody), Route("interactionId", modId)));
            Check(modFake.Chosen.Count == 0, "a mod's dialog is not answered while mods' content is off");
        }
        finally
        {
            settingsField.SetValue(null, saved);
            runner.GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckLetterRevision()
    {
        Letter letter = (Letter)FormatterServices.GetUninitializedObject(typeof(StandardLetter));
        letter.ID = 7;
        Type choiceType = mod.GetType("RiMCP.Read.LetterChoice", true);
        IList choices = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(choiceType));
        choices.Add(Activator.CreateInstance(choiceType, 0, "1", "Accept", null));
        MethodInfo revision = mod.GetType("RiMCP.Read.LetterChoices", true).GetMethod("Revision", Static);
        string a = (string)revision.Invoke(null, new object[] { "session-1", letter, choices });
        string b = (string)revision.Invoke(null, new object[] { "session-2", letter, choices });
        Check(a != b, "the same letter and options in another loaded game have another revision");
        Check(a == (string)revision.Invoke(null, new object[] { "session-1", letter, choices }), "a revision is stable within one loaded game");
    }

    private static void CheckAuditedOrigins()
    {
        Type actions = mod.GetType("RiMCP.Command.GameActions", true);
        Func<string, string> button = type => (string)actions.GetMethod("ButtonOriginReason", Static).Invoke(null, new object[] { type });
        Func<string, string> option = type => (string)actions.GetMethod("OptionOriginReason", Static).Invoke(null, new object[] { type, null });
        Check(button("CompLaunchable") != null, "launching pods or shuttles goes on to the world map");
        Check(button("RoyalTitlePermitWorker_CallShuttle") != null, "royal permits go on to a target");
        Check(option("Faction") != null && option("PassingShip") != null, "comms calls run in the faction or ship called and open later; only a trade ship's is told apart by instance");
        Check(option("LordToil_BestowingCeremony_Wait") != null, "a bestowing ceremony opens the ritual window");
        Check(button("Command_Action") == null && option("Building_Door") == null, "ordinary code is not refused");

        object verbButton = forButton(new Command_VerbTarget { verb = new ModVerb() });
        Check(Field<string>(verbButton, "Mod") != null, "a mod's verb in a stock button is mod content");
    }

    private static void CheckHistoryWatch()
    {
        Type watcherType = mod.GetType("RiMCP.Read.HistoryWatcher", true);
        object watcher = Activator.CreateInstance(watcherType, true);
        object loss = Field<object>(watcher, "Loss");
        Archive archive = new Archive();
        Action<int> look = tick => watcherType.GetMethod("Look").Invoke(watcher, new object[] { archive, tick });
        Func<List<object>> entries = () => archive.ArchivablesListForReading.Select(each => Invoke("RiMCP.Read.HistoryEntry", "Of", each)).ToList();
        for (int i = 0; i < 200; i++) archive.Add(new FakeArchivable("Old_" + i, i));
        look(1000);
        string read = HistoryCursor(HistoryPage(entries(), null, 20, "load-a", 0, 1000, loss));

        archive.Add(new FakeArchivable("New_0", 1000));
        look(1000);
        object one = HistoryPage(entries(), read, 300, "load-a", 0, 1000, loss);
        Check(archive.ArchivablesListForReading.All(each => each.GetUniqueLoadID() != "Old_0") && Field<int>(loss, "Unseen") < 0 && !Field<bool>(one, "Incomplete"),
            "an arrival that culls an entry already read is seen go, and the entries left show nothing else went");
        Check(HistoryIds(one, "Entries").SequenceEqual(new[] { "New_0" }), "the arrival is read: " + string.Join(",", HistoryIds(one, "Entries")));

        // More arrivals between two looks than the tab keeps: the game culls every older entry, and
        // one of the new ones before the watch sees it.
        string caughtUp = HistoryCursor(one);
        for (int i = 1; i <= 201; i++) archive.Add(new FakeArchivable("New_" + i, 1001));
        look(1001);
        Check(archive.ArchivablesListForReading.Count == 200, "the game keeps only its limit");
        Check(Field<bool>(HistoryPage(entries(), caughtUp, 300, "load-a", 0, 1001, loss), "Incomplete"), "a reader caught up before the burst is told entries may be missing");
        FieldInfo unseen = loss.GetType().GetField("Unseen");
        object flagged = unseen.GetValue(loss);
        unseen.SetValue(loss, -1);
        Check(!Field<bool>(HistoryPage(entries(), caughtUp, 300, "load-a", 0, 1001, loss), "Incomplete"), "every entry the watch saw go had been read, so only the unseen one makes the gap");
        unseen.SetValue(loss, flagged);

        string after = HistoryCursor(HistoryPage(entries(), null, 20, "load-a", 0, 1001, loss));
        look(1001);
        Check(!Field<bool>(HistoryPage(entries(), after, 300, "load-a", 0, 1001, loss), "Incomplete"), "a reader caught up after the burst is not told again while nothing changes");
    }

    private sealed class FakeArchivable : IArchivable
    {
        private readonly string id;
        private readonly int tick;

        public FakeArchivable(string id, int tick)
        {
            this.id = id;
            this.tick = tick;
        }

        public UnityEngine.Texture ArchivedIcon => null;
        public UnityEngine.Color ArchivedIconColor => default(UnityEngine.Color);
        public string ArchivedLabel => id;
        public string ArchivedTooltip => id;
        public int CreatedTicksGame => tick;
        public bool CanCullArchivedNow => true;
        public LookTargets LookTargets => null;
        public void OpenArchived() { }
        public void ExposeData() { }
        public string GetUniqueLoadID() => id;
    }

    private static void CheckLateAnswer()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Type optionType = mod.GetType("RiMCP.Command.DialogOption", true);
        var fake = new FakeDialog();
        fake.Options.Add(new[] { "3", "2", "Later", null });
        object adapter = FakeAdapter(fake);
        // As in a node tree, an option's code is found by its place among the options showing now.
        FieldInfo callback = adapter.GetType().GetField("Callback");
        callback.SetValue(adapter, Typed(callback.FieldType, args => fake.Options[(int)optionType.GetField("Index").GetValue(args[0])] == null ? null : (Action)(() => { })));
        object dialog = runner.GetMethod("Start", Static).Invoke(null, new object[] { "answer_letter", "A letter", adapter, null, null });
        string id = Field<string>(dialog, "Id");
        string body = "{\"page\":" + Field<int>(dialog, "Page") + ",\"option\":\"3\"}";
        fake.Options.RemoveRange(1, 2);
        ExpectCommandError(409, () => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog", Request("/v1/interactions/" + id + "/answer", "POST", body), Route("interactionId", id)));
        Check(fake.Chosen.Count == 0, "nothing is chosen");
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    private static void CheckPressFailure()
    {
        Type targets = mod.GetType("RiMCP.Command.Targets", true);
        FieldInfo active = targets.GetField("Active", Static);
        FieldInfo cancel = targets.GetField("Cancel", Static);
        object savedActive = active.GetValue(null);
        object savedCancel = cancel.GetValue(null);
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        bool targeting = false;
        int cancels = 0;
        try
        {
            active.SetValue(null, (Func<bool>)(() => targeting));
            cancel.SetValue(null, (Action)(() => { targeting = false; cancels++; }));
            var fake = new FakeDialog();
            fake.OnChoose = option => { targeting = true; throw new InvalidOperationException("the option failed"); };
            object dialog = runner.GetMethod("Start", Static).Invoke(null, new object[] { "use_gizmo", "A box", FakeAdapter(fake), null, null });
            string id = Field<string>(dialog, "Id");
            Func<int, object> answer = page => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog",
                Request("/v1/interactions/" + id + "/answer", "POST", "{\"page\":" + page + ",\"option\":\"1\"}"), Route("interactionId", id));
            int first = Field<int>(dialog, "Page");
            bool failed = false;
            try
            {
                answer(first);
            }
            catch (InvalidOperationException)
            {
                failed = true;
            }
            Check(failed, "the option's failure reaches the caller");
            Check(!targeting && cancels == 1, "targeting the failed press started is cancelled");
            int settled = Field<int>(dialog, "Page");
            Check(settled > first && Field<string>(dialog, "State") == "open", "the dialog is settled on a new page, so the failed answer is not taken for the player's");

            targeting = true;
            ExpectCommandError(409, () => answer(settled));
            Check(fake.Chosen.Count == 1 && Field<int>(dialog, "Page") == settled && cancels == 1, "while the player targets, nothing runs and their targeting is left alone");
        }
        finally
        {
            active.SetValue(null, savedActive);
            cancel.SetValue(null, savedCancel);
            runner.GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckComposedAudit()
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo withAbility = mod.GetType("RiMCP.Command.GameActions", true).GetMethod("ForButton", Static, null, new[] { typeof(Command), typeof(Ability) }, null);
        foreach (Type part in new[] { typeof(CompAbilityEffect_StartRitual), typeof(CompAbilityEffect_StartAnimaLinking) })
        {
            Ability ability = (Ability)FormatterServices.GetUninitializedObject(typeof(Ability));
            ability.comps = new List<AbilityComp> { (AbilityComp)FormatterServices.GetUninitializedObject(part) };
            VerbTracker verbs = (VerbTracker)FormatterServices.GetUninitializedObject(typeof(VerbTracker));
            typeof(VerbTracker).GetField("verbs", Fields).SetValue(verbs, new List<Verb>());
            typeof(Ability).GetField("verbTracker", Fields).SetValue(ability, verbs);
            object ritual = withAbility.Invoke(null, new object[] { new Command_Action(), ability });
            Check(Field<string>(ritual, "Mod") == null && Field<string>(ritual, "Unsupported") != null, "a button whose ability has a part (" + part.Name + ") that opens the ritual window is refused");
        }

        CompSealable sealable = (CompSealable)FormatterServices.GetUninitializedObject(typeof(CompSealable));
        object seal = forButton(new Command_Action { action = (Action)Delegate.CreateDelegate(typeof(Action), sealable, "Seal") });
        Check(Field<string>(seal, "Mod") == null && Field<string>(seal, "Unsupported") != null, "an action button running a sealable's code, which asks for a target, is refused");
        CompAssignableToPawn_Bed bed = (CompAssignableToPawn_Bed)FormatterServices.GetUninitializedObject(typeof(CompAssignableToPawn_Bed));
        object assign = forButton(new Command_Action { action = (Action)Delegate.CreateDelegate(typeof(Action), bed, "PostExposeData") });
        Check(Field<string>(assign, "Mod") == null && Field<string>(assign, "Unsupported") != null, "an action button running a bed's owner code is refused by its base type's entry");

        Faction faction = (Faction)FormatterServices.GetUninitializedObject(typeof(Faction));
        FloatMenuOption call = (FloatMenuOption)FormatterServices.GetUninitializedObject(typeof(FloatMenuOption));
        call.action = (Action)Delegate.CreateDelegate(typeof(Action), faction, "RemoveAllRelations");
        object comms = Invoke("RiMCP.Command.GameActions", "ForOption", new FloatMenuOptionProvider_FromThing(), call, null);
        Check(Field<string>(comms, "Mod") == null && Field<string>(comms, "Unsupported") != null, "a thing's option running a faction's code, a comms call, is refused");

        Check(Field<string>(forButton(new Command_Action { action = Log.Clear }), "Unsupported") == null, "an ordinary game button is not refused");
    }

    private static object forButton(Command command)
    {
        try { return mod.GetType("RiMCP.Command.GameActions", true).GetMethod("ForButton", Static, null, new[] { typeof(Command) }, null).Invoke(null, new object[] { command }); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
    }

    private sealed class ModVerb : Verb_Shoot
    {
    }

    private sealed class FakeDialog
    {
        public int Activations;
        public object Key = "first";
        public bool Open = true;
        public bool CanCancel;
        public bool Cancelled;
        public bool Covered;
        public string NotReady;
        public List<string[]> Options = new List<string[]> { new[] { "1", "0", "Yes", null }, new[] { "2", "1", "No", null } };
        public List<string> Chosen = new List<string>();
        public Action<string> OnChoose = id => { };
    }

    // As Press.Execute answers: checked against the page, chosen, then settled even if it failed.
    private static object AnswerPage(object interaction, int page, string option, object value)
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        object[] args = { interaction, page, option, value, null, null };
        object chosen;
        try
        {
            chosen = runner.GetMethod("Prepare", Static).Invoke(null, args);
        }
        catch (TargetInvocationException e)
        {
            throw e.InnerException ?? e;
        }
        try
        {
            ((Action)args[5])();
        }
        finally
        {
            runner.GetMethod("Settle", Static).Invoke(null, new[] { interaction });
        }
        return chosen;
    }

    private static object FakeAdapter(FakeDialog fake)
    {
        Type adapterType = mod.GetType("RiMCP.Command.DialogAdapter", true);
        Type optionType = mod.GetType("RiMCP.Command.DialogOption", true);
        object adapter = Activator.CreateInstance(adapterType);
        Action<string, object> set = (name, value) => adapterType.GetField(name).SetValue(adapter, value);
        set("Kind", "dialog");
        set("IsOpen", (Func<bool>)(() => fake.Open));
        set("PageKey", (Func<object>)(() => fake.Key));
        set("Title", (Func<string>)(() => null));
        set("Question", (Func<string>)(() => "Do you agree?"));
        set("CanCancel", (Func<bool>)(() => fake.CanCancel));
        set("Cancel", (Action)(() => { fake.Cancelled = true; fake.Open = false; }));
        set("Covered", (Func<bool>)(() => fake.Covered));
        set("Options", Typed(adapterType.GetField("Options").FieldType, args =>
        {
            IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(optionType));
            foreach (string[] option in fake.Options) list.Add(Activator.CreateInstance(optionType, option[0], int.Parse(option[1]), option[2], option[3]));
            return list;
        }));
        set("NotReady", Typed(adapterType.GetField("NotReady").FieldType, args => fake.NotReady));
        set("Activations", (Func<int>)(() => fake.Activations));
        set("Choose", Typed(adapterType.GetField("Choose").FieldType, args =>
        {
            string id = (string)optionType.GetField("Id").GetValue(args[0]);
            fake.Activations++;
            fake.Chosen.Add(id);
            fake.OnChoose(id);
            return null;
        }));
        return adapter;
    }

    // A delegate of a type naming the mod's internal types, calling body with its arguments.
    private static Delegate Typed(Type delegateType, Func<object[], object> body)
    {
        MethodInfo invoke = delegateType.GetMethod("Invoke");
        ParameterExpression[] parameters = invoke.GetParameters().Select(parameter => Expression.Parameter(parameter.ParameterType)).ToArray();
        Expression call = Expression.Invoke(Expression.Constant(body), Expression.NewArrayInit(typeof(object), parameters.Select(parameter => (Expression)Expression.Convert(parameter, typeof(object)))));
        Expression result = invoke.ReturnType == typeof(void) ? call : Expression.Convert(call, invoke.ReturnType);
        return Expression.Lambda(delegateType, result, parameters).Compile();
    }

    private static object HistoryEntry(string loadId, int tick, int messageId = -1, int frame = 0)
    {
        return Activator.CreateInstance(mod.GetType("RiMCP.Read.HistoryEntry", true), new object[] { null, loadId, tick, messageId, frame });
    }

    private static object HistoryPage(IEnumerable entries, string since, int limit, string loadId, int frame, int tick, object loss = null)
    {
        IList typed = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(mod.GetType("RiMCP.Read.HistoryEntry", true)));
        foreach (object entry in entries) typed.Add(entry);
        return Invoke("RiMCP.Read.EventHistory", "Page", typed, since, limit, loadId, frame, tick, loss);
    }

    private static string[] HistoryIds(object page, string field)
    {
        return Field<IEnumerable>(page, field).Cast<object>().Select(entry => Field<string>(entry, "LoadId")).ToArray();
    }

    private static string HistoryCursor(object page)
    {
        object next = Field<object>(page, "Next");
        return (string)next.GetType().GetMethod("Encode").Invoke(next, null);
    }

    private static object New(string type, params object[] fields)
    {
        object value = Activator.CreateInstance(mod.GetType("RiMCP.Command." + type, true), true);
        for (int i = 0; i < fields.Length; i += 2) value.GetType().GetField((string)fields[i]).SetValue(value, fields[i + 1]);
        return value;
    }

    private static T Field<T>(object value, string name)
    {
        return (T)value.GetType().GetField(name).GetValue(value);
    }

    private static void CheckObserverFailure()
    {
        Type runner = mod.GetType("RiMCP.Command.AdvanceRunner", true);
        Type observationType = mod.GetType("RiMCP.Command.AdvanceObservation", true);
        FieldInfo observer = runner.GetField("Observer", Static);
        FieldInfo latest = runner.GetField("latest", Static);
        object original = observer.GetValue(null);
        object run = AdvanceRun(null, Observation(null, 100, TimeSpeed.Superfast));
        observer.SetValue(null, Expression.Lambda(typeof(Func<>).MakeGenericType(observationType),
            Expression.Throw(Expression.New(typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) }), Expression.Constant("probe")), observationType)).Compile());
        latest.SetValue(null, run);
        try
        {
            runner.GetMethod("Update", Static).Invoke(null, null);
            Check(Field<string>(run, "Status") == "interrupted" && Field<string>(run, "EndReason").StartsWith("error: InvalidOperationException: probe"), "a failed observation must end the run with the error");
            Check((bool)run.GetType().GetProperty("PausesGameAtEnd").GetValue(run), "a failed run must pause the game it was running");
            Check(Field<System.Threading.ManualResetEventSlim>(run, "Ended").IsSet, "waiting requests must be released");
        }
        finally
        {
            observer.SetValue(null, original);
            latest.SetValue(null, null);
        }

        object game = new object();
        object paused = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast));
        Step(paused, Observation(game, 150, TimeSpeed.Paused));
        Check(!(bool)paused.GetType().GetProperty("PausesGameAtEnd").GetValue(paused), "a pause by someone else must not trigger another pause");
    }

    private static void CheckLoadGuard()
    {
        Type context = mod.GetType("RiMCP.Bridge.GameContext", true);
        Func<string> loadId = () => (string)context.GetProperty("LoadId", Static).GetValue(null);
        MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
        Func<string, object> put = body => handle.Invoke(null, new[] { Request("/v1/time/speed", "PUT", body) });
        Func<object, string> bodyOf = response => (string)response.GetType().GetField("Body").GetValue(response);
        try
        {
            Check(loadId() == null, "no game means no load id");
            Current.Game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
            string first = loadId();
            Check(first != null && loadId() == first, "a load id must stay the same while the game stays loaded");
            Current.Game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
            string second = loadId();
            Check(second != null && second != first, "another load must get a new id");

            object stale = put("{\"speed\":\"Paused\",\"expectedLoadId\":\"" + first + "\"}");
            Check((int)stale.GetType().GetField("StatusCode").GetValue(stale) == 409 && bodyOf(stale).Contains("Another save was loaded"), "a command planned for an earlier load must be refused: " + bodyOf(stale));
            // The matching id passes the guard and reaches the handler, which needs a playing game.
            Check(!bodyOf(put("{\"speed\":\"Paused\",\"expectedLoadId\":\"" + second + "\"}")).Contains("Another save was loaded"), "the current load id must pass the guard");
            Check(!bodyOf(put("{\"speed\":\"Paused\"}")).Contains("Another save was loaded"), "the guard is optional");
        }
        finally
        {
            Current.Game = null;
        }
    }

    private static string BodyOf(object response)
    {
        return (string)response.GetType().GetField("Body").GetValue(response);
    }

    // The in-game chat: tools and routes, the log's order and cap, and a read that waits off the
    // main thread for the player. No game is loaded, as at the main menu.
    private static void CheckChat()
    {
        Type log = mod.GetType("RiMCP.Chat.ChatLog", true);
        const string Service = "RiMCP.Chat.ChatService";
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        var expected = new[]
        {
            new[] { "send_message", "send-message", "POST", "ChatService.SendMessage" },
            new[] { "get_chat", "chat", "GET", "ChatService.GetChat" }
        };
        foreach (string[] row in expected)
        {
            object spec = Tool(row[0]);
            Check(Field<string>(spec, "HandlerId") == row[1] && Field<string>(spec, "Group") == "observe" && Field<string>(spec, "Method") == row[2] && Field<string>(spec, "PathTemplate") == "/v1/chat/messages",
                row[0] + " is on the chat route in observe, so it needs no dev mode or test setting");
            Delegate handler = handlers[row[1]] as Delegate;
            Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == row[3], row[0] + " must be handled by " + row[3]);
        }
        object send = Tool("send_message");
        Check(Field<string[]>(send, "BodyKeys").SequenceEqual(new[] { "text", "letter" }), "send_message sends text and letter in the body, with no load guard");
        Check(((string[])Field<Dictionary<string, object>>(send, "InputSchema")["required"]).SequenceEqual(new[] { "text" }), "text is the one required field");
        Check((bool)Field<Dictionary<string, object>>(send, "Annotations")["readOnlyHint"] == false, "send_message is a command");
        Check((bool)Field<Dictionary<string, object>>(Tool("get_chat"), "Annotations")["readOnlyHint"], "get_chat is a read");
        Dictionary<string, object> wait = (Dictionary<string, object>)ToolProperties(Tool("get_chat"))["waitSeconds"];
        Check((int)wait["minimum"] == 0 && (int)wait["maximum"] == 50, "waitSeconds runs from 0 to 50");

        MethodInfo reset = log.GetMethod("Reset", BindingFlags.Static | BindingFlags.NonPublic);
        reset.Invoke(null, null);
        try
        {
            Func<string, string, object> add = (from, text) => log.GetMethod("Add", Static).Invoke(null, new object[] { from, text, null });
            Func<object, int> idOf = entry => Field<int>(entry, "Id");
            Func<string, Dictionary<string, object>> read = path => Data(Json.Deserialize<Dictionary<string, object>>(BodyOf(Invoke(Service, "GetChat", Request(path), Route()))));
            Check(idOf(add("assistant", "one")) == 1 && idOf(add("player", "two")) == 2, "ids count up from 1");

            // Without a game: the entry is kept, nothing is shown, and there is no tick.
            object reply = Invoke(Service, "SendMessage", Request("/v1/chat/messages", "POST", "{\"text\":\"  hello\\nworld  \"}"), Route());
            Dictionary<string, object> sent = Data(Json.Deserialize<Dictionary<string, object>>(BodyOf(reply)));
            Check((int)sent["id"] == 3, "send_message returns the entry id: " + BodyOf(reply));
            ExpectCommandError(400, () => Invoke(Service, "SendMessage", Request("/v1/chat/messages", "POST", "{\"text\":\"   \"}"), Route()));
            ExpectCommandError(400, () => Invoke(Service, "SendMessage", Request("/v1/chat/messages", "POST", "{}"), Route()));
            ExpectCommandError(400, () => Invoke(Service, "SendMessage", Request("/v1/chat/messages", "POST", "{\"text\":\"" + new string('x', 4001) + "\"}"), Route()));
            Check(idOf(add("assistant", "after the refusals")) == 4, "a refused message takes no id");

            Dictionary<string, object> all = read("/v1/chat/messages");
            var messages = ((IEnumerable)all["messages"]).Cast<Dictionary<string, object>>().ToList();
            Check(messages.Count == 4 && (int)all["lastId"] == 4, "the whole chat is returned from after=0");
            Check((string)messages[2]["text"] == "hello\nworld" && (string)messages[2]["from"] == "assistant" && !messages[2].ContainsKey("tick"), "a message keeps its text whole, trimmed, and has no tick without a game");
            Check(Regex.IsMatch((string)messages[2]["at"], @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$"), "at is a UTC ISO time: " + messages[2]["at"]);
            string logId = (string)all["logId"];
            Check(Regex.IsMatch(logId, "^[0-9a-f]{32}$") && !(bool)all["reset"], "get_chat names the log and does not reset a fresh cursor: " + logId);
            Dictionary<string, object> later = read("/v1/chat/messages?after=3");
            Check((string)later["logId"] == logId && !(bool)later["reset"], "the log id is stable and after=lastId is not a reset");
            Dictionary<string, object> stale = read("/v1/chat/messages?after=99");
            Check((bool)stale["reset"] && ((IEnumerable)stale["messages"]).Cast<object>().Count() == 4 && (int)stale["lastId"] == 4 && (string)stale["logId"] == logId, "a cursor past lastId returns the whole log with reset");
            Check(Field<object>(Invoke(Service, "GetChat", Request("/v1/chat/messages?after=99&waitSeconds=5"), Route()), "Deferred") == null, "a stale cursor does not wait");
            string chatDescription = Field<string>(Tool("get_chat"), "Description");
            Check(chatDescription.Contains("logId") && chatDescription.Contains("reset"), "the manifest describes logId and reset");
            HashSet<string> busy = (HashSet<string>)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("AnswerWhileBusy", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            Check(busy.Contains("chat") && !busy.Contains("send-message"), "get_chat answers while the game loads or saves; send_message stays gated");
            Check(((IEnumerable)later["messages"]).Cast<object>().Count() == 1 && (int)later["lastId"] == 4, "only entries after the id are returned");
            ExpectBridgeError(400, () => Invoke(Service, "GetChat", Request("/v1/chat/messages?waitSeconds=51"), Route()));
            ExpectBridgeError(400, () => Invoke(Service, "GetChat", Request("/v1/chat/messages?after=-1"), Route()));

            // A wait ends at once for a player entry already there, and otherwise waits for one.
            Check(Field<object>(Invoke(Service, "GetChat", Request("/v1/chat/messages?after=0&waitSeconds=5"), Route()), "Deferred") == null, "a player entry after the id answers at once");
            object waiting = Invoke(Service, "GetChat", Request("/v1/chat/messages?after=4&waitSeconds=5"), Route());
            object deferred = Field<object>(waiting, "Deferred");
            Check(deferred != null && Field<double>(deferred, "Seconds") == 5, "with no player entry after the id the reply is deferred");
            var done = Field<System.Threading.ManualResetEventSlim>(deferred, "Done");
            Check(!done.IsSet, "an assistant entry does not end the wait");
            add("assistant", "still no player");
            Check(!done.IsSet, "a later assistant entry does not end it either");
            add("player", "here I am");
            Check(done.IsSet, "a player entry ends the wait");
            object finished = Field<Delegate>(deferred, "Reply").DynamicInvoke();
            Dictionary<string, object> woke = Data(Json.Deserialize<Dictionary<string, object>>(BodyOf(finished)));
            Check(((IEnumerable)woke["messages"]).Cast<Dictionary<string, object>>().Select(m => (string)m["text"]).SequenceEqual(new[] { "still no player", "here I am" }), "the rebuilt reply holds what arrived while waiting");

            // The window's thinking state: a plain read does not take a message, a waiting read does,
            // and an assistant answer ends it.
            MethodInfo pendingId = log.GetMethod("PendingPlayerId", Static);
            MethodInfo isDelivered = log.GetMethod("IsDelivered", Static);
            Func<int, bool> deliveredFor = id => (bool)isDelivered.Invoke(null, new object[] { id, null });
            int asked = idOf(add("player", "are you there?"));
            Check((int)pendingId.Invoke(null, null) == asked, "the player's last unanswered entry is pending");
            read("/v1/chat/messages?after=0");
            Check(!deliveredFor(asked), "a read without a wait does not mark the entry as taken");
            Check(Field<object>(Invoke(Service, "GetChat", Request("/v1/chat/messages?after=" + (asked - 1) + "&waitSeconds=5"), Route()), "Deferred") == null && deliveredFor(asked), "a waiting read that hands the entry over marks it taken");
            add("assistant", "yes");
            Check((int)pendingId.Invoke(null, null) == 0, "an assistant entry after it ends the pending state");

            // The log keeps the newest few hundred, and ids keep counting.
            for (int i = 0; i < 350; i++) add("assistant", "filler " + i);
            Dictionary<string, object> capped = read("/v1/chat/messages");
            var kept = ((IEnumerable)capped["messages"]).Cast<Dictionary<string, object>>().ToList();
            Check(kept.Count == 300 && (int)kept[299]["id"] == (int)capped["lastId"] && (int)kept[0]["id"] == (int)capped["lastId"] - 299, "the log keeps the newest 300 entries by id");
        }
        finally
        {
            reset.Invoke(null, null);
        }
    }

    private static string[] AllGroups()
    {
        return (string[])mod.GetType("RiMCP.Shared.ToolGroups", true).GetField("All").GetValue(null);
    }

    private static void SetAccess(string preset, string[] groups)
    {
        mod.GetType("RiMCP.Bridge.BridgeRuntime", true).GetMethod("ApplyAccess", Static, null, new[] { typeof(string), typeof(IEnumerable<string>) }, null).Invoke(null, new object[] { preset, groups });
    }

    private static int AccessRevision()
    {
        object access = mod.GetType("RiMCP.Bridge.BridgeRuntime", true).GetProperty("Access", Static).GetValue(null);
        return Field<int>(access, "Revision");
    }

    // Operations: a step factory for tests, built as the internal Func<Operation, IEnumerable<string>>.
    private static Delegate Steps(Func<object, IEnumerable<string>> body)
    {
        Type operation = mod.GetType("RiMCP.Command.Operation", true);
        ParameterExpression parameter = Expression.Parameter(operation, "operation");
        Expression call = Expression.Invoke(Expression.Constant(body), Expression.Convert(parameter, typeof(object)));
        return Expression.Lambda(typeof(Func<,>).MakeGenericType(operation, typeof(IEnumerable<string>)), call, parameter).Compile();
    }

    private static Type Runner()
    {
        return mod.GetType("RiMCP.Command.OperationRunner", true);
    }

    private static object StartOperation(string tool, string group, string requestId, string fingerprint, Func<object, IEnumerable<string>> body)
    {
        try { return Runner().GetMethod("Start", Static).Invoke(null, new object[] { tool, group, requestId, fingerprint, Steps(body) }); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
    }

    private static void RunnerUpdate()
    {
        Runner().GetMethod("Update", Static).Invoke(null, null);
    }

    private static object OperationById(string id)
    {
        return Runner().GetMethod("Find", Static).Invoke(null, new object[] { id });
    }

    private static string OperationState(object operation)
    {
        return Field<string>(operation, "State");
    }

    private static string OperationId(object operation)
    {
        return Field<string>(operation, "Id");
    }

    private static void SetOperationField(object operation, string name, object value)
    {
        operation.GetType().GetField(name).SetValue(operation, value);
    }

    private static IEnumerable<string> TwoSteps(List<string> log)
    {
        log.Add("a");
        yield return "a";
        log.Add("b");
        yield return "b";
    }

    private static IEnumerable<string> Finish()
    {
        yield break;
    }

    private static void CheckOperationRunner()
    {
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            List<string> log = new List<string>();
            object first = StartOperation("save_game", "gameSetup", null, null, _ => TwoSteps(log));
            Check(OperationState(first) == "queued" && log.Count == 0, "starting queues the operation; its steps run on later frames");
            ExpectCommandError(409, () => StartOperation("load_game", "gameSetup", null, null, _ => Finish()));
            RunnerUpdate();
            Check(OperationState(first) == "running" && Field<string>(first, "Step") == "a", "each frame runs one step");
            RunnerUpdate();
            RunnerUpdate();
            Check(OperationState(first) == "succeeded" && log.SequenceEqual(new[] { "a", "b" }) && (bool)first.GetType().GetProperty("Done").GetValue(first), "the operation succeeds after its last step");

            // A step can end the operation with another outcome.
            Type ended = mod.GetType("RiMCP.Command.OperationEnded", true);
            object failing = StartOperation("save_game", "gameSetup", null, null, _ => Throws((Exception)Activator.CreateInstance(ended, "unverified", "log hidden")));
            RunnerUpdate();
            Check(OperationState(failing) == "unverified" && Field<string>(failing, "Message") == "log hidden", "a step's OperationEnded sets the outcome");

            // Cancelled before it starts, it never runs; cancelling a finished one changes nothing.
            log.Clear();
            object queued = StartOperation("save_game", "gameSetup", null, null, _ => TwoSteps(log));
            MethodInfo cancel = Runner().GetMethod("Cancel", Static);
            Check((bool)cancel.Invoke(null, new object[] { queued, "stop" }) && OperationState(queued) == "cancelled" && log.Count == 0, "a queued operation cancels at once");
            Check(!(bool)cancel.Invoke(null, new object[] { first, "stop" }), "cancelling a finished operation reports that it had finished");

            // A native step cannot be interrupted: cancellation waits for it, then stops before the next.
            log.Clear();
            object native = StartOperation("leave_game", "gameSetup", null, null, operation => NativeThenMore(operation, log));
            RunnerUpdate();
            Check(Field<bool>(native, "InNativeStep"), "the operation is in its native step");
            cancel.Invoke(null, new object[] { native, "stop" });
            RunnerUpdate();
            Check(OperationState(native) == "running" && log.Contains("native done"), "the native step finishes despite the cancellation");
            RunnerUpdate();
            Check(OperationState(native) == "cancelled" && !log.Contains("after"), "the operation stops at the next step boundary");

            // Revocation affects only its group; a queued operation never starts.
            object observe = StartOperation("find_starting_sites", "observe", null, null, _ => TwoSteps(new List<string>()));
            MethodInfo revoke = Runner().GetMethod("Revoke", Static);
            revoke.Invoke(null, new object[] { "gameSetup", "access off" });
            Check(OperationState(observe) == "queued", "revoking Game setup leaves other groups' operations alone");
            revoke.Invoke(null, new object[] { "observe", "access off" });
            Check(OperationState(observe) == "revoked" && Field<string>(observe, "Message") == "access off", "a queued operation of the revoked group never starts");

            // Only finished operations are evicted, oldest first, past the limit.
            Runner().GetMethod("Reset", Static).Invoke(null, null);
            int max = (int)Runner().GetField("MaxCompleted", Static).GetValue(null);
            List<string> ids = new List<string>();
            for (int i = 0; i < max + 8; i++)
            {
                object operation = StartOperation("save_game", "gameSetup", null, null, _ => Finish());
                ids.Add(OperationId(operation));
                RunnerUpdate();
            }
            Check(ids.Take(8).All(id => OperationById(id) == null) && ids.Skip(8).All(id => OperationById(id) != null), "the last " + max + " finished operations are kept");
        }
        finally
        {
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static IEnumerable<string> Throws(Exception exception)
    {
        throw exception;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    // A native step that is the operation's last: nothing runs after it.
    private static IEnumerable<string> NativeLast(object operation, Func<bool> released)
    {
        SetOperationField(operation, "InNativeStep", true);
        while (!released())
        {
            yield return "native";
        }
        SetOperationField(operation, "InNativeStep", false);
    }

    private static IEnumerable<string> HoldUntil(object operation, Func<bool> released)
    {
        operation.GetType().GetField("ProtectsGame", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(operation, true);
        while (!released())
        {
            yield return "holding";
        }
    }

    private static void CheckStopAtLastNativeStep()
    {
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            bool released = false;
            object leaving = StartOperation("leave_game", "gameSetup", null, null, operation => NativeLast(operation, () => released));
            RunnerUpdate();
            Runner().GetMethod("Cancel", Static).Invoke(null, new object[] { leaving, "Cancelled with cancel_operation." });
            Check(OperationState(leaving) == "running", "a native step finishes before a cancellation");
            released = true;
            RunnerUpdate();
            Check(OperationState(leaving) == "cancelled" && Field<string>(leaving, "Message").Contains("already finished"), "a cancellation waiting on the last native step is reported, with what stands: " + OperationState(leaving) + ", " + Field<string>(leaving, "Message"));

            bool loaded = false;
            object loading = StartOperation("load_game", "gameSetup", null, null, operation => NativeLast(operation, () => loaded));
            RunnerUpdate();
            Runner().GetMethod("Revoke", Static).Invoke(null, new object[] { "gameSetup", "Game setup access was turned off." });
            loaded = true;
            RunnerUpdate();
            Check(OperationState(loading) == "revoked" && Field<string>(loading, "Message").Contains("already finished"), "a revocation waiting on the last native step is reported too: " + OperationState(loading));
        }
        finally
        {
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckOperationStopsFollowAccess()
    {
        Type runtime = mod.GetType("RiMCP.Bridge.BridgeRuntime", true);
        MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
        Func<object, int> status = response => (int)response.GetType().GetField("StatusCode").GetValue(response);
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            SetAccess("full", AllGroups());
            List<string> log = new List<string>();
            object search = StartOperation("find_starting_sites", "observe", null, null, _ => TwoSteps(log));
            runtime.GetMethod("Disable", Static).Invoke(null, null);
            Check(OperationState(search) == "revoked" && log.Count == 0, "turning agents off stops an Observe operation too, before it runs");
            SetAccess("full", AllGroups());

            MethodInfo apply = runtime.GetMethod("ApplyAccess", Static, null, new[] { typeof(string), typeof(IEnumerable<string>), typeof(IEnumerable<string>), typeof(IEnumerable<string>) }, null);
            apply.Invoke(null, new object[] { "custom", AllGroups().Where(group => group != "gameSetup").ToArray(), new[] { "save_game" }, new string[0] });
            object saving = StartOperation("save_game", "gameSetup", null, null, _ => TwoSteps(log));
            object stopped = handle.Invoke(null, new[] { Request("/v1/operations/" + OperationId(saving) + "/cancel", "POST", "{}") });
            Check(status(stopped) == 200 && OperationState(saving) == "cancelled", "a tool turned on by itself can be stopped, though its group is off");
            object loading = StartOperation("load_game", "gameSetup", null, null, _ => TwoSteps(log));
            object refused = handle.Invoke(null, new[] { Request("/v1/operations/" + OperationId(loading) + "/cancel", "POST", "{}") });
            Check(status(refused) == 403, "stopping a tool that is off is refused");
        }
        finally
        {
            Runner().GetMethod("Reset", Static).Invoke(null, null);
            SetAccess("full", AllGroups());
        }
    }

    private static void CheckHeldGameAndRetries()
    {
        MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
        Func<object, int> status = response => (int)response.GetType().GetField("StatusCode").GetValue(response);
        Func<object, string> body = response => (string)response.GetType().GetField("Body").GetValue(response);
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            SetAccess("full", AllGroups());
            bool released = false;
            object holding = StartOperation("load_game", "gameSetup", "held-1", "fp", operation => HoldUntil(operation, () => released));
            RunnerUpdate();
            object change = handle.Invoke(null, new[] { Request("/v1/time/speed", "PUT", "{\"speed\":\"Normal\"}") });
            Check(status(change) == 409 && body(change).Contains("held unchanged"), "changes wait while the game is held for a replacement: " + body(change));
            Check(status(handle.Invoke(null, new[] { Request("/v1/research", "GET", null) })) == 200, "reads still answer");
            object stop = handle.Invoke(null, new[] { Request("/v1/operations/" + OperationId(holding) + "/cancel", "POST", "{}") });
            object again = handle.Invoke(null, new[] { Request("/v1/session/load", "POST", "{\"name\":\"x\",\"requestId\":\"held-1\"}") });
            Check(!body(again).Contains("held unchanged"), "a retry of the holding operation is not refused by the hold: " + body(again));
            Check(status(stop) == 200, "the held operation can still be stopped");
            released = true;
            RunnerUpdate();

            // The operation is recorded for its requestId; a retry naming the earlier load gets past
            // the load guard to the operation registry.
            object retry = handle.Invoke(null, new[] { Request("/v1/session/load", "POST", "{\"name\":\"x\",\"expectedLoadId\":\"an-earlier-load\",\"requestId\":\"held-1\"}") });
            Check(!body(retry).Contains("expected load"), "a retry is not refused by the load guard: " + body(retry));
            object fresh = handle.Invoke(null, new[] { Request("/v1/session/load", "POST", "{\"name\":\"x\",\"expectedLoadId\":\"an-earlier-load\",\"requestId\":\"new-1\"}") });
            Check(status(fresh) == 409 && body(fresh).Contains("expected load"), "a new request naming an earlier load still is");
        }
        finally
        {
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static IEnumerable<string> NativeThenMore(object operation, List<string> log)
    {
        SetOperationField(operation, "InNativeStep", true);
        yield return "native";
        SetOperationField(operation, "InNativeStep", false);
        log.Add("native done");
        yield return "native done";
        log.Add("after");
        yield return "after";
    }

    private static void CheckOperationRetries()
    {
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        MethodInfo recall = Runner().GetMethod("Recall", Static);
        Func<string, string, string, object[]> remember = (tool, requestId, fingerprint) =>
        {
            object[] args = { tool, requestId, fingerprint, null };
            try { return new[] { recall.Invoke(null, args), args[3] }; }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        };
        try
        {
            object op = StartOperation("load_game", "gameSetup", "r1", "fp1", _ => Finish());
            object[] again = remember("load_game", "r1", "fp1");
            Check(again[0] != null && ReferenceEquals(again[1], op), "a repeated requestId recalls its operation");
            ExpectCommandError(409, () => remember("load_game", "r1", "fp2"));
            ExpectCommandError(409, () => remember("save_game", "r1", "fp1"));
            Check(remember("load_game", "r2", "fp1")[0] == null, "a new requestId is not recalled");
            RunnerUpdate();

            // Once the detailed record is evicted, the compact record still answers, without the operation.
            int max = (int)Runner().GetField("MaxCompleted", Static).GetValue(null);
            for (int i = 0; i < max; i++)
            {
                StartOperation("save_game", "gameSetup", "churn" + i, "fp", _ => Finish());
                RunnerUpdate();
            }
            object[] expired = remember("load_game", "r1", "fp1");
            Check(expired[0] != null && expired[1] == null && Field<string>(expired[0], "Outcome").StartsWith("succeeded"), "an evicted operation's requestId gets its outcome, not a new run");

            // Past the request records' limit, the oldest request is no longer recognised.
            int records = (int)Runner().GetField("MaxRequestRecords", Static).GetValue(null);
            for (int i = max; i < records; i++)
            {
                StartOperation("save_game", "gameSetup", "churn" + i, "fp", _ => Finish());
                RunnerUpdate();
            }
            Check(remember("load_game", "r1", "fp1")[0] == null && remember("save_game", "churn" + (records - 1), "fp")[0] != null, "the last " + records + " requests are recognised, and no more");
        }
        finally
        {
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckSiteFilters()
    {
        Type criteriaType = mod.GetType("RiMCP.Command.SiteCriteria", true);
        Type factsType = mod.GetType("RiMCP.Command.SiteFacts", true);
        Type search = mod.GetType("RiMCP.Command.SiteSearch", true);
        Func<object, string, object, object> set = (target, name, value) => { target.GetType().GetField(name).SetValue(target, value); return target; };
        Func<object> criteria = () => Activator.CreateInstance(criteriaType, true);
        Func<object> tile = () =>
        {
            object facts = Activator.CreateInstance(factsType, true);
            set(facts, "Biome", "TemperateForest");
            set(facts, "Hilliness", "SmallHills");
            set(facts, "Temperature", 14f);
            set(facts, "Rainfall", 1200f);
            set(facts, "River", true);
            return facts;
        };
        Func<object, object, bool> passes = (c, f) => (bool)search.GetMethod("PassesCheap", Static).Invoke(null, new[] { c, f });
        Func<object, float, int, double> score = (c, temperature, days) => (double)search.GetMethod("Score", Static).Invoke(null, new object[] { c, temperature, days });

        Check(passes(criteria(), tile()), "no filters accept any land tile");
        Check(!passes(criteria(), set(tile(), "WaterCovered", true)), "water is never a starting site");
        Check(passes(set(criteria(), "Biomes", new HashSet<string> { "TemperateForest", "BorealForest" }), tile()), "a listed biome passes");
        Check(!passes(set(criteria(), "Biomes", new HashSet<string> { "Desert" }), tile()), "an unlisted biome fails");
        Check(!passes(set(criteria(), "Hilliness", new HashSet<string> { "Flat" }), tile()), "hilliness filters");
        Check(passes(set(set(criteria(), "MinTemperature", (float?)14f), "MaxTemperature", (float?)14f), tile()), "temperature bounds include their ends");
        Check(!passes(set(criteria(), "MinTemperature", (float?)15f), tile()) && !passes(set(criteria(), "MaxRainfall", (float?)1000f), tile()), "temperature and rainfall bounds filter");
        Check(passes(set(criteria(), "River", (bool?)true), tile()) && !passes(set(criteria(), "River", (bool?)false), tile()) && !passes(set(criteria(), "Road", (bool?)true), tile()), "river and road can be wanted or refused");

        object any = criteria();
        Check(score(any, 30f, 60) > score(any, 20f, 55), "a longer growing period comes first");
        Check(score(any, 20f, 40) > score(any, 5f, 40), "with no temperature asked for, nearer 20 C comes first");
        object mild = set(set(criteria(), "MinTemperature", (float?)10f), "MaxTemperature", (float?)20f);
        Check(score(mild, 15f, 40) > score(mild, 19f, 40), "otherwise nearer the middle of the range asked for");
    }

    private static void CheckSettlementDistance()
    {
        Type criteriaType = mod.GetType("RiMCP.Command.SiteCriteria", true);
        MethodInfo passes = mod.GetType("RiMCP.Command.SiteSearch", true).GetMethod("PassesDistance", Static);
        Func<float?, float?, float?, bool> check = (min, max, nearest) =>
        {
            object criteria = Activator.CreateInstance(criteriaType, true);
            criteriaType.GetField("MinSettlementDistance").SetValue(criteria, min);
            criteriaType.GetField("MaxSettlementDistance").SetValue(criteria, max);
            return (bool)passes.Invoke(null, new object[] { criteria, nearest });
        };
        Check(check(null, null, null) && check(null, null, 3f), "no bounds accept any tile");
        Check(check(null, 10f, 10f) && !check(null, 10f, 10.5f), "the maximum includes its end");
        Check(!check(null, 10f, null), "a maximum needs a counted settlement within it");
        Check(check(5f, null, 5f) && !check(5f, null, 4.9f), "the minimum includes its end");
        Check(check(5f, null, null), "with no counted settlement, nothing is too near");
    }

    private static void CheckDifficultySettings()
    {
        Type settings = mod.GetType("RiMCP.Command.DifficultySettings", true);
        IList all = (IList)settings.GetProperty("All", Static).GetValue(null, null);
        Func<string, object> named = name => settings.GetMethod("Named", Static).Invoke(null, new object[] { name });
        Check(all.Count > 40 && named("threatScale") != null && named("THREATSCALE") != null && named("noSuchSetting") == null, "the panel's settings are listed and found by name");
        Func<object, string, Delegate> member = (setting, field) => (Delegate)setting.GetType().GetField(field).GetValue(setting);
        Action<string, Difficulty, float> write = (name, values, value) => member(named(name), "Write").DynamicInvoke(values, value);
        Func<string, Difficulty, float> read = (name, values) => (float)member(named(name), "Read").DynamicInvoke(values);
        Action<string, Difficulty, bool> toggle = (name, values, shown) => member(named(name), "WriteToggle").DynamicInvoke(values, shown);

        Difficulty difficulty = new Difficulty();
        write("threatScale", difficulty, 1.234f);
        Check(Math.Abs(difficulty.threatScale - 1.23f) < 0.0001f, "sliders round to their steps");
        write("colonistMoodOffset", difficulty, 5.6f);
        Check(difficulty.colonistMoodOffset == 6f, "whole-number sliders round to whole numbers");
        write("diseaseIntervalFactor", difficulty, 2f);
        Check(Math.Abs(difficulty.diseaseIntervalFactor - 0.5f) < 0.0001f && Math.Abs(read("diseaseIntervalFactor", difficulty) - 2f) < 0.0001f, "the disease slider shows the reciprocal of the stored interval, as the panel does");
        write("fixedWealthTimeFactor", difficulty, 6f);
        Check(Math.Abs(difficulty.fixedWealthTimeFactor - 2f) < 0.0001f && read("fixedWealthTimeFactor", difficulty) == 6f, "fixed wealth time is shown in twelfths");
        difficulty.peacefulTemples = false;
        toggle("peacefulTemples", difficulty, false);
        Check(difficulty.peacefulTemples, "an inverted checkbox stores the opposite of what it shows");
        Difficulty copy = (Difficulty)settings.GetMethod("Copy", Static).Invoke(null, new object[] { difficulty });
        write("threatScale", copy, 3f);
        Check(Math.Abs(difficulty.threatScale - 1.23f) < 0.0001f && copy.threatScale == 3f, "a request is checked on a copy, so a refusal leaves the screen's values alone");
    }

    private static Dictionary<string, object> SetupCall(string method, string path, string body)
    {
        object response = Invoke("RiMCP.Command.SetupCommandService", method, Request(path, "POST", body), Route());
        return Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
    }

    private static void CheckSetupOutsideSetup()
    {
        Dictionary<string, object> state = Data(Call("SetupCommandService", "GetSetup", "/v1/setup", ns: "RiMCP.Command."));
        Check(!(bool)state["active"] && (string)state["mode"] == "visible", "at the main menu nothing is set up, and setup is visible unless the player chose otherwise");
        int revision = (int)state["revision"];
        ExpectCommandError(400, () => SetupCall("SetupBack", "/v1/setup/back", "{}"));
        ExpectCommandError(409, () => SetupCall("SetupBack", "/v1/setup/back", "{\"expectedRevision\":" + (revision + 5) + "}"));
        ExpectCommandError(409, () => SetupCall("SetupBack", "/v1/setup/back", "{\"expectedRevision\":" + revision + "}"));
        ExpectCommandError(409, () => SetupCall("SetStoryteller", "/v1/setup/storyteller", "{\"storyteller\":\"Cassandra\",\"difficulty\":\"Rough\",\"commitmentMode\":false,\"expectedRevision\":" + revision + "}"));
        ExpectCommandError(409, () => SetupCall("SetIdeoligion", "/v1/setup/ideoligion", "{\"mode\":\"classic\",\"expectedRevision\":" + revision + "}"));
        Check((int)Data(Call("SetupCommandService", "GetSetup", "/v1/setup", ns: "RiMCP.Command."))["revision"] == revision, "refused commands change nothing");
    }

    private static void CheckIdeoligionRules()
    {
        Type editor = mod.GetType("RiMCP.Command.IdeoEditor", true);
        Func<string, int, bool> valid = (text, max) => (bool)editor.GetMethod("ValidSymbol", Static).Invoke(null, new object[] { text, max });
        Check(valid("Rimmcp Testgrove", 40) && valid("Tree-folk's Way", 40) && valid("Árbol 2", 40), "letters (of any script), digits, spaces, apostrophes and hyphens are allowed");
        Check(!valid("Bad/Name", 40) && !valid("Semi;colon", 40) && !valid(null, 40), "other characters are refused, as the dialogs' text fields refuse them");
        Check(valid(new string('a', 40), 40) && !valid(new string('a', 41), 40) && !valid(new string('a', 33), 32), "names are limited to the dialogs' lengths");
        Func<Type, string> section = type => (string)editor.GetMethod("SectionOf", Static).Invoke(null, new object[] { new PreceptDef { defName = "Regression" + type.Name, preceptClass = type } });
        Check(section(typeof(Precept)) == "precepts" && section(typeof(Precept_Ritual)) == "rituals" && section(typeof(Precept_RoleMulti)) == "roles"
            && section(typeof(Precept_Building)) == "buildings" && section(typeof(Precept_RitualSeat)) == "buildings" && section(typeof(Precept_Relic)) == "relics"
            && section(typeof(Precept_Weapon)) == "weapons" && section(typeof(Precept_Animal)) == "animals" && section(typeof(Precept_Apparel)) == "apparel",
            "each precept class sorts into the section whose Add button offers it");
        Check(section(typeof(Precept_ThingStyle)) == null, "precepts the screen does not list under a section are left out");
    }

    private static void CheckAnswerConfirmation()
    {
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        Type runtime = mod.GetType("RiMCP.Bridge.BridgeRuntime", true);
        object settings = Activator.CreateInstance(mod.GetType("RiMCP.Settings.RiMCPSettings", true));
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        try
        {
            List<string> log = new List<string>();
            object operation = StartOperation("choose_starting_site", "gameSetup", null, null, _ => TwoSteps(log));
            string id = OperationId(operation);
            Func<string, bool, object> answer = (confirmation, accept) => Invoke("RiMCP.Command.SetupCommandService", "AnswerConfirmation",
                Request("/v1/operations/" + id + "/answer", "POST", "{\"confirmationId\":\"" + confirmation + "\",\"accept\":" + (accept ? "true" : "false") + "}"), Route("operationId", id));
            bool? answered = null;
            operation.GetType().GetField("ConfirmationId", Any).SetValue(operation, "confirm-1");
            operation.GetType().GetField("Answer", Any).SetValue(operation, (Func<bool, string>)(accept => { answered = accept; return null; }));

            ExpectCommandError(404, () => Invoke("RiMCP.Command.SetupCommandService", "AnswerConfirmation", Request("/v1/operations/op-none/answer", "POST", "{}"), Route("operationId", "op-none")));
            ExpectCommandError(409, () => answer("confirm-1", true));
            Check(answered == null, "in visible setup the player answers, so an agent's answer does nothing");

            settings.GetType().GetField("UnattendedSetup").SetValue(settings, true);
            runtime.GetMethod("Configure", Static).Invoke(null, new[] { settings });
            ExpectCommandError(409, () => answer("confirm-2", true));
            Check(answered == null, "an answer to another question does nothing");
            Runner().GetMethod("Update", Static).Invoke(null, null);
            Runner().GetMethod("Cancel", Static).Invoke(null, new object[] { operation, "Cancelled with cancel_operation." });
            operation.GetType().GetField("ConfirmationId", Any).SetValue(operation, "confirm-1");
            ExpectCommandError(409, () => answer("confirm-1", true));
            Check(answered == null, "an answer sent after a cancel, before the operation's next step, does nothing");
            operation.GetType().GetField("CancelRequested", Any).SetValue(operation, null);
            answer("confirm-1", false);
            Check(answered == false, "in unattended setup the answer reaches the question asked");
            Check(OperationState(operation) == "running", "an answered operation goes on");
            ExpectCommandError(409, () => answer("confirm-1", true));
            Check(answered == false, "a question is answered once, so a repeat cannot press the button again");
        }
        finally
        {
            runtime.GetMethod("Configure", Static).Invoke(null, new object[] { null });
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckReplaceRefusal()
    {
        MethodInfo refusal = mod.GetType("RiMCP.Command.SessionCommandService", true).GetMethod("ReplaceRefusal", Static);
        Func<bool, bool, bool, string, string, string> why = (colony, commitment, discard, saveFirst, action) => (string)refusal.Invoke(null, new object[] { colony, commitment, discard, saveFirst, action });
        Check(why(false, false, false, null, "load") == null, "nothing to replace at the main menu");
        Check((why(true, false, false, null, "leave") ?? "").Contains("saveFirst"), "a loaded colony needs saveFirst or discardUnsaved, even with no detectable changes");
        Check(why(true, false, true, null, "leave") == null && why(true, false, false, "Backup", "load") == null, "either choice is enough");
        Check((why(true, false, true, "Backup", "load") ?? "").Contains("not both"), "both at once is refused");
        Check(why(true, true, false, null, "leave") == null, "commitment mode leaves, saving to its own slot");
        Check(why(true, true, true, null, "leave") != null && why(true, true, false, "Other", "leave") != null, "commitment mode takes neither discardUnsaved nor saveFirst");
        Check((why(true, true, false, null, "load") ?? "").Contains("commitment"), "commitment mode refuses loading another save, as in game");
    }

    private static void CheckSaveFileCheck()
    {
        MethodInfo check = mod.GetType("RiMCP.Command.SaveVerifier", true).GetMethod("CheckFile", Static);
        Func<string, DateTime?, string> verdict = (path, before) => (string)check.Invoke(null, new object[] { path, before });
        string dir = Path.Combine(Path.GetTempPath(), "rimmcp-save-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string good = Path.Combine(dir, "good.rws");
            string xml = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<savegame>\n\t<meta>\n\t\t<gameVersion>1.6.4871 rev591</gameVersion>\n\t</meta>\n\t<game>\n\t\t<info />\n\t</game>\n</savegame>";
            File.WriteAllText(good, xml, new System.Text.UTF8Encoding(false));
            Check(verdict(good, null) == null, "a complete save with its header passes: " + verdict(good, null));
            Check((verdict(good, DateTime.UtcNow.AddHours(1)) ?? "").Contains("not updated"), "a file older than the save attempt was not written by it");
            Check((verdict(Path.Combine(dir, "missing.rws"), null) ?? "").Contains("not written"), "a missing file was not written");

            string cut = Path.Combine(dir, "cut.rws");
            File.WriteAllText(cut, xml.Substring(0, xml.Length - 14), new System.Text.UTF8Encoding(false));
            Check((verdict(cut, null) ?? "").Contains("incomplete"), "a file cut short is incomplete: " + verdict(cut, null));

            string headless = Path.Combine(dir, "headless.rws");
            File.WriteAllText(headless, "<savegame><game /></savegame>");
            Check((verdict(headless, null) ?? "").Contains("meta header"), "a save without its meta header is refused");

            string packed = Path.Combine(dir, "packed.rws");
            File.WriteAllBytes(packed, new byte[] { 0x04, 0x22, 0x4D, 0x18, 0x60, 0x40, 0x82 });
            Check((verdict(packed, null) ?? "").Contains("not plain XML"), "a file in another format cannot be checked, and says so");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void CheckSaveLogWatch()
    {
        // Built without its constructor, which attaches to Unity's log; OnLog is what Unity calls.
        Type watchType = mod.GetType("RiMCP.Command.SaveVerifier+LogWatch", true);
        object watch = FormatterServices.GetUninitializedObject(watchType);
        BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        watchType.GetField("thread", any).SetValue(watch, Thread.CurrentThread.ManagedThreadId);
        watchType.GetField("Marker").SetValue(watch, "RimMCP: saving \"Test\" (1)");
        MethodInfo onLog = watchType.GetMethod("OnLog", any);
        Action<string, UnityEngine.LogType> log = (message, type) => onLog.Invoke(watch, new object[] { message, "", type });

        log("unrelated message", UnityEngine.LogType.Log);
        Check(!Field<bool>(watch, "MarkerSeen"), "only the marker shows the log is working");
        log("RimMCP: saving \"Test\" (1)", UnityEngine.LogType.Log);
        Check(Field<bool>(watch, "MarkerSeen") && Field<int>(watch, "Errors") == 0, "the marker is seen and is not an error");
        log("a warning", UnityEngine.LogType.Warning);
        log("Exception while saving Map: boom", UnityEngine.LogType.Error);
        log("second", UnityEngine.LogType.Exception);
        Check(Field<int>(watch, "Errors") == 2 && Field<string>(watch, "FirstError") == "Exception while saving Map: boom", "errors and exceptions count, warnings do not");
        Task.Run(() => log("another thread", UnityEngine.LogType.Error)).Wait();
        Check(Field<int>(watch, "Errors") == 2, "errors from other threads are not the save's");
    }

    private static void CheckSaveHeader()
    {
        Type header = mod.GetType("RiMCP.Command.SaveHeader", true);
        MethodInfo read = header.GetMethod("Read", Static);
        string dir = Path.Combine(Path.GetTempPath(), "rimmcp-save-header-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "commit.rws");
            File.WriteAllText(path, "<?xml version=\"1.0\" encoding=\"utf-8\"?><savegame><meta><gameVersion>1.6.4871 rev591</gameVersion><modIds><li>ludeon.rimworld</li><li>Rakanssh.RimCP</li></modIds><modNames><li>Core</li><li>RimMCP</li></modNames></meta><game><currentMapIndex>0</currentMapIndex><info><permadeathMode>True</permadeathMode><permadeathModeUniqueName>Colony</permadeathModeUniqueName></info><world>" + new string('x', 200) + "</world></game></savegame>");
            object parsed = read.Invoke(null, new object[] { path });
            Check(Field<string>(parsed, "GameVersion") == "1.6.4871 rev591" && Field<bool>(parsed, "CommitmentMode") && Field<string>(parsed, "Problem") == null, "version and commitment mode come from the header");
            Check(((IList)header.GetField("ModIds").GetValue(parsed)).Cast<string>().SequenceEqual(new[] { "ludeon.rimworld", "Rakanssh.RimCP" }), "mod ids come from meta/modIds only, not modNames");
            MethodInfo match = header.GetMethod("ModsMatch");
            Check((bool)match.Invoke(parsed, new object[] { new List<string> { "Ludeon.RimWorld", "rakanssh.rimcp" }, new List<string> { "Core", "RimMCP" } }), "mods match in order, ignoring case");
            Check(!(bool)match.Invoke(parsed, new object[] { new List<string> { "rakanssh.rimcp", "ludeon.rimworld" }, new List<string>() }), "a different order does not match, as the game checks");

            string plain = Path.Combine(dir, "plain.rws");
            File.WriteAllText(plain, "<savegame><meta><gameVersion>1.6</gameVersion></meta><game><info><realPlayTimeInteracting>10</realPlayTimeInteracting></info></game></savegame>");
            Check(!Field<bool>(read.Invoke(null, new object[] { plain }), "CommitmentMode"), "without permadeathMode it is not commitment mode");
            string broken = Path.Combine(dir, "broken.rws");
            File.WriteAllText(broken, "not xml");
            Check(Field<string>(read.Invoke(null, new object[] { broken }), "Problem") != null, "an unreadable header reports a problem");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static IEnumerable<string> LoadingUntil(object operation, Func<bool> released)
    {
        SetOperationField(operation, "InNativeStep", true);
        SetOperationField(operation, "ReplacingGame", true);
        while (!released())
        {
            yield return "loading";
        }
        SetOperationField(operation, "InNativeStep", false);
        SetOperationField(operation, "ReplacingGame", false);
        yield return "loaded";
        yield return "after";
    }

    private static void CheckBusyRouterAndCancel()
    {
        MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
        Func<string, string, object> send = (method, path) => handle.Invoke(null, new[] { Request(path, method, method == "GET" ? null : "{}") });
        Func<object, int> status = response => (int)response.GetType().GetField("StatusCode").GetValue(response);
        Func<object, string> body = response => (string)response.GetType().GetField("Body").GetValue(response);
        Runner().GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            SetAccess("full", AllGroups());
            bool released = false;
            object loading = StartOperation("load_game", "gameSetup", null, null, operation => LoadingUntil(operation, () => released));
            string id = OperationId(loading);
            RunnerUpdate();

            object read = send("GET", "/v1/research");
            Check(status(read) == 503 && body(read).Contains("changing games") && body(read).Contains(id), "while the game is replaced, game reads wait: " + body(read));
            object progress = send("GET", "/v1/operations/" + id);
            Dictionary<string, object> data = Data(Json.Deserialize<Dictionary<string, object>>(body(progress)));
            Check(status(progress) == 200 && (string)data["state"] == "running" && (string)data["step"] == "loading", "operation status still answers: " + body(progress));
            Check(status(send("GET", "/v1/operations/op-none")) == 404, "an unknown operation is not found");

            // Stopping a Game setup operation needs Game setup, although the tool itself is Observe.
            // Turning Game setup off also revokes the load, which waits for its native step.
            SetAccess("readOnly", new[] { "observe", "diagnostics" });
            object refused = send("POST", "/v1/operations/" + id + "/cancel");
            Check(status(refused) == 403 && body(refused).Contains("Game setup"), "an Observe-only agent cannot stop a load: " + body(refused));
            SetAccess("full", AllGroups());
            RunnerUpdate();
            Check(OperationState(loading) == "running", "revocation waits for the native step");
            released = true;
            RunnerUpdate();
            RunnerUpdate();
            Check(OperationState(loading) == "revoked" && Field<string>(loading, "Step") == "loaded", "revoked at the step after the native one: " + OperationState(loading) + " at " + Field<string>(loading, "Step"));
            Check(status(send("GET", "/v1/research")) == 200, "game reads answer again");

            // Cancelling during a native step waits for it too, then stops before the next step.
            bool done = false;
            object second = StartOperation("load_game", "gameSetup", null, null, operation => LoadingUntil(operation, () => done));
            RunnerUpdate();
            object stopping = send("POST", "/v1/operations/" + OperationId(second) + "/cancel");
            Check(status(stopping) == 200 && body(stopping).Contains("cannot be interrupted"), "cancelling during the native step says it waits for it: " + body(stopping));
            RunnerUpdate();
            Check(OperationState(second) == "running", "the native step keeps running");
            done = true;
            RunnerUpdate();
            RunnerUpdate();
            Check(OperationState(second) == "cancelled" && Field<string>(second, "Step") == "loaded", "cancelled at the step after the native one: " + OperationState(second) + " at " + Field<string>(second, "Step"));

            // An Observe operation can be stopped with Observe alone.
            object search = StartOperation("find_starting_sites", "observe", null, null, _ => TwoSteps(new List<string>()));
            SetAccess("readOnly", new[] { "observe", "diagnostics" });
            Check(status(send("POST", "/v1/operations/" + OperationId(search) + "/cancel")) == 200 && OperationState(search) == "cancelled", "an Observe-only agent can stop its own search");
        }
        finally
        {
            SetAccess("full", AllGroups());
            Runner().GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckAccessPresets()
    {
        Type presets = mod.GetType("RiMCP.Settings.AccessPresets", true);
        Func<string, string[]> groups = preset => (string[])presets.GetMethod("Groups").Invoke(null, new object[] { preset });
        Func<string, bool, string> migrate = (saved, legacy) => (string)presets.GetMethod("Migrate").Invoke(null, new object[] { saved, legacy });
        Check(groups("full").SequenceEqual(AllGroups()), "Full control must enable every group");
        Check(groups("control").SequenceEqual(AllGroups().Where(group => group != "gameSettings" && group != "gameSetup")), "Control must leave out game settings and game setup");
        Check(groups("administration").SequenceEqual(new[] { "observe", "diagnostics", "time", "administration" }), "Administration must include time control");
        Check(groups("readOnly").SequenceEqual(new[] { "observe", "diagnostics" }), "Read only must allow reads only");
        Check(migrate(null, true) == "full" && migrate(null, false) == "readOnly", "Allow changes on or off must become Full control or Read only");
        Check(migrate("administration", false) == "administration", "a saved preset must win over the old setting");
        Check(migrate("bogus", true) == "readOnly", "an unrecognised preset must fail closed");

        // Changing one group switches to Custom, unless the result is a named preset.
        Type settingsType = mod.GetType("RiMCP.Settings.RiMCPSettings", true);
        object settings = Activator.CreateInstance(settingsType);
        settingsType.GetField("AccessPreset").SetValue(settings, "full");
        MethodInfo setGroup = settingsType.GetMethod("SetGroup", BindingFlags.Instance | BindingFlags.NonPublic);
        setGroup.Invoke(settings, new object[] { "gameSettings", false });
        setGroup.Invoke(settings, new object[] { "gameSetup", false });
        Check((string)settingsType.GetField("AccessPreset").GetValue(settings) == "control", "turning off game settings and game setup from Full control is the Control preset");
        setGroup.Invoke(settings, new object[] { "orders", false });
        string[] enabled = (string[])settingsType.GetProperty("EnabledGroups", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(settings);
        Check((string)settingsType.GetField("AccessPreset").GetValue(settings) == "custom" && !enabled.Contains("orders") && enabled.Contains("time"), "a hand-picked set must be Custom: " + string.Join(", ", enabled));
    }

    private static void CheckAccessEnforcement()
    {
        MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
        Func<string, string, object> send = (method, path) => handle.Invoke(null, new[] { Request(path, method, method == "GET" ? null : "{\"speed\":\"Paused\"}") });
        Func<object, int> status = response => (int)response.GetType().GetField("StatusCode").GetValue(response);
        Func<object, string> body = response => (string)response.GetType().GetField("Body").GetValue(response);
        try
        {
            int revision = AccessRevision();
            SetAccess("full", AllGroups());
            Check(AccessRevision() == revision, "re-applying the same access must keep the revision");

            SetAccess("readOnly", new[] { "observe", "diagnostics" });
            Check(AccessRevision() == revision + 1, "changing access must change the revision");
            object speed = send("PUT", "/v1/time/speed");
            Check(status(speed) == 403 && body(speed).Contains("set_game_speed is disabled: the Time group is off") && body(speed).Contains("Read only"), "a disabled tool must say which setting enables it: " + body(speed));
            Check(status(send("GET", "/v1/research")) == 200, "enabled groups must keep working");

            SetAccess("custom", new string[0]);
            Check(status(send("GET", "/v1/research")) == 403, "reads are gated too");
            object tools = send("GET", "/v1/tools");
            Check(status(tools) == 200, "the access endpoint must stay reachable with every group off");
            Dictionary<string, object> manifest = Json.Deserialize<Dictionary<string, object>>(body(tools));
            Dictionary<string, object> access = (Dictionary<string, object>)manifest["access"];
            Check((string)access["preset"] == "custom" && Rows(access["groups"]).Count == 0 && access.ContainsKey("instance"), "the access summary must describe the settings");
            Check(Rows(manifest["tools"]).Cast<Dictionary<string, object>>().Where(tool => tool.ContainsKey("group")).All(tool => !(bool)tool["enabled"]), "every grouped tool must report itself disabled");

            // Disabling RimMCP refuses what is still waiting for the main thread, whatever its
            // group, and enabling it again restores the saved access.
            SetAccess("full", AllGroups());
            revision = AccessRevision();
            mod.GetType("RiMCP.Bridge.BridgeRuntime", true).GetMethod("Disable", Static).Invoke(null, null);
            Check(AccessRevision() == revision + 1, "disabling must change the revision");
            foreach (object waiting in new[] { send("PUT", "/v1/time/speed"), send("GET", "/v1/research"), send("GET", "/v1/tools") })
            {
                Check(status(waiting) == 403 && body(waiting).Contains("RimMCP is disabled"), "a request reaching the router after disabling must be refused: " + body(waiting));
            }
            SetAccess("full", AllGroups());
            Check(status(send("GET", "/v1/research")) == 200 && AccessRevision() == revision + 2, "enabling again must restore access with a new revision");
        }
        finally
        {
            SetAccess("full", AllGroups());
        }
    }

    private static void CheckToolAccess()
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type settingsType = mod.GetType("RiMCP.Settings.RiMCPSettings", true);
        object settings = Activator.CreateInstance(settingsType);
        settingsType.GetMethod("EnsureAccess", Members).Invoke(settings, null);
        IEnumerable tools = (IEnumerable)mod.GetType("RiMCP.Shared.ToolManifest", true).GetProperty("McpTools", Static).GetValue(null);
        Func<string, object> spec = name => tools.Cast<object>().First(tool => Field<string>(tool, "Name") == name);
        Action<string> preset = name => settingsType.GetMethod("SetPreset", Members).Invoke(settings, new object[] { name });
        Action<string, bool> group = (name, on) => settingsType.GetMethod("SetGroup", Members).Invoke(settings, new object[] { name, on });
        Action<string, bool> tool = (name, on) => settingsType.GetMethod("SetTool", Members).Invoke(settings, new object[] { spec(name), on });
        Func<string, bool> isOn = name => (bool)settingsType.GetMethod("IsToolOn", Members).Invoke(settings, new object[] { spec(name) });
        Func<string> current = () => (string)settingsType.GetField("AccessPreset").GetValue(settings);
        Func<string, IList> list = field => (IList)settingsType.GetField(field).GetValue(settings);

        preset("control");
        tool("designate", false);
        Check(current() == "custom" && !isOn("designate") && isOn("place_blueprint") && list("ToolsOff").Contains("designate"), "turning one tool off leaves the rest of its group on, under Custom");
        tool("designate", true);
        Check(current() == "control" && list("ToolsOff").Count == 0, "turning it back on returns to the preset, with no exceptions left");
        tool("save_game", true);
        Check(current() == "custom" && isOn("save_game") && !isOn("load_game"), "a tool can be on while its group is off");
        group("gameSetup", true);
        Check(isOn("load_game") && list("ToolsOn").Count == 0, "turning its group on drops the group's exceptions");
        group("gameSettings", true);
        Check(current() == "full", "choices that amount to a preset are that preset");
        foreach (string name in new[] { "designate", "designate_animal", "place_blueprint", "remove_floor", "execute_trade" })
        {
            tool(name, false);
        }
        IEnumerable<string> groups = ((IEnumerable)settingsType.GetProperty("EnabledGroups", Members).GetValue(settings, null)).Cast<string>();
        Check(!groups.Contains("orders") && list("ToolsOff").Count == 0, "a group whose every tool is off is the group off, not a list of exceptions");
        preset("readOnly");
        Check(list("ToolsOn").Count == 0 && list("ToolsOff").Count == 0 && !isOn("designate"), "choosing a preset clears every exception");

        MethodInfo apply = mod.GetType("RiMCP.Bridge.BridgeRuntime", true).GetMethod("ApplyAccess", Static, null, new[] { typeof(string), typeof(IEnumerable<string>), typeof(IEnumerable<string>), typeof(IEnumerable<string>) }, null);
        try
        {
            apply.Invoke(null, new object[] { "custom", AllGroups(), new string[0], new[] { "designate" } });
            object access = mod.GetType("RiMCP.Bridge.BridgeRuntime", true).GetProperty("Access", Static).GetValue(null);
            object response = Invoke("RiMCP.Read.ToolReadService", "GetAccess", access);
            var data = Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
            var on = ((ArrayList)data["tools"]).Cast<string>().ToList();
            Check(!on.Contains("designate") && on.Contains("place_blueprint") && data.ContainsKey("revision") && data.ContainsKey("instance"), "the access endpoint lists only the tools that are on, with its version");
            object refused = Invoke("RiMCP.Bridge.BridgeRouter", "Handle", Request("/v1/designations", "PUT", "{\"kind\":\"forbid\"}"));
            Check((int)refused.GetType().GetField("StatusCode").GetValue(refused) == 403 && ((string)refused.GetType().GetField("Body").GetValue(refused)).Contains("designate is turned off"), "the router refuses a tool turned off on its own, by name");
        }
        finally
        {
            SetAccess("full", AllGroups());
        }
    }

    private static void CheckTimeRevocation()
    {
        FieldInfo latest = mod.GetType("RiMCP.Command.AdvanceRunner", true).GetField("latest", Static);
        object run = AdvanceRun(null, Observation(null, 100, TimeSpeed.Superfast));
        latest.SetValue(null, run);
        try
        {
            SetAccess("administration", new[] { "observe", "diagnostics", "time", "administration" });
            Check(Field<string>(run, "Status") == "running", "keeping Time must leave the run alone");
            SetAccess("readOnly", new[] { "observe", "diagnostics" });
            Check(Field<string>(run, "Status") == "interrupted" && Field<string>(run, "EndReason").Contains("Time access was turned off"), "removing Time must end the run with the reason");
            Check((bool)run.GetType().GetProperty("PausesGameAtEnd").GetValue(run), "the run owned time, so revoking it must pause");
            Check(Field<System.Threading.ManualResetEventSlim>(run, "Ended").IsSet, "waiting requests must be released");
        }
        finally
        {
            latest.SetValue(null, null);
            SetAccess("full", AllGroups());
        }
    }

    private static void CheckCellRects()
    {
        // A 10x10 map is enough for bounds checks; nothing else on the map is touched.
        Map map = (Map)FormatterServices.GetUninitializedObject(typeof(Map));
        map.info = new MapInfo { Size = new IntVec3(10, 1, 10) };
        Type rectType = mod.GetType("RiMCP.Command.CellRectBody", true);
        Func<int, int, int, int, object> rect = (x, z, width, height) =>
        {
            object body = Activator.CreateInstance(rectType, true);
            rectType.GetProperty("X").SetValue(body, (int?)x);
            rectType.GetProperty("Z").SetValue(body, (int?)z);
            rectType.GetProperty("Width").SetValue(body, (int?)width);
            rectType.GetProperty("Height").SetValue(body, (int?)height);
            return body;
        };
        MethodInfo fromRects = mod.GetType("RiMCP.Command.CommandCells", true).GetMethod("FromRects", Static);
        Func<object[], object[]> cells = rects =>
        {
            Array typed = Array.CreateInstance(rectType, rects.Length);
            for (int i = 0; i < rects.Length; i++) typed.SetValue(rects[i], i);
            object[] args = { typed, map, "add", 0 };
            IList result = (IList)fromRects.Invoke(null, args);
            return new object[] { result.Count, (int)args[3] };
        };

        object[] clipped = cells(new[] { rect(8, 8, 4, 4) });
        Check((int)clipped[0] == 4 && (int)clipped[1] == 12, "cells off the map must be counted, not returned: " + clipped[0] + " in, " + clipped[1] + " out");
        object[] overlapping = cells(new[] { rect(0, 0, 3, 3), rect(1, 1, 3, 3) });
        Check((int)overlapping[0] == 14, "overlapping rectangles must not repeat cells");
        ExpectCommandError(400, () => cells(new[] { rect(0, 0, 61, 1) }));
        ExpectCommandError(400, () => cells(Enumerable.Range(0, 2).Select(i => rect(0, 0, 60, 31)).ToArray()));
    }

    // The proxy fills path captures only from strings, so the new tools take them as strings.
    private static void CheckForkTools()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        var expected = new[]
        {
            new[] { "list_dialogs", "dialogs", "observe", "GET", "/v1/dialogs", "DialogService.ListDialogs" },
            new[] { "dismiss_dialog", "dismiss-dialog", "decisions", "POST", "/v1/dialogs/{windowId}/dismiss", "DialogService.DismissDialog" },
            new[] { "list_surgeries", "surgeries", "observe", "GET", "/v1/pawns/{pawnId}/surgeries", "SurgeryService.ListSurgeries" },
            new[] { "add_surgery_bill", "add-surgery-bill", "administration", "POST", "/v1/pawns/{pawnId}/surgeries", "SurgeryService.AddSurgeryBill" },
            new[] { "get_mechanitor", "mechanitor", "observe", "GET", "/v1/pawns/{pawnId}/mechs", "MechanitorService.GetMechanitor" },
            new[] { "set_mech_control", "set-mech-control", "pawnControl", "PUT", "/v1/pawns/{pawnId}/mechs/{controlGroup}", "MechanitorService.SetMechControl" }
        };
        foreach (string[] row in expected)
        {
            object spec = Tool(row[0]);
            Check(Field<string>(spec, "HandlerId") == row[1] && Field<string>(spec, "Group") == row[2] && Field<string>(spec, "Method") == row[3] && Field<string>(spec, "PathTemplate") == row[4],
                row[0] + " is " + Field<string>(spec, "HandlerId") + " in " + Field<string>(spec, "Group") + " at " + Field<string>(spec, "Method") + " " + Field<string>(spec, "PathTemplate"));
            Delegate handler = handlers[row[1]] as Delegate;
            Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == row[5], row[0] + " must be handled by " + row[5]);
            Dictionary<string, object> properties = ToolProperties(spec);
            foreach (string capture in row[4].Split('/').Where(segment => segment.StartsWith("{")).Select(segment => segment.Trim('{', '}')))
            {
                Check((string)((Dictionary<string, object>)properties[capture])["type"] == "string", row[0] + "'s path capture " + capture + " must be a string");
            }
        }
        Check(Field<string[]>(Tool("set_mech_control"), "BodyKeys").SequenceEqual(new[] { "mapId", "workMode", "assign", "expectedLoadId" }), "set_mech_control sends its fields in the body");
        Check(Field<string[]>(Tool("add_surgery_bill"), "BodyKeys").SequenceEqual(new[] { "mapId", "recipeDefName", "partIndex", "requestId", "expectedLoadId" }), "add_surgery_bill sends its fields in the body");
    }

    // A dialog the game opened becomes an interaction under dismiss_dialog, so answering it needs
    // decisions. Without a window stack, as here, nothing is on screen.
    private static void CheckGameDialogs()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Func<FakeDialog, object> start = fake => runner.GetMethod("Start", Static).Invoke(null, new object[] { "dismiss_dialog", "Dialog_NodeTree", FakeAdapter(fake), null, null });
        Func<object, object> answer = dialog => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog",
            Request("/v1/interactions/" + Field<string>(dialog, "Id") + "/answer", "POST", "{\"page\":" + Field<int>(dialog, "Page") + ",\"option\":\"1\"}"), Route("interactionId", Field<string>(dialog, "Id")));
        Func<string, object> dismiss = windowId => Invoke("RiMCP.Command.DialogService", "DismissDialog", Request("/v1/dialogs/" + windowId + "/dismiss", "POST", "{}"), Route("windowId", windowId));
        try
        {
            Dictionary<string, object> listed = Data(Call("DialogService", "ListDialogs", "/v1/dialogs", null, null, "RiMCP.Command."));
            Check(Rows(listed["dialogs"]).Count == 0 && Rows(listed["unsupported"]).Count == 0 && !(bool)listed["blocksTime"], "with no windows nothing is listed or pausing");

            var refused = new FakeDialog();
            object held = start(refused);
            ExpectCommandError(409, () => dismiss(Field<string>(held, "Id")));
            ExpectCommandError(404, () => dismiss("window-999"));
            SetAccess("custom", AllGroups().Where(group => group != "decisions").ToArray());
            ExpectCommandError(403, () => answer(held));
            Check(refused.Chosen.Count == 0, "a game dialog is not answered while decisions are off");

            SetAccess("full", AllGroups());
            var allowed = new FakeDialog();
            object open = start(allowed);
            object answered = answer(open);
            Check((int)answered.GetType().GetField("StatusCode").GetValue(answered) == 200 && allowed.Chosen.SequenceEqual(new[] { "1" }), "a game dialog is answered with decisions on");
        }
        finally
        {
            SetAccess("full", AllGroups());
            runner.GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    private static void CheckForkRefusals()
    {
        ExpectBridgeError(409, () => Invoke("RiMCP.Command.SurgeryService", "ListSurgeries", Request("/v1/pawns/Human1/surgeries"), Route("pawnId", "Human1")));
        ExpectCommandError(400, () => Invoke("RiMCP.Command.SurgeryService", "AddSurgeryBill", Request("/v1/pawns/Human1/surgeries", "POST", "{\"partIndex\":3}"), Route("pawnId", "Human1")));
        ExpectCommandError(409, () => Invoke("RiMCP.Command.SurgeryService", "AddSurgeryBill", Request("/v1/pawns/Human1/surgeries", "POST", "{\"recipeDefName\":\"RemoveBodyPart\",\"partIndex\":3}"), Route("pawnId", "Human1")));
        ExpectBridgeError(409, () => Invoke("RiMCP.Command.MechanitorService", "GetMechanitor", Request("/v1/pawns/Human1/mechs"), Route("pawnId", "Human1")));
        Func<string, string, object> setMechs = (group, body) =>
        {
            var values = new Dictionary<string, string> { { "pawnId", "Human1" }, { "controlGroup", group } };
            object route = Activator.CreateInstance(mod.GetType("RiMCP.Bridge.RouteMatch", true), new object[] { values });
            return Invoke("RiMCP.Command.MechanitorService", "SetMechControl", Request("/v1/pawns/Human1/mechs/" + group, "PUT", body), route);
        };
        ExpectCommandError(400, () => setMechs("0", "{\"workMode\":\"Recharge\"}"));
        ExpectCommandError(400, () => setMechs("first", "{\"workMode\":\"Recharge\"}"));
        ExpectCommandError(400, () => setMechs("1", "{\"assign\":[]}"));
        ExpectCommandError(409, () => setMechs("1", "{\"workMode\":\"Recharge\"}"));
    }

    // Which windows the game opened on its own, as list_dialogs, dismiss_dialog, and advance_time
    // tell them apart, on windows made without the game running.
    private static void CheckWindowClassification()
    {
        Type service = mod.GetType("RiMCP.Command.DialogService", true);
        Func<Window, Window[], string> playerOnly = (window, below) => (string)service.GetMethod("PlayerOnly", Static).Invoke(null, new object[] { window, below });
        Func<Window, Window[], string> dismissRefusal = (window, below) => (string)service.GetMethod("DismissRefusal", Static).Invoke(null, new object[] { window, below });
        Func<Window, bool> isOwn = window => (bool)service.GetMethod("IsOwn", Static).Invoke(null, new object[] { window });
        Window[] none = new Window[0];

        Dialog_NodeTree intro = Blank<Dialog_NodeTree>();
        intro.forcePause = true;
        Check(playerOnly(intro, none) == null, "a dialog the game opened on its own is the agents'");
        Check(playerOnly(intro, new Window[] { Blank<MainTabWindow_Inspect>() }) == null, "the inspect pane under a dialog does not make it the player's");
        Check(playerOnly(intro, new Window[] { Blank<MainTabWindow_Work>() }) == null, "an open main tab that does not pause the game does not make a dialog over it the player's");
        Dialog_Options options = Blank<Dialog_Options>();
        options.forcePause = true;
        Dialog_Trade trade = Blank<Dialog_Trade>();
        trade.forcePause = true;
        Check(playerOnly(intro, new Window[] { options }) != null && playerOnly(intro, new Window[] { trade }) != null, "a dialog over the player's own window that pauses the game is the player's");
        intro.doCloseX = true;
        Check((dismissRefusal(intro, none) ?? "").Contains("game's own windows"), "the game's own windows, which may hold the player's changes, are not dismissed");
        RegressionNotice closed = Blank<RegressionNotice>();
        closed.forcePause = true;
        Check((dismissRefusal(closed, none) ?? "").Contains("no close control"), "a mod's window without a close control cannot be dismissed");

        // A window that appears just after the player clicked or pressed a key is the player's.
        Type origins = mod.GetType("RiMCP.Command.WindowOrigins", true);
        MethodInfo observe = origins.GetMethod("Observe", Static);
        try
        {
            origins.GetMethod("Reset", Static).Invoke(null, null);
            origins.GetMethod("NoteInput", Static, null, new[] { typeof(int) }, null).Invoke(null, new object[] { 100 });
            Dialog_MessageBox psycast = Blank<Dialog_MessageBox>();
            psycast.forcePause = true;
            observe.Invoke(null, new object[] { new List<Window> { psycast }, 102 });
            Check(playerOnly(psycast, none) != null, "a confirmation that appears just after the player's click is the player's");
            Dialog_MessageBox later = Blank<Dialog_MessageBox>();
            later.forcePause = true;
            observe.Invoke(null, new object[] { new List<Window> { later }, 300 });
            Check(playerOnly(later, none) == null, "a window that appears with no input from the player is the game's");
        }
        finally
        {
            origins.GetMethod("Reset", Static).Invoke(null, null);
        }

        Check(playerOnly(Blank<Dialog_Negotiation>(), none) != null, "a comms console call is the player's");
        Dialog_MessageBox destructive = Blank<Dialog_MessageBox>();
        destructive.forcePause = true;
        destructive.buttonADestructive = true;
        Check(playerOnly(destructive, none) != null && dismissRefusal(destructive, none) != null, "a confirmation of something that cannot be undone is the player's");
        Dialog_MessageBox notice = Blank<Dialog_MessageBox>();
        notice.forcePause = true;
        notice.closeOnCancel = true;
        Check(playerOnly(notice, none) == null, "an ordinary message box the game opened is the agents'");
        RegressionCancelNotice ownCancel = Blank<RegressionCancelNotice>();
        ownCancel.forcePause = true;
        ownCancel.closeOnCancel = true;
        Check((dismissRefusal(ownCancel, none) ?? "").Contains("Escape key does more"), "a window whose Escape runs its own code is not dismissed");
        RegressionNotice plain = Blank<RegressionNotice>();
        plain.forcePause = true;
        plain.closeOnCancel = true;
        Check(dismissRefusal(plain, none) == null, "a window whose Escape only closes it can be dismissed");
        plain.forcePause = false;
        Check(dismissRefusal(plain, none) != null, "a window that does not pause the game is left to the player");

        Check(playerOnly(Blank<Dialog_Options>(), none) != null && playerOnly(Blank<Dialog_Trade>(), none) != null, "the player's own windows are the player's");
        FieldInfo settingsMod = typeof(Dialog_ModSettings).GetField("mod", BindingFlags.Instance | BindingFlags.NonPublic);
        Dialog_ModSettings ours = Blank<Dialog_ModSettings>();
        settingsMod.SetValue(ours, FormatterServices.GetUninitializedObject(mod.GetType("RiMCP.RiMCPMod", true)));
        Dialog_ModSettings theirs = Blank<Dialog_ModSettings>();
        settingsMod.SetValue(theirs, FormatterServices.GetUninitializedObject(typeof(RegressionMod)));
        Check(isOwn(ours) && !isOwn(theirs), "RimMCP's settings are its own window, another mod's are not");
        Check(playerOnly(theirs, none) != null, "another mod's settings are the player's");

        // A dialog an agent's call opened, then left to the player, is never taken back as the game's.
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        Dialog_NodeTree left = Blank<Dialog_NodeTree>();
        left.forcePause = true;
        left.doCloseX = true;
        object adapter = FakeAdapter(new FakeDialog());
        adapter.GetType().GetField("Window").SetValue(adapter, left);
        object interaction = runner.GetMethod("Start", Static).Invoke(null, new object[] { "use_gizmo", "A mod's question", adapter, null, null });
        Check(playerOnly(left, none) == null, "an open interaction's window is not refused for having one");
        Type interactionType = mod.GetType("RiMCP.Command.Interaction", true);
        ParameterExpression each = Expression.Parameter(interactionType);
        runner.GetMethod("Revoke", Static).Invoke(null, new object[] { Expression.Lambda(typeof(Func<,>).MakeGenericType(interactionType, typeof(bool)), Expression.Constant(true), each).Compile(), "Turned off." });
        Check(Field<string>(interaction, "State") == "revoked" && playerOnly(left, none) != null && dismissRefusal(left, none) != null, "a window left to the player stays the player's");
        try
        {
            Current.Game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
            Check(playerOnly(left, none) == null, "what an interaction had in another game is forgotten");
        }
        finally
        {
            Current.Game = null;
        }
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    // A dialog adapted again still finds the dialog's own code under earlier adapters' wrappers, so
    // a mod's dialog stays a mod's.
    private static void CheckDialogUnwrap()
    {
        Dialog_MessageBox box = Blank<Dialog_MessageBox>();
        Action own = () => { };
        box.buttonAAction = own;
        Type adapterType = mod.GetType("RiMCP.Command.DialogAdapter", true);
        object option = Activator.CreateInstance(mod.GetType("RiMCP.Command.DialogOption", true), "a", 0, "OK", null);
        Func<object, Delegate> callback = adapter => (Delegate)((Delegate)adapterType.GetField("Callback").GetValue(adapter)).DynamicInvoke(option);
        MethodInfo adapt = adapterType.GetMethod("For", Static);
        object first = adapt.Invoke(null, new object[] { box });
        Check(box.buttonAAction != own, "the adapter counts the dialog's answers");
        object second = adapt.Invoke(null, new object[] { box });
        Check(ReferenceEquals(callback(first), own) && ReferenceEquals(callback(second), own), "every adapter finds the dialog's own code");
    }

    // Closing a window twice: the second time it is already closed, not unknown.
    private static void CheckIdempotentDismiss()
    {
        Type service = mod.GetType("RiMCP.Command.DialogService", true);
        service.GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            Type keptType = mod.GetType("RiMCP.Command.DialogService+KeptWindow", true);
            object entry = Activator.CreateInstance(keptType, true);
            keptType.GetField("Id").SetValue(entry, "window-77");
            keptType.GetField("Window").SetValue(entry, Blank<RegressionNotice>());
            keptType.GetField("Dismissed").SetValue(entry, true);
            ((IList)service.GetField("kept", Static).GetValue(null)).Add(entry);
            object response = Invoke("RiMCP.Command.DialogService", "DismissDialog", Request("/v1/dialogs/window-77/dismiss", "POST", "{}"), Route("windowId", "window-77"));
            var json = Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
            Check((int)response.GetType().GetField("StatusCode").GetValue(response) == 200 && !(bool)json["changed"] && (bool)Data(json)["alreadySatisfied"], "a repeat dismiss is already satisfied");
        }
        finally
        {
            service.GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    // A dialog that stops being readable is left to the player instead of failing every read.
    private static void CheckUnreadableDialog()
    {
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        var broken = new FakeDialog();
        object interaction = runner.GetMethod("Start", Static).Invoke(null, new object[] { "dismiss_dialog", "Dialog_NodeTree", FakeAdapter(broken), null, null });
        broken.Options = null;
        runner.GetMethod("Update", Static).Invoke(null, null);
        Check(Field<string>(interaction, "State") == "revoked" && Field<string>(interaction, "Reason").Contains("could not read"), "an unreadable dialog is left to the player: " + Field<string>(interaction, "Reason"));
        runner.GetMethod("Reset", Static).Invoke(null, null);
    }

    // The text boxes of a naming dialog made without the game, as its constructor fills them.
    private static T Naming<T>(string first, string second)
    {
        T dialog = Blank<T>();
        BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(Dialog_GiveName).GetField("curName", instance).SetValue(dialog, first);
        typeof(Dialog_GiveName).GetField("curSecondName", instance).SetValue(dialog, second);
        typeof(Dialog_GiveName).GetField("useSecondName", instance).SetValue(dialog, second != null);
        return dialog;
    }

    private static object NamingAdapter(Window dialog)
    {
        return mod.GetType("RiMCP.Command.DialogAdapter", true).GetMethod("For", Static).Invoke(null, new object[] { dialog });
    }

    // The dialogs the game opens to name the faction and settlement are read as naming dialogs,
    // asking for the names their text boxes hold, and names are checked with their own rules: a
    // faction name is also a file name, so it is shorter and takes fewer characters.
    private static void CheckNamingDialogs()
    {
        Dialog_NamePlayerFactionAndSettlement both = Naming<Dialog_NamePlayerFactionAndSettlement>("Old faction", "Old town");
        object adapter = NamingAdapter(both);
        Check(adapter != null && Field<string>(adapter, "Kind") == "naming", "the faction and settlement dialog is a naming dialog");
        Check(Field<Func<List<string>>>(adapter, "NameFields")().SequenceEqual(new[] { "factionName", "settlementName" }), "it asks for the faction name, then the settlement name");
        var names = ((object[])Field<Func<object>>(adapter, "Names")()).Cast<Dictionary<string, object>>().ToList();
        Check((string)names[0]["field"] == "factionName" && (string)names[0]["text"] == "Old faction" && (int)names[0]["maxLength"] == 40, "the faction name's text and the longest the dialog takes: " + Json.Serialize(names[0]));
        Check((string)names[1]["field"] == "settlementName" && (string)names[1]["text"] == "Old town" && (int)names[1]["maxLength"] == 64, "the settlement name's text and the longest the dialog takes: " + Json.Serialize(names[1]));
        Check(!Field<Func<bool>>(adapter, "CanCancel")(), "a naming dialog cannot be cancelled, as in game");
        Func<string, string, string> refusal = Field<Func<string, string, string>>(adapter, "NameRefusal");
        Check(refusal("factionName", " Chicos de Guerra ") == null && refusal("settlementName", "La Ciudadela") == null, "good names are taken, trimmed as OK trims them");
        Check((refusal("factionName", "   ") ?? "").Contains("empty"), "an empty name is refused");
        Check((refusal("factionName", new string('a', 41)) ?? "").Contains("at most 40"), "a faction name longer than a file name is refused: " + refusal("factionName", new string('a', 41)));
        Check((refusal("factionName", "Guerra!") ?? "").Contains("does not take there: !"), "a faction name with a character file names cannot have is refused, naming it: " + refusal("factionName", "Guerra!"));
        Check((refusal("settlementName", "Ciudad {x}") ?? "").Contains("does not take there: { }"), "a name with the game's text markup is refused, naming it: " + refusal("settlementName", "Ciudad {x}"));
        Check(refusal("settlementName", "Ciudad!") == null && refusal("settlementName", new string('a', 64)) == null, "a settlement name is not a file name");
        Check((refusal("settlementName", new string('a', 65)) ?? "").Contains("at most 64"), "a name longer than the text box is refused");
        Field<Action<string, string>>(adapter, "SetName")("settlementName", "La Ciudadela");
        Check((string)typeof(Dialog_GiveName).GetField("curSecondName", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(both) == "La Ciudadela", "a name is typed into its own text box");

        object faction = NamingAdapter(Naming<Dialog_NamePlayerFaction>("Old faction", null));
        Check(Field<Func<List<string>>>(faction, "NameFields")().SequenceEqual(new[] { "factionName" }), "the faction dialog asks for the faction name only");
        object settlement = NamingAdapter(Naming<Dialog_NamePlayerSettlement>("Old town", null));
        Check(Field<Func<List<string>>>(settlement, "NameFields")().SequenceEqual(new[] { "settlementName" }), "the settlement dialog asks for the settlement name only");
        Check(Field<Func<string, string, string>>(settlement, "NameRefusal")("settlementName", "Ciudad!") == null, "the settlement dialog checks its name as a settlement name");
        Check(NamingAdapter(Naming<Dialog_NamePlayerGravship>("Old ship", null)) == null, "naming dialogs answer_dialog does not know stay the player's");
    }

    // OK's own steps on a dialog whose naming code is recorded: trimmed names, the dialog's check,
    // then its code for each name; and the dialog's own code is what the answer runs.
    private static void CheckNamingApply()
    {
        RegressionNamingDialog dialog = Naming<RegressionNamingDialog>("  Chicos de Guerra ", " La Ciudadela  ");
        string[] names = (string[])Invoke("RiMCP.Command.NamingDialogs", "Apply", dialog);
        Check(names.SequenceEqual(new[] { "Chicos de Guerra", "La Ciudadela" }), "OK trims the names: " + string.Join("|", names));
        Check(dialog.Given.SequenceEqual(new[] { "faction:Chicos de Guerra", "settlement:La Ciudadela" }), "OK names the faction, then the settlement, with the dialog's own code: " + string.Join("|", dialog.Given));
        RegressionNamingDialog refused = Naming<RegressionNamingDialog>("Guerra!", "La Ciudadela");
        ExpectCommandError(409, () => Invoke("RiMCP.Command.NamingDialogs", "Apply", refused));
        Check(refused.Given.Count == 0, "names the dialog's check refuses name nothing");
        Delegate own = (Delegate)Invoke("RiMCP.Command.NamingDialogs", "OwnCode", dialog);
        Delegate game = (Delegate)Invoke("RiMCP.Command.NamingDialogs", "OwnCode", Naming<Dialog_NamePlayerFaction>("x", null));
        Check(own != null && own.Method.DeclaringType == typeof(RegressionNamingDialog) && game != null && game.Method.DeclaringType == typeof(Dialog_NamePlayerFaction), "an answer runs the dialog's own naming code, a mod's included");
    }

    // Through answer_dialog: the names a naming dialog asks for are all needed, are checked before
    // anything is typed or pressed, and are typed in before OK.
    private static void CheckNamingAnswers()
    {
        object spec = Tool("answer_dialog");
        Check(new[] { "factionName", "settlementName" }.All(Field<string[]>(spec, "BodyKeys").Contains)
            && new[] { "factionName", "settlementName" }.All(name => (string)((Dictionary<string, object>)ToolProperties(spec)[name])["type"] == "string"), "answer_dialog takes the names as strings in its body");
        Type runner = mod.GetType("RiMCP.Command.Interactions", true);
        runner.GetMethod("Reset", Static).Invoke(null, null);
        try
        {
            var fake = new FakeDialog { Options = new List<string[]> { new[] { "ok", "0", "OK", null } } };
            object adapter = FakeAdapter(fake);
            var typed = new Dictionary<string, string>();
            Action<string, object> set = (name, value) => adapter.GetType().GetField(name).SetValue(adapter, value);
            set("Kind", "naming");
            set("NameFields", (Func<List<string>>)(() => new List<string> { "factionName", "settlementName" }));
            set("Names", (Func<object>)(() => new object[0]));
            set("NameRefusal", (Func<string, string, string>)((field, name) => name.Trim().Length == 0 ? "The dialog refuses the empty " + field + "." : null));
            set("SetName", (Action<string, string>)((field, name) => typed[field] = name));
            object dialog = runner.GetMethod("Start", Static).Invoke(null, new object[] { "dismiss_dialog", "Dialog_NamePlayerFactionAndSettlement", adapter, null, null });
            Func<object, string, object> answer = (interaction, fields) => Invoke("RiMCP.Command.DecisionCommandService", "AnswerDialog",
                Request("/v1/interactions/" + Field<string>(interaction, "Id") + "/answer", "POST", "{\"page\":" + Field<int>(interaction, "Page") + fields + "}"), Route("interactionId", Field<string>(interaction, "Id")));
            ExpectCommandError(400, () => answer(dialog, ",\"option\":\"ok\",\"factionName\":\"Chicos de Guerra\""));
            ExpectCommandError(409, () => answer(dialog, ",\"option\":\"ok\",\"factionName\":\"Chicos de Guerra\",\"settlementName\":\"  \""));
            ExpectCommandError(400, () => answer(dialog, ",\"cancel\":true,\"factionName\":\"Chicos de Guerra\""));
            Check(typed.Count == 0 && fake.Chosen.Count == 0, "nothing is typed or pressed before the names pass");
            object response = answer(dialog, ",\"option\":\"ok\",\"factionName\":\"Chicos de Guerra\",\"settlementName\":\" La Ciudadela \"");
            var json = Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
            Check((int)response.GetType().GetField("StatusCode").GetValue(response) == 200 && fake.Chosen.SequenceEqual(new[] { "ok" }), "the names answer the dialog with OK");
            Check(typed["factionName"] == "Chicos de Guerra" && typed["settlementName"] == " La Ciudadela ", "the names are typed in as given, before OK");
            Check((string)((Dictionary<string, object>)Data(json)["names"])["settlementName"] == "La Ciudadela", "the reply gives the names as OK takes them");

            var plain = new FakeDialog();
            object other = runner.GetMethod("Start", Static).Invoke(null, new object[] { "dismiss_dialog", "Dialog_NodeTree", FakeAdapter(plain), null, null });
            ExpectCommandError(400, () => answer(other, ",\"option\":\"1\",\"factionName\":\"Chicos de Guerra\""));
            Check(plain.Chosen.Count == 0, "a dialog that asks for no names refuses them");
        }
        finally
        {
            runner.GetMethod("Reset", Static).Invoke(null, null);
        }
    }

    // get_def gives what a research project needs to start from its def, and with a colony which
    // requirements are unmet; set_research_project names them. The game's checks read the active
    // expansions, which this harness does not load, so each check is replaced.
    private static void CheckResearchRequirements()
    {
        var probe = new ResearchProjectDef { defName = "MechtechProbe", label = "mechtech probe", baseCost = 100f, description = "Needs a mechanitor", requiresMechanitor = true };
        DefDatabase<ResearchProjectDef>.Add(probe);
        var research = (Dictionary<string, object>)Data(Call("DefReadService", "GetDef", "/v1/defs/MechtechProbe?kind=research", "defName", "MechtechProbe"))["research"];
        Check((bool)research["requiresMechanitor"] && !research.ContainsKey("canStartNow") && !research.ContainsKey("startRequirements"), "the def says it needs a mechanitor, and without a colony nothing is unmet: " + Json.Serialize(research));
        var alphaRow = (Dictionary<string, object>)Data(Call("DefReadService", "GetDef", "/v1/defs/RegressionAlpha?kind=research", "defName", "RegressionAlpha"))["research"];
        Check(!(bool)alphaRow["requiresMechanitor"], "other research needs no mechanitor");

        Type requirementType = mod.GetType("RiMCP.Read.ResearchRequirement", true);
        Array all = (Array)mod.GetType("RiMCP.Read.ResearchRequirements", true).GetField("All", Static).GetValue(null);
        FieldInfo met = requirementType.GetField("Met");
        string[] kinds = all.Cast<object>().Select(each => Field<string>(each, "Kind")).ToArray();
        Check(kinds.SequenceEqual(new[] { "prerequisitesUnfinished", "techprintsMissing", "missingResearchBench", "noMechanitor", "notStudied", "undiscovered", "gravEngineNotInspected" }), "every check CanStartNow makes, in its order: " + string.Join(", ", kinds));
        object[] saved = all.Cast<object>().Select(each => met.GetValue(each)).ToArray();
        ResearchProjectDef alpha = DefDatabase<ResearchProjectDef>.GetNamed("RegressionAlpha");
        Game game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
        game.researchManager = new ResearchManager();
        Current.Game = game;
        try
        {
            foreach (object requirement in all)
            {
                met.SetValue(requirement, Field<string>(requirement, "Kind") == "noMechanitor" ? (Func<ResearchProjectDef, bool>)(project => !project.requiresMechanitor) : project => true);
            }
            IList unmet = (IList)Invoke("RiMCP.Read.ResearchRequirements", "Unmet", probe);
            Check(unmet.Count == 1 && (string)((Dictionary<string, object>)unmet[0])["kind"] == "noMechanitor", "the unmet requirement is the mechanitor");
            Check(((IList)Invoke("RiMCP.Read.ResearchRequirements", "Unmet", alpha)).Count == 0, "research with every requirement met has none unmet");
            string message = null;
            try
            {
                Invoke("RiMCP.Command.ResearchCommandService", "SetCurrent", Request("/v1/research/current", "PUT", "{\"projectDefName\":\"MechtechProbe\"}"), Route());
            }
            catch (Exception e)
            {
                Check(e.GetType().FullName == "RiMCP.Command.CommandException" && (int)e.GetType().GetField("StatusCode").GetValue(e) == 409, "the refusal is a 409: " + e);
                message = e.Message;
            }
            Check(message != null && message.Contains("mechanitor") && message.StartsWith("Mechtech probe"), "set_research_project names the unmet requirement: " + message);
            var row = (Dictionary<string, object>)((Dictionary<string, object>)Invoke("RiMCP.Read.DefReadService", "SerializeDef", probe, Detail("Full")))["research"];
            object[] requirements = (object[])row["startRequirements"];
            Check(!(bool)row["canStartNow"] && requirements.Length == 1 && (string)((Dictionary<string, object>)requirements[0])["kind"] == "noMechanitor", "get_def lists what keeps it from starting with a colony");
        }
        finally
        {
            for (int i = 0; i < saved.Length; i++) met.SetValue(all.GetValue(i), saved[i]);
            Current.Game = null;
        }
    }

    private static object FireAt(object observation, int level, string detail)
    {
        observation.GetType().GetField("FireLevel").SetValue(observation, level);
        observation.GetType().GetField("Fire").SetValue(observation, detail);
        return observation;
    }

    private static void CheckFireStops()
    {
        object game = new object();
        object atStart = AdvanceRun(game, FireAt(Observation(game, 100, TimeSpeed.Superfast), 1, "2 cells"), null);
        Step(atStart, FireAt(Observation(game, 110, TimeSpeed.Superfast), 1, "5 cells"));
        Check(Field<string>(atStart, "Status") == "running", "a fire already burning at the start does not stop the run");
        Step(atStart, FireAt(Observation(game, 120, TimeSpeed.Superfast), 2, "12 cells"));
        object grew = Field<object>(atStart, "StoppedBy");
        Check(Field<string>(atStart, "Status") == "stopped" && Field<string>(grew, "Kind") == "fire" && Field<string>(grew, "Detail") == "12 cells", "a fire growing past the next size stops the run");

        object run = AdvanceRun(game, FireAt(Observation(game, 100, TimeSpeed.Superfast), 1, "1 cell"), null);
        Step(run, Observation(game, 110, TimeSpeed.Superfast));
        Check(Field<string>(run, "Status") == "running", "a fire going out does not stop the run");
        Step(run, FireAt(Observation(game, 120, TimeSpeed.Superfast), 1, "1 cell"));
        Check(Field<string>(run, "Status") == "stopped" && Field<string>(Field<object>(run, "StoppedBy"), "Kind") == "fire", "a new fire stops the run by default");

        MethodInfo level = mod.GetType("RiMCP.Command.AdvanceRun", true).GetMethod("FireLevel", Static);
        int[] levels = new[] { 0, 1, 9, 10, 49, 50, 112 }.Select(cells => (int)level.Invoke(null, new object[] { cells })).ToArray();
        Check(levels.SequenceEqual(new[] { 0, 1, 1, 2, 2, 3, 3 }), "fire sizes are 1, 10, and 50 cells: " + string.Join(",", levels));
    }

    private static object Hungry(string id, int starvation, bool stuck = false)
    {
        return New("ColonistState", "Id", id, "Name", id, "Starvation", starvation, "Hunger", starvation == 0 ? null : "hunger at Starving", "Stuck", stuck, "StuckDetail", stuck ? "cannot reach any bed or food from 3,4 for 1.0 in-game hours" : null);
    }

    private static void CheckColonistStops()
    {
        object game = new object();
        object run = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Hungry("A", 1), Hungry("B", 0), Hungry("C", 0, true) }, new object[0]), null);
        Step(run, Observation(game, 110, TimeSpeed.Superfast, null, new[] { Hungry("A", 1), Hungry("B", 0), Hungry("C", 0, true) }, new object[0]));
        Check(Field<string>(run, "Status") == "running", "a colonist already starving or stuck at the start does not stop the run");
        Step(run, Observation(game, 120, TimeSpeed.Superfast, null, new[] { Hungry("A", 2), Hungry("B", 0), Hungry("C", 0, true) }, new object[0]));
        object worse = Field<object>(run, "StoppedBy");
        Check(Field<string>(run, "Status") == "stopped" && Field<string>(worse, "Kind") == "starving" && Field<string>(worse, "PawnId") == "A", "malnutrition reaching a worse stage stops the run");

        object trapped = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Hungry("B", 0) }, new object[0]), null);
        Step(trapped, Observation(game, 110, TimeSpeed.Superfast, null, new[] { Hungry("B", 0, true) }, new object[0]));
        object stuck = Field<object>(trapped, "StoppedBy");
        Check(Field<string>(trapped, "Status") == "stopped" && Field<string>(stuck, "Kind") == "stuck" && Field<string>(stuck, "Detail").Contains("cannot reach"), "a colonist becoming stuck stops the run");

        object unwatched = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Hungry("B", 0) }, new object[0]), new string[0]);
        Step(unwatched, Observation(game, 110, TimeSpeed.Superfast, null, new[] { Hungry("B", 1) }, new object[0]));
        Check(Field<string>(unwatched, "Status") == "running" && Events(unwatched).SequenceEqual(new[] { "starving" }), "starving is recorded even when it is not a stop");
    }

    private static void CheckStuckTimer()
    {
        object timer = New("StuckTimer");
        MethodInfo note = timer.GetType().GetMethod("Note");
        Func<int, bool, bool> check = (tick, trapped) => (bool)note.Invoke(timer, new object[] { tick, trapped, "cannot reach any bed or food from 3,4" });
        bool early = false;
        for (int tick = 1000; tick < 3500; tick += 250) early |= check(tick, true);
        Check(!early, "less than an hour trapped is not stuck");
        Check(check(3500, true) && Field<string>(timer, "Detail") == "cannot reach any bed or food from 3,4 for 1.0 in-game hours", "an hour trapped is stuck: " + Field<string>(timer, "Detail"));
        Check(!check(3750, false) && !check(4000, true), "able to reach a bed or food, or asleep, drafted, or downed, starts it over");
        Check(!check(9000, true) && Field<int>(timer, "Since") == 9000, "a gap longer than the checks during a run starts it over");
        Check(!check(8000, true) && Field<int>(timer, "Since") == 8000, "time going back starts it over");
    }

    private static void CheckFireEpisode()
    {
        object watch = New("FireWatch");
        MethodInfo note = watch.GetType().GetMethod("Note");
        Func<int, int, int> level = (tick, cells) => (int)note.Invoke(watch, new object[] { tick, cells });
        int[] fighting = new[] { level(100, 1), level(110, 12), level(120, 8), level(130, 11), level(140, 0), level(150, 1) };
        Check(fighting.SequenceEqual(new[] { 1, 2, 2, 2, 2, 2 }), "a fire shrinking and growing again, or flickering out, keeps the highest size reached: " + string.Join(",", fighting));
        Check(level(160, 60) == 3, "the same fire reaching the next size is a step up");
        Check(level(200, 0) == 3 && level(1199, 0) == 3, "a fire just out is still the same episode");
        Check(level(1200, 0) == 0 && level(1300, 1) == 1, "once it has been out a while, a new fire starts a new episode");
    }

    private static void CheckStuckTargets()
    {
        MethodInfo nearest = mod.GetType("RiMCP.Command.StuckTimer", true).GetMethod("Nearest").MakeGenericMethod(typeof(int));
        Func<int, object> place = target => target >= 100 ? null : (object)(target / 10);
        Func<int, float> distance = target => target % 100;
        var picked = (List<int>)nearest.Invoke(null, new object[] { new[] { 15, 11, 23, 37, 21, 105, 104 }, place, distance, 10 });
        Check(picked.SequenceEqual(new[] { 104, 105, 11, 21, 37 }), "one target per place, nearest first, and targets with no place each tried: " + string.Join(",", picked));
        var capped = (List<int>)nearest.Invoke(null, new object[] { Enumerable.Range(0, 50).Select(i => i * 10).ToArray(), place, distance, 24 });
        Check(capped.Count == 24, "at most the cap: " + capped.Count);
    }

    private static void CheckStopConditions()
    {
        Type run = mod.GetType("RiMCP.Command.AdvanceRun", true);
        string[] conditions = (string[])run.GetField("Conditions").GetValue(null);
        string[] defaults = (string[])run.GetField("DefaultStopOn").GetValue(null);
        Check(new[] { "fire", "starving", "stuck", "bleedingCritical" }.All(defaults.Contains) && conditions.Except(defaults).SequenceEqual(new[] { "letter" }), "every condition but letter stops by default: " + string.Join(", ", defaults));
        Check(Array.IndexOf(conditions, "bleedingCritical") == Array.IndexOf(conditions, "death") + 1, "bleeding to death outranks every other stop but a death");
        var stopOn = (Dictionary<string, object>)ToolProperties(Tool("advance_time"))["stopOn"];
        string[] offered = ((IEnumerable)((Dictionary<string, object>)stopOn["items"])["enum"]).Cast<string>().ToArray();
        Check(offered.SequenceEqual(conditions), "the schema offers exactly the run's conditions: " + string.Join(", ", offered));
        Check((string)Invoke("RiMCP.Command.TimeCommandService", "ParseCondition", " Stuck ") == "stuck", "conditions parse by name, trimmed and case-insensitively");
    }

    private static object BleedingOf(float rate, int? ticksUntilDeath)
    {
        return Invoke("RiMCP.Read.Bleeding", "From", rate, ticksUntilDeath);
    }

    private static void CheckBleedingReads()
    {
        Check(BleedingOf(0.01f, 1000) == null && BleedingOf(0f, null) == null, "at 1% a day or less the Health tab shows no bleeding");
        object fast = BleedingOf(0.45f, 7250);
        Check(Math.Abs(Field<float>(fast, "RatePerDay") - 0.45f) < 1e-6 && Field<float?>(fast, "HoursUntilDeath") == 2.9f, "hours are the game's ticks until death over 2,500");
        Check((double)fast.GetType().GetProperty("HoursDto").GetValue(fast) == 2.9 && (double)fast.GetType().GetProperty("RateDto").GetValue(fast) == 0.45, "reads round the hours and the rate");
        Check((string)fast.GetType().GetMethod("Describe").Invoke(fast, null) == "2.9 in-game hours until death by blood loss, bleeding 45% a day", "the detail names the hours and the rate: " + fast.GetType().GetMethod("Describe").Invoke(fast, null));
        object deathless = BleedingOf(0.8f, null);
        Check(deathless != null && Field<float?>(deathless, "HoursUntilDeath") == null && deathless.GetType().GetProperty("HoursDto").GetValue(deathless) == null, "a pawn blood loss cannot kill bleeds with no time to death");
        Check(Field<float?>(BleedingOf(0.5f, int.MaxValue), "HoursUntilDeath") == null, "the game's no-death answer is no time");
        Check(Invoke("RiMCP.Read.Bleeding", "Of", new Pawn()) == null, "a pawn without health is not bleeding");

        object slow = BleedingOf(0.2f, 50000);
        object soon = BleedingOf(0.3f, 2500);
        object sameSoonFaster = BleedingOf(0.9f, 2500);
        MethodInfo urgent = mod.GetType("RiMCP.Read.Bleeding", true).GetMethod("MostUrgentFirst").MakeGenericMethod(typeof(string));
        var rows = new Dictionary<string, object> { { "slow", slow }, { "deathless", deathless }, { "soon", soon }, { "faster", sameSoonFaster } };
        Type selector = typeof(Func<,>).MakeGenericType(typeof(string), mod.GetType("RiMCP.Read.Bleeding", true));
        ParameterExpression key = Expression.Parameter(typeof(string), "key");
        Delegate lookup = Expression.Lambda(selector, Expression.Convert(Expression.Property(Expression.Constant(rows), "Item", key), mod.GetType("RiMCP.Read.Bleeding", true)), key).Compile();
        var ordered = (List<string>)urgent.Invoke(null, new object[] { rows.Keys.ToArray(), lookup });
        Check(ordered.SequenceEqual(new[] { "faster", "soon", "slow", "deathless" }), "soonest death first, then fastest bleeding, and those it cannot kill last: " + string.Join(",", ordered));
    }

    private static void CheckGuestFacts()
    {
        const string type = "RiMCP.Read.GuestFacts";
        Check((float)Invoke(type, "ShownResistance", 0.02f) == 0.1f && (float)Invoke(type, "ShownResistance", 3.25f) == 3.25f && (float)Invoke(type, "ShownResistance", 0f) == 0f && (float)Invoke(type, "ShownResistance", -1f) == 0f, "resistance reads as the tab shows it: at least 0.1 while above 0, 0 otherwise");
        Check((string)Invoke(type, "Status", true, false, true) == "prisoner" && (string)Invoke(type, "Status", false, true, false) == "slave" && (string)Invoke(type, "Status", false, false, true) == "guest" && (string)Invoke(type, "Status", false, false, false) == "none", "status is prisoner, slave, guest or none");
        Check((string)Invoke(type, "RecruitState", false, true, 2f) == "notRecruitable" && (string)Invoke(type, "RecruitState", true, true, 2f) == "resistanceRemaining" && (string)Invoke(type, "RecruitState", true, true, 0f) == "readyToRecruit" && (string)Invoke(type, "RecruitState", true, false, 0f) == "byChance", "recruit state follows the flag, then resistance");
        Check((string)Invoke(type, "RecruitMethod", true) == "chance" && (string)Invoke(type, "RecruitMethod", false) == "resistance", "wild men are recruited by chance, humans by resistance");

        // Applies(humanlike, colonist, prisoner, slave, hosted, downed, willJoin)
        Check((bool)Invoke(type, "Applies", true, false, false, false, false, true, false), "a downed visitor has a guest object");
        Check((bool)Invoke(type, "Applies", true, false, false, false, false, false, true), "a pawn who would join if helped has one");
        Check((bool)Invoke(type, "Applies", true, false, true, false, true, false, false), "a prisoner has one");
        Check((bool)Invoke(type, "Applies", true, false, false, true, false, false, false), "a colony slave (role slave, no host faction) has one");
        Check((bool)Invoke(type, "Applies", true, false, false, false, true, false, false), "a guest another faction hosts has one");
        Check(!(bool)Invoke(type, "Applies", true, true, false, false, false, true, true), "a colonist has none, downed or not");
        Check(!(bool)Invoke(type, "Applies", false, false, false, false, false, true, false), "an animal has none");
        Check(!(bool)Invoke(type, "Applies", true, false, false, false, false, false, false), "a standing visitor with no host has none");

        // JoinAfterRescue(humanlike, prisoner, leftAfterRescue, factionAllows, unsafeWeather)
        Check((string)Invoke(type, "JoinAfterRescue", true, false, false, false, true, false) == "chance", "a pawn with no faction joins after a rescue by a 50% roll");
        Check((string)Invoke(type, "JoinAfterRescue", true, false, false, false, true, true) == "certain", "unsafe weather makes the roll certain");
        Check((string)Invoke(type, "JoinAfterRescue", true, false, false, false, false, true) == "never", "a faction without rescueesCanJoin never lets its pawn join, whatever the weather");
        Check((string)Invoke(type, "JoinAfterRescue", true, false, false, true, true, false) == "never" && (string)Invoke(type, "JoinAfterRescue", true, false, true, false, true, false) == "never" && (string)Invoke(type, "JoinAfterRescue", false, false, false, false, true, false) == "never", "one who left after a rescue, a prisoner and a non-humanlike never join");
        Check((string)Invoke(type, "JoinAfterRescue", true, true, false, false, true, true) == "never", "a factionless baby never joins after a rescue, even in unsafe weather");
        Check((string)Invoke(type, "JoinOption", true, false) == "offerHelp" && (string)Invoke(type, "JoinOption", true, true) == "freePrisoner" && Invoke(type, "JoinOption", false, false) == null, "the float menu says Offer help, or Free prisoner for a held pawn, only when the pawn would join");
        Check((bool)Invoke(type, "CaptureOffered", true, false, true, true) && !(bool)Invoke(type, "CaptureOffered", true, true, true, true) && !(bool)Invoke(type, "CaptureOffered", false, false, true, true) && !(bool)Invoke(type, "CaptureOffered", true, false, false, true) && !(bool)Invoke(type, "CaptureOffered", true, false, true, false), "capture is offered for a downed pawn the game lets one capture who is not our prisoner already");
        Check(Invoke(type, "Of", new Pawn(), "prisoner") == null, "a pawn without a guest tracker has none");

        // Role logic: a colony slave is also in the game's free colonist list, and is still a slave.
        const string service = "RiMCP.Read.PawnReadService";
        Check((string)Invoke(service, "Classify", false, true, true, false, false, true, false) == "slave", "a colony slave in the colonist list is a slave, not a colonist");
        Check((string)Invoke(service, "Classify", false, false, true, false, false, true, false) == "colonist" && (string)Invoke(service, "Classify", true, true, true, false, false, true, false) == "hostile", "colonists are colonists and a hostile slave is hostile");
        Check((string)Invoke(service, "Classify", false, false, false, true, false, false, true) == "prisoner" && (string)Invoke(service, "Classify", false, false, false, false, false, false, true) == "guest" && (string)Invoke(service, "Classify", false, false, false, false, true, true, false) == "colonyAnimal", "prisoners, visitors and colony animals keep their roles");

        Check((bool)Invoke(service, "IsColonyPerson", "colonist") && (bool)Invoke(service, "IsColonyPerson", "slave") && !(bool)Invoke(service, "IsColonyPerson", "prisoner") && !(bool)Invoke(service, "IsColonyPerson", "hostile"), "the advance watch counts colonists and slaves, including carried ones, and not prisoners or hostiles");
        Check((bool)Invoke(service, "MatchesFilter", "colonists", "slave") && (bool)Invoke(service, "MatchesFilter", "colonist", "slave") && (bool)Invoke(service, "MatchesFilter", "colonists", "colonist"), "filter colonists returns the colony's people, slaves included");
        Check((bool)Invoke(service, "MatchesFilter", "slaves", "slave") && !(bool)Invoke(service, "MatchesFilter", "slaves", "colonist") && !(bool)Invoke(service, "MatchesFilter", "colonists", "prisoner") && (bool)Invoke(service, "MatchesFilter", "core", "slave"), "filter slaves returns slaves only, colonists leave out prisoners, core keeps slaves");

        string pawn = Field<string>(Tool("get_pawn"), "Description");
        foreach (string term in new[] { "`willJoinIfRescued`", "`joinAfterRescue`", "`joinOption`", "`captureOffered`", "`recruitState`", "`recruitAttemptsOn`", "`resistance`", "`slaveInteractionMode`", "`suppression`", "rescueesCanJoin", "Offer help", "no recruit chance", "twice a day", "Attempt to recruit" })
        {
            Check(pawn.Contains(term), "get_pawn documents " + term);
        }
        Check(Field<string>(Tool("list_pawns"), "Description").Contains("`guest` object") && Field<string>(Tool("list_pawns"), "Description").Contains("slaves included"), "list_pawns says it carries the guest object and that colonists include slaves");
        Check(pawn.Contains("now") && pawn.Contains("A baby never joins"), "get_pawn says certain is the weather now and that a baby never joins");
    }

    private static int Free(bool humanlike, float maxBody, bool deathrest, string ownerType, bool inCell, bool medical, int slots, int owners, int occupants)
    {
        return (int)Invoke("RiMCP.Read.BedFacts", "FreeSlots", humanlike, maxBody, deathrest, ownerType, inCell, medical, slots, owners, occupants);
    }

    private static void CheckBedFacts()
    {
        const float big = 9999f;
        Check(Free(true, big, false, "colonist", false, false, 1, 0, 0) == 1 && Free(true, big, false, "colonist", false, false, 1, 1, 0) == 0, "a single colonist bed is free until it has an owner");
        Check(Free(true, big, false, "colonist", false, false, 2, 0, 0) == 1, "an unowned double bed takes a newcomer colonist in one slot, the other is for a lover");
        Check(Free(true, big, false, "colonist", false, false, 2, 1, 0) == 0, "a partly owned double bed is open to a lover of its owner, so none for a newcomer");
        Check(Free(true, big, false, "colonist", false, false, 1, 0, 1) == 0, "an occupied bed has no free slot");
        Check(Free(true, big, false, "prisoner", true, false, 2, 1, 0) == 1 && Free(true, big, false, "prisoner", true, false, 2, 0, 0) == 2, "a double prison bed takes prisoners in every slot with no owner");
        Check(Free(true, big, false, "slave", false, false, 2, 1, 0) == 1, "a slave bed takes slaves in slots with no owner");
        Check(Free(true, big, false, "prisoner", false, false, 1, 0, 0) == 0, "a prisoner bed outside a prison cell is unusable");
        Check(Free(true, 0.5f, false, "colonist", false, false, 1, 0, 0) == 0, "a crib is no bed for an adult");
        Check(Free(true, big, true, "colonist", false, false, 1, 0, 0) == 0, "a deathrest casket gives an ordinary newcomer none");
        Check(Free(true, big, false, "colonist", false, true, 1, 0, 0) == 1 && Free(true, big, false, "colonist", false, true, 1, 0, 1) == 0, "a medical bed is free when no patient lies in it");
        Check(Free(true, big, false, "colonist", false, true, 2, 2, 0) == 2, "a medical bed's free slots ignore owners");
        Check(Free(false, big, false, "animal", false, false, 1, 0, 0) == 1 && Free(false, big, false, "animal", false, false, 1, 0, 1) == 0, "an animal bed counts free by occupant, not as a colonist bed");
        Check(Free(true, big, false, "colonist", false, false, 1, 3, 0) == 0, "free slots never go below 0");

        string buildings = Field<string>(Tool("list_buildings"), "Description");
        foreach (string term in new[] { "forPrisoners", "freeSlots", "forBabies", "inPrisonCell", "deathrest", "{ids:{id,loadId}, name, label}", "lover" })
        {
            Check(buildings.Contains(term), "list_buildings documents " + term);
        }
        Check(Field<string>(Tool("get_building"), "Description").Contains("`bed` object"), "get_building says a bed has the bed object");
    }

    private static object Bleeder(string id, bool critical)
    {
        return New("ColonistState", "Id", id, "Name", id, "Bleeding", true, "BleedingCritical", critical, "BleedingDetail", critical ? "5.9 in-game hours until death by blood loss, bleeding 45% a day" : null);
    }

    private static void CheckBleedingStops()
    {
        object game = new object();
        object atStart = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Bleeder("A", true), Bleeder("B", false) }, new object[0]), null);
        Step(atStart, Observation(game, 110, TimeSpeed.Superfast, null, new[] { Bleeder("A", true), Bleeder("B", false) }, new object[0]));
        object stoppedBy = Field<object>(atStart, "StoppedBy");
        Check(Field<string>(atStart, "Status") == "stopped" && Field<string>(stoppedBy, "Kind") == "bleedingCritical" && Field<string>(stoppedBy, "PawnId") == "A" && Field<string>(stoppedBy, "Detail").StartsWith("5.9 in-game hours"),
            "a critical bleeding not reported yet stops the run on its first frame, even when it was critical at the start, naming the colonist and the hours");

        object both = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, new[] { Colonist("C") }, new object[0]), null);
        object downedAndCritical = Bleeder("C", true);
        downedAndCritical.GetType().GetField("Downed").SetValue(downedAndCritical, true);
        Step(both, Observation(game, 110, TimeSpeed.Superfast, null, new[] { downedAndCritical }, new object[0]));
        Check(Field<string>(Field<object>(both, "StoppedBy"), "Kind") == "bleedingCritical" && Events(both).SequenceEqual(new[] { "bleedingCritical", "downed", "injured" }), "bleeding to death is the cause over going down in the same frame: " + string.Join(", ", Events(both)));

        // What the runner does each frame: each colonist's bleeding through the watch, and the
        // frame's events back into it.
        object watch = New("BleedingWatch");
        MethodInfo pending = watch.GetType().GetMethod("Pending");
        MethodInfo reported = watch.GetType().GetMethod("Reported");
        Func<float?, object[]> colonists = hours => new[] { Bleeder("A", (bool)pending.Invoke(watch, new object[] { "A", hours })) };
        Action<object, int, float?> frame = (run, tick, hours) => reported.Invoke(watch, new[] { run.GetType().GetMethod("Step").Invoke(run, new[] { Observation(game, tick, TimeSpeed.Superfast, null, colonists(hours), new object[0]) }) });

        // A fight: each short run ends before a 250-tick check would come round, and the bleeding
        // turns critical between runs.
        object fight = AdvanceRun(game, Observation(game, 100, TimeSpeed.Superfast, null, colonists(8f), new object[0]), null);
        frame(fight, 110, 7.9f);
        Check(Field<string>(fight, "Status") == "running", "eight hours left is not critical");
        object next = AdvanceRun(game, Observation(game, 300, TimeSpeed.Superfast, null, colonists(5.5f), new object[0]), null);
        frame(next, 301, 5.5f);
        Check(Field<string>(next, "Status") == "stopped" && Field<string>(Field<object>(next, "StoppedBy"), "Kind") == "bleedingCritical", "a bleeding that turned critical between runs stops the next run at once, not never");
        object after = AdvanceRun(game, Observation(game, 400, TimeSpeed.Superfast, null, colonists(5.4f), new object[0]), null);
        frame(after, 410, 7f);
        frame(after, 420, 4f);
        Check(Field<string>(after, "Status") == "running", "once reported, the same bleeding does not stop a run again, even when tending some wounds buys time and it turns critical again");
        frame(after, 430, null);
        frame(after, 440, 5f);
        Check(Field<string>(after, "Status") == "stopped" && Field<string>(Field<object>(after, "StoppedBy"), "Kind") == "bleedingCritical", "once they stop bleeding, bleeding again stops a run again");

        object unwatched = AdvanceRun(game, Observation(game, 500, TimeSpeed.Superfast, null, colonists(null), new object[0]), new string[0]);
        frame(unwatched, 510, 3f);
        frame(unwatched, 520, 2f);
        Check(Field<string>(unwatched, "Status") == "running" && Events(unwatched).SequenceEqual(new[] { "bleedingCritical" }), "a bleeding is recorded once even when it is not a stop: " + string.Join(", ", Events(unwatched)));
        Check(!(bool)pending.Invoke(watch, new object[] { "D", null }) && !(bool)pending.Invoke(watch, new object[] { "E", 6f }) && (bool)pending.Invoke(watch, new object[] { "F", 5.99f }),
            "under six hours is critical, six or more is not, and a colonist blood loss cannot kill never is");
    }

    private static T Blank<T>()
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    // prepare_gravship_launch: declared and validated, built on the game's own window, and, above all,
    // unable to begin the launch.
    private static void CheckGravshipLaunch()
    {
        const string Service = "RiMCP.Command.GravshipLaunchService";
        object spec = Tool("prepare_gravship_launch");
        Check(Field<string>(spec, "HandlerId") == "prepare-gravship-launch" && Field<string>(spec, "Group") == "pawnControl" && Field<string>(spec, "Method") == "POST"
            && Field<string>(spec, "PathTemplate") == "/v1/things/{thingId}/gravship-launch", "prepare_gravship_launch is a POST on the console's gravship-launch route, in pawn control");
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        Delegate handler = handlers["prepare-gravship-launch"] as Delegate;
        Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == "GravshipLaunchService.Prepare", "prepare_gravship_launch is handled by GravshipLaunchService.Prepare");
        string[] bodyKeys = Field<string[]>(spec, "BodyKeys");
        Check(bodyKeys.Take(8).SequenceEqual(new[] { "mapId", "pilotId", "copilotId", "crewIds", "forceVisitorsToLeave", "boardColonyAnimals", "boardColonyMechanoids", "requestId" }) && bodyKeys.Contains("expectedLoadId") && !bodyKeys.Contains("thingId"), "the body carries the seats, the checkboxes and the retry id, guarded by the load id, and not the console, which is in the path: " + string.Join(",", bodyKeys));
        Dictionary<string, object> schema = Field<Dictionary<string, object>>(spec, "InputSchema");
        Check(((string[])schema["required"]).SequenceEqual(new[] { "thingId", "pilotId" }), "the console and a pilot are the required fields");
        Dictionary<string, object> properties = ToolProperties(spec);
        Check(new[] { "thingId", "pilotId", "copilotId", "crewIds", "forceVisitorsToLeave", "boardColonyAnimals", "boardColonyMechanoids" }.All(properties.ContainsKey), "every input is in the schema");
        Check((string)((Dictionary<string, object>)properties["crewIds"])["type"] == "array" && (string)((Dictionary<string, object>)properties["boardColonyAnimals"])["type"] == "boolean", "crewIds is a list and the checkboxes are booleans");
        Check((bool)Field<Dictionary<string, object>>(spec, "Annotations")["readOnlyHint"] == false, "it is a command");
        string description = Field<string>(spec, "Description");
        Check(description.Contains("NEVER BEGINS THE LAUNCH") && description.Contains("Begin") && description.Contains("already open"), "the description says it never begins the launch, and what it does with an open window");

        // Refused before anything touches the game.
        Action<string> prepare = body => Invoke(Service, "Prepare", Request("/v1/things/Thing_1/gravship-launch", "POST", body), Route("thingId", "Thing_1"));
        ExpectCommandError(400, () => prepare("{}"));
        ExpectCommandError(400, () => prepare("{\"pilotId\":\"  \"}"));
        ExpectCommandError(400, () => prepare("{\"pilotId\":\"Human1\",\"copilotId\":\"Human1\"}"));
        ExpectCommandError(400, () => prepare("{\"pilotId\":\"Human1\",\"crewIds\":[\"Human2\",\"Human2\"]}"));
        ExpectCommandError(400, () => prepare("{\"pilotId\":\"Human1\",\"crewIds\":[\"Human2\",\"\"]}"));
        ExpectCommandError(400, () => prepare("{\"pilotId\":\"Human1\",\"crewIds\":\"Human2\"}"));
        ExpectCommandError(409, () => prepare("{\"pilotId\":\"Human1\",\"crewIds\":[\"Human2\"]}"));

        // Everything the tool reads or sets on the game's window is there in this game version.
        Check(((string[])mod.GetType("RiMCP.Command.GravshipLaunchWindow", true).GetMethod("Missing", Static).Invoke(null, null)).Length == 0, "the window's assignments, checkboxes, blocking issues, quality factors and the button's ritual are found by name");

        // The launch is the player's: nothing in the tool's code may reach the window's Start (its
        // Begin button and Enter key), the ritual's action callback, the ritual itself, or the takeoff.
        string[] forbiddenNames = { "Start", "OnAcceptKeyPressed", "TryExecuteOn", "InitiateTakeoff", "StartChoosingDestination", "StartChoosingDestination_NewTemp", "DoButtonRow", "InnerStart", "action", "ConsumeFuel", "Notify_PressedAccept", "PreLaunchConfirmation" };
        const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        List<string> reached = new List<string>();
        foreach (string typeName in new[] { Service, "RiMCP.Command.GravshipLaunchWindow" })
        {
            foreach (Type type in WithNested(mod.GetType(typeName, true)))
            {
                foreach (MethodBase method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
                {
                    foreach (object touched in Touched(method))
                    {
                        string name = touched is string ? (string)touched : ((MemberInfo)touched).Name;
                        Type owner = touched is MemberInfo ? ((MemberInfo)touched).DeclaringType : null;
                        bool forbidden = forbiddenNames.Contains(name) && (owner == null || owner.Assembly != mod)
                            || owner != null && (typeof(RitualBehaviorWorker).IsAssignableFrom(owner) || typeof(LordJob_Ritual).IsAssignableFrom(owner) || owner == typeof(Building_GravEngine) || owner == typeof(Dialog_BeginRitual.ActionCallback));
                        if (forbidden)
                        {
                            reached.Add(type.Name + "." + method.Name + " reaches " + (owner == null ? "\"" + name + "\"" : owner.Name + "." + name));
                        }
                    }
                }
            }
        }
        Check(reached.Count == 0, "the tool must never begin the launch: " + string.Join("; ", reached.ToArray()));

        // Enter reaches Begin through WindowStack.Notify_PressedAccept, which asks closeOnAccept and
        // forceCatchAcceptAndCancelEventEvenIfUnfocused, so the tool must turn both off on its window.
        List<string> stored = WithNested(mod.GetType(Service, true))
            .SelectMany(type => type.GetMethods(All).Cast<MethodBase>()).SelectMany(Touched).OfType<FieldInfo>().Select(field => field.Name).ToList();
        Check(stored.Contains("closeOnAccept") && stored.Contains("forceCatchAcceptAndCancelEventEvenIfUnfocused"), "the tool turns off the window's Enter key (closeOnAccept) on the window it opens");
        Check(Field<string>(spec, "Description").Contains("by mouse only") && Field<string>(spec, "Description").Contains("crewIds"), "the description says Begin is by mouse only and what an omitted crewIds does");

        // The scan itself sees such a call, so it would catch one.
        MethodInfo sample = typeof(BeginProbe).GetMethod("Begins", BindingFlags.Static | BindingFlags.Public);
        Check(Touched(sample).OfType<MemberInfo>().Any(member => member.Name == "OnAcceptKeyPressed"), "the scan sees a call to a window's accept key handler");
    }

    // Only for the scan's own check: the kind of call the tool must never make.
    private static class BeginProbe
    {
        public static void Begins(Window window)
        {
            window.OnAcceptKeyPressed();
        }
    }

    private static IEnumerable<Type> WithNested(Type type)
    {
        yield return type;
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (Type inner in WithNested(nested))
            {
                yield return inner;
            }
        }
    }

    // Every method, field and string a method's code names, read from its IL, so a call is found
    // whether written out, run in a lambda, or looked up by name.
    private static IEnumerable<object> Touched(MethodBase method)
    {
        MethodBody body = method.GetMethodBody();
        if (body == null)
        {
            yield break;
        }
        byte[] il = body.GetILAsByteArray();
        Module module = method.Module;
        Type[] typeArguments = method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        Dictionary<ushort, System.Reflection.Emit.OpCode> codes = typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (System.Reflection.Emit.OpCode)field.GetValue(null)).ToDictionary(code => unchecked((ushort)code.Value));
        int at = 0;
        while (at < il.Length)
        {
            ushort value = il[at++];
            if (value == 0xFE)
            {
                value = (ushort)(0xFE00 | il[at++]);
            }
            System.Reflection.Emit.OpCode code = codes[value];
            int size;
            switch (code.OperandType)
            {
                case System.Reflection.Emit.OperandType.InlineNone: size = 0; break;
                case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                case System.Reflection.Emit.OperandType.ShortInlineI:
                case System.Reflection.Emit.OperandType.ShortInlineVar: size = 1; break;
                case System.Reflection.Emit.OperandType.InlineVar: size = 2; break;
                case System.Reflection.Emit.OperandType.InlineI8:
                case System.Reflection.Emit.OperandType.InlineR: size = 8; break;
                case System.Reflection.Emit.OperandType.InlineSwitch: size = 4 + 4 * BitConverter.ToInt32(il, at); break;
                default: size = 4; break;
            }
            int token = size == 4 ? BitConverter.ToInt32(il, at) : 0;
            if (code.OperandType == System.Reflection.Emit.OperandType.InlineMethod || code.OperandType == System.Reflection.Emit.OperandType.InlineField)
            {
                MemberInfo member = null;
                try
                {
                    member = code.OperandType == System.Reflection.Emit.OperandType.InlineMethod ? (MemberInfo)module.ResolveMethod(token, typeArguments, null) : module.ResolveField(token, typeArguments, null);
                }
                catch (ArgumentException)
                {
                }
                if (member != null)
                {
                    yield return member;
                }
            }
            else if (code.OperandType == System.Reflection.Emit.OperandType.InlineString)
            {
                yield return module.ResolveString(token);
            }
            at += size;
        }
    }

    // The launch window is the player's to begin: list_gizmos refuses its button for use_gizmo and
    // names the tool to use, and list_dialogs lists an open one as the player's, never dismissable.
    private static void CheckGravshipLaunchListings()
    {
        Type window = mod.GetType("RiMCP.Command.GravshipLaunchWindow", true);
        // A Command_Ritual cannot be made without the game (its textures load with the type), so the judgment on
        // the ritual a button begins is checked, and that a plain button gets none.
        Func<Precept_Ritual, string> buttonReason = ritual => (string)window.GetMethod("LaunchReason", Static).Invoke(null, new object[] { ritual });
        string reason = buttonReason((Precept_Ritual)FormatterServices.GetUninitializedObject(typeof(Precept_GravshipLaunch)));
        Check(reason != null && reason.Contains("prepare_gravship_launch") && reason.Contains("player"), "the Launch... button is refused for use_gizmo, naming the tool that opens the window: " + reason);
        Check(buttonReason((Precept_Ritual)FormatterServices.GetUninitializedObject(typeof(Precept_Ritual))) == null && window.GetMethod("ButtonReason", Static).Invoke(null, new object[] { new Command_Action() }) == null, "another ritual's button and a plain button are judged as before");
        Check(window.GetMethod("Read", Static).Invoke(null, new object[] { Blank<Dialog_NodeTree>() }) == null, "a window that is not the launch window is described as before");

        Type service = mod.GetType("RiMCP.Command.DialogService", true);
        Dialog_BeginGravshipLaunch open = Blank<Dialog_BeginGravshipLaunch>();
        open.forcePause = true;
        Window[] none = new Window[0];
        string player = (string)service.GetMethod("PlayerOnly", Static).Invoke(null, new object[] { open, none });
        Check(player != null && player.Contains("Dialog_BeginGravshipLaunch"), "an open launch window is the player's, whoever opened it: " + player);
        string refusal = (string)service.GetMethod("DismissRefusal", Static).Invoke(null, new object[] { open, none });
        Check(refusal != null && refusal.Contains("player's to finish"), "dismiss_dialog never closes it: " + refusal);
        Check(Field<string>(Tool("list_dialogs"), "Description").Contains("prepare_gravship_launch"), "list_dialogs' description says it describes the launch window");
    }

    private static object Tool(string name)
    {
        return ((IEnumerable)mod.GetType("RiMCP.Shared.ToolManifest", true).GetProperty("McpTools", Static).GetValue(null)).Cast<object>().Single(tool => Field<string>(tool, "Name") == name);
    }

    private static Dictionary<string, object> ToolProperties(object spec)
    {
        return (Dictionary<string, object>)Field<Dictionary<string, object>>(spec, "InputSchema")["properties"];
    }

    // A tool's enum of kinds must match the table its handler dispatches on.
    private static void CheckOfferedKinds(string tool, string property, string handler, string table)
    {
        string[] offered = (string[])((Dictionary<string, object>)ToolProperties(Tool(tool))[property])["enum"];
        string[] handled = ((Array)mod.GetType(handler, true).GetField(table, Static).GetValue(null)).Cast<object>().Select(kind => Field<string>(kind, "Name")).ToArray();
        Check(offered.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(handled.OrderBy(name => name, StringComparer.Ordinal)), tool + " offers " + string.Join(", ", offered) + " but handles " + string.Join(", ", handled));
    }

    // A retry that finds a receipt must not act again: a player may have changed what the command
    // would now do, so acting again could undo the player. Every outcome is kept for that reason.
    private static void CheckReceipts()
    {
        Type resultType = mod.GetType("RiMCP.Command.CommandResult", true);
        MethodInfo once = mod.GetType("RiMCP.Command.CommandReceipts", true).GetMethod("Once", Static);
        MethodInfo keyFor = mod.GetType("RiMCP.Command.RequestKey", true).GetMethod("For", Static);
        object context = FormatterServices.GetUninitializedObject(mod.GetType("RiMCP.Command.CommandContext", true));
        Map first = (Map)FormatterServices.GetUninitializedObject(typeof(Map));
        Map second = (Map)FormatterServices.GetUninitializedObject(typeof(Map));
        first.uniqueID = 1;
        second.uniqueID = 2;
        Func<string, string, Map, object[], object> key = (tool, id, map, arguments) => keyFor.Invoke(null, new object[] { tool, id, map, arguments });
        int runs = 0;
        // Runs a command through Once that would answer with outcome now, or fail when it is null.
        Func<object, string, Dictionary<string, object>> run = (requestKey, outcome) =>
        {
            Func<object> command = () =>
            {
                runs++;
                if (outcome == null)
                {
                    throw (Exception)Activator.CreateInstance(mod.GetType("RiMCP.Command.CommandException", true), 409, "Refused.");
                }
                return Activator.CreateInstance(resultType, outcome == "jobIssued", new Dictionary<string, object> { { "outcome", outcome } });
            };
            Delegate typed = Expression.Lambda(typeof(Func<>).MakeGenericType(resultType), Expression.Convert(Expression.Invoke(Expression.Constant(command)), resultType)).Compile();
            object response = once.Invoke(null, new[] { context, requestKey, typed });
            return Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
        };
        Func<Dictionary<string, object>, string> outcomeOf = envelope => (string)Data(envelope)["outcome"];

        // The pawn was already moving there; then the player sent it elsewhere, so the order would
        // now issue a job. The retry, its arguments normalised, must answer as before instead.
        run(key("order_pawn", "move-1", first, new object[] { "Human1", "move", 10, " Crops " }), "alreadySatisfied");
        Dictionary<string, object> retry = run(key("order_pawn", "move-1", first, new object[] { "Human1", "move", 10, "Crops" }), "jobIssued");
        Check(runs == 1 && outcomeOf(retry) == "alreadySatisfied" && !(bool)retry["changed"], "a retry must return the first outcome without acting again");
        run(key("order_pawn", "attack-1", first, new object[] { "Human1", "attack" }), "rejected");
        Check(outcomeOf(run(key("order_pawn", "attack-1", first, new object[] { "Human1", "attack" }), "jobIssued")) == "rejected" && runs == 2, "a rejected outcome is kept too");
        Check(outcomeOf(run(key("place_blueprint", "move-1", first, new object[0]), "applied")) == "applied" && runs == 3, "receipts are per tool");

        // A request that failed changed nothing and keeps nothing, so trying it again runs it.
        ExpectCommandError(409, () => run(key("order_pawn", "tend-1", first, new object[] { "Human1", "tend" }), null));
        Check(outcomeOf(run(key("order_pawn", "tend-1", first, new object[] { "Human1", "tend" }), "jobIssued")) == "jobIssued" && runs == 5, "a failed request must not be kept");
        Check(key("order_pawn", null, first, new object[0]) == null, "no requestId means no key");
        run(null, "jobIssued");
        run(null, "jobIssued");
        Check(runs == 7, "without a requestId the command runs every time");

        int kept = (int)mod.GetType("RiMCP.Command.CommandReceipts", true).GetField("MaxReceipts", Static).GetValue(null);
        string described = (string)((Dictionary<string, object>)ToolProperties(Tool("order_pawn"))["requestId"])["description"];
        Check(described.Contains("last " + kept + " calls"), "the requestId description must say how many results are kept: " + described);

        ExpectCommandError(409, () => run(key("order_pawn", "move-1", first, new object[] { "Human1", "move", 11, "Crops" }), "jobIssued"));
        ExpectCommandError(409, () => run(key("order_pawn", "move-1", second, new object[] { "Human1", "move", 10, "Crops" }), "jobIssued"));
        Check(runs == 7, "a reused requestId is refused before the command runs");
    }

    private static void CheckStorageLimits()
    {
        ThingCategoryDef root = Category("RegressionLimitRoot");
        ThingCategoryDef corpses = Category("RegressionCorpses"), rocks = Category("RegressionRocks");
        root.childCategories.AddRange(new[] { corpses, rocks });
        ThingDef corpse = PlainDef("RegressionCorpse"), rock = PlainDef("RegressionRock");
        corpse.thingCategories = new List<ThingCategoryDef> { corpses };
        rock.thingCategories = new List<ThingCategoryDef> { rocks };
        corpses.childThingDefs.Add(corpse);
        rocks.childThingDefs.Add(rock);
        Func<string, ThingCategoryDef, Type, SpecialThingFilterDef> special = (name, parent, worker) =>
        {
            SpecialThingFilterDef def = (SpecialThingFilterDef)FormatterServices.GetUninitializedObject(typeof(SpecialThingFilterDef));
            def.defName = name;
            def.parentCategory = parent;
            def.configurable = true;
            def.workerClass = worker;
            DefDatabase<SpecialThingFilterDef>.Add(def);
            return def;
        };
        // Large corpses are some corpses; every rock is a cracked rock.
        SpecialThingFilterDef large = special("RegressionLargeCorpses", corpses, typeof(RegressionMatchAll));
        SpecialThingFilterDef cracked = special("RegressionCrackedRocks", rocks, typeof(RegressionAlwaysMatches));
        SpecialThingFilterDef unheld = special("RegressionUnheld", Category("RegressionElsewhere"), typeof(RegressionMatchAll));

        // A shelf-like building: it holds both, refuses large corpses and the unheld filter, and
        // only takes Normal quality or better. Its settings allow both but turn cracked rocks off.
        ThingFilter limit = new ThingFilter();
        limit.SetAllow(corpse, true);
        limit.SetAllow(rock, true);
        limit.SetAllow(large, false);
        limit.SetAllow(unheld, false);
        limit.AllowedQualityLevels = new QualityRange(QualityCategory.Normal, QualityCategory.Legendary);
        ThingFilter filter = new ThingFilter();
        filter.SetAllow(corpse, true);
        filter.SetAllow(rock, true);
        filter.SetAllow(cracked, false);
        filter.AllowedHitPointsPercents = new FloatRange(0.5f, 1f);
        filter.AllowedQualityLevels = new QualityRange(QualityCategory.Awful, QualityCategory.Excellent);

        MethodInfo accepts = mod.GetType("RiMCP.Read.StorageSummary", true).GetMethod("Accepts", Static, null, new[] { typeof(ThingFilter), typeof(ThingFilter), typeof(ThingCategoryDef) }, null);
        var dto = (Dictionary<string, object>)accepts.Invoke(null, new object[] { filter, limit, root });
        Check(!dto.ContainsKey("all") && ((string[])dto["some"]).SequenceEqual(new[] { "RegressionCorpses" }) && ((string[])dto["none"]).SequenceEqual(new[] { "RegressionRocks" }),
            "a special filter that is off makes its category partly accepted, or not at all when it refuses every kind in it");
        Check(dto["fixedSpecialFiltersOff"] is string[] fixedOff && fixedOff.SequenceEqual(new[] { "RegressionLargeCorpses" }),
            "the building's refusal must be named, but not one that cannot apply to anything it holds");
        Check(dto["specialFiltersOff"] is string[] ownOff && ownOff.SequenceEqual(new[] { "RegressionCrackedRocks" }), "the storage's own refusal must be named");
        var hitPoints = (Dictionary<string, object>)dto["hitPoints"];
        Check(Convert.ToDouble(hitPoints["min"]) == 0.5 && Convert.ToDouble(hitPoints["max"]) == 1.0, "a narrowed hit point range must be shown");
        var quality = (Dictionary<string, object>)dto["quality"];
        Check((string)quality["min"] == "Normal" && (string)quality["max"] == "Excellent", "quality is where the settings and the building overlap");
    }

    private static void CheckStorageAccepts()
    {
        Func<string, ThingDef> def = name =>
        {
            ThingDef thing = (ThingDef)FormatterServices.GetUninitializedObject(typeof(ThingDef));
            thing.defName = name;
            thing.virtualDefs = new List<ThingDef>();
            return thing;
        };
        ThingDef a1 = def("RegressionA1"), a2 = def("RegressionA2"), b1 = def("RegressionB1"), b2 = def("RegressionB2"), c1 = def("RegressionC1"), d1 = def("RegressionD1");
        ThingCategoryDef a = Category("RegressionA", a1);
        // A subcategory counts toward its top-level category, and a def listed twice counts once.
        a.childCategories.Add(Category("RegressionASub", a2, a1));
        ThingCategoryDef root = Category("RegressionRoot");
        root.childCategories.AddRange(new[] { a, Category("RegressionB", b1, b2), Category("RegressionC", c1), Category("RegressionD", d1) });
        // The storage can hold everything but C; it allows all of A, half of B, none of D.
        ThingFilter limit = new ThingFilter();
        foreach (ThingDef holdable in new[] { a1, a2, b1, b2, d1 }) limit.SetAllow(holdable, true);
        ThingFilter filter = new ThingFilter();
        foreach (ThingDef allowed in new[] { a1, a2, b1, c1 }) filter.SetAllow(allowed, true);

        MethodInfo accepts = mod.GetType("RiMCP.Read.StorageSummary", true).GetMethod("Accepts", Static, null, new[] { typeof(ThingFilter), typeof(ThingFilter), typeof(ThingCategoryDef) }, null);
        Func<ThingFilter, string> summary = bound =>
        {
            var dto = (Dictionary<string, object>)accepts.Invoke(null, new object[] { filter, bound, root });
            return string.Join(" ", new[] { "all", "some", "none" }.Where(dto.ContainsKey).Select(key => key + "=" + string.Join(",", (string[])dto[key])).ToArray());
        };
        string limited = summary(limit);
        Check(limited == "all=RegressionA some=RegressionB none=RegressionD", "categories the storage cannot hold must be left out: " + limited);
        string unlimited = summary(null);
        Check(unlimited == "all=RegressionA,RegressionC some=RegressionB none=RegressionD", "without a limit every category counts: " + unlimited);
    }

    // Constructing a category def loads its icon, which needs the game's content, so tests build
    // categories without running constructors.
    private static ThingCategoryDef Category(string name, params ThingDef[] defs)
    {
        ThingCategoryDef category = (ThingCategoryDef)FormatterServices.GetUninitializedObject(typeof(ThingCategoryDef));
        category.defName = name;
        category.childThingDefs = defs.ToList();
        category.childCategories = new List<ThingCategoryDef>();
        return category;
    }

    private static void CheckFoodTrend()
    {
        Type sampleType = mod.GetType("RiMCP.Read.FoodSample", true);
        Func<int, float, float, object> sample = (tick, meals, raw) =>
        {
            object made = Activator.CreateInstance(sampleType, true);
            sampleType.GetField("Tick").SetValue(made, tick);
            sampleType.GetField("Meals").SetValue(made, meals);
            sampleType.GetField("Raw").SetValue(made, raw);
            return made;
        };
        MethodInfo trend = mod.GetType("RiMCP.Read.FoodHistory", true).GetMethods(Static).Single(method => method.Name == "Trend" && method.GetParameters()[0].ParameterType != typeof(Map));
        Func<object[], object, Dictionary<string, object>> run = (history, now) =>
        {
            IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sampleType));
            foreach (object item in history) list.Add(item);
            return (Dictionary<string, object>)trend.Invoke(null, new[] { list, now });
        };
        int hour = GenDate.TicksPerHour, day = GenDate.TicksPerDay;

        Check(run(new[] { sample(0, 10, 10) }, sample(5 * hour, 9, 10)) == null, "five hours of history is too little for a trend");
        // Samples older than three days are ignored: the trend runs from day 1 to day 4.
        var lastThreeDays = run(new[] { sample(0, 100, 100), sample(day, 30, 60), sample(2 * day, 25, 50) }, sample(4 * day, 15, 30));
        Check(Convert.ToInt32(lastThreeDays["overHours"]) == 72, "the trend must start at the oldest sample within three days");
        Check(Convert.ToDouble(lastThreeDays["mealsPerDay"]) == -5.0 && Convert.ToDouble(lastThreeDays["rawPerDay"]) == -10.0 && Convert.ToDouble(lastThreeDays["totalPerDay"]) == -15.0,
            "per-day change: meals " + lastThreeDays["mealsPerDay"] + ", raw " + lastThreeDays["rawPerDay"]);
    }

    private static void CheckBillStates()
    {
        FieldInfo[] modes = { typeof(BillRepeatModeDefOf).GetField("Forever"), typeof(BillRepeatModeDefOf).GetField("RepeatCount"), typeof(BillRepeatModeDefOf).GetField("TargetCount") };
        object[] saved = modes.Select(mode => mode.GetValue(null)).ToArray();
        try
        {
            foreach (FieldInfo mode in modes) mode.SetValue(null, FormatterServices.GetUninitializedObject(typeof(BillRepeatModeDef)));
            MethodInfo stateOf = mod.GetType("RiMCP.Read.BillStatus", true).GetMethod("StateOf", Static);
            Func<Bill_Production, string> state = bill =>
            {
                object[] args = { bill, null };
                return (string)stateOf.Invoke(null, args);
            };
            Bill_Production production = (Bill_Production)FormatterServices.GetUninitializedObject(typeof(Bill_Production));
            production.repeatMode = BillRepeatModeDefOf.RepeatCount;
            production.repeatCount = 2;
            Check(state(production) == "active", "a bill with repeats left is active");
            production.repeatCount = 0;
            Check(state(production) == "done", "a bill with no repeats left is done, not blocked");
            production.repeatMode = BillRepeatModeDefOf.Forever;
            production.suspended = true;
            Check(state(production) == "suspended", "suspension comes first");
            production.suspended = false;
            Check(state(production) == "active" && !production.paused, "a forever bill is active, and reading it changes nothing");
        }
        finally
        {
            for (int i = 0; i < modes.Length; i++) modes[i].SetValue(null, saved[i]);
        }
    }

    private static ThingDef PlainDef(string name)
    {
        ThingDef def = (ThingDef)FormatterServices.GetUninitializedObject(typeof(ThingDef));
        def.defName = name;
        def.virtualDefs = new List<ThingDef>();
        return def;
    }

    private static void CheckStorageEdits()
    {
        SpecialThingFilterDef rotten = (SpecialThingFilterDef)FormatterServices.GetUninitializedObject(typeof(SpecialThingFilterDef));
        rotten.defName = "RegressionAllowRotten";
        rotten.configurable = true;
        DefDatabase<SpecialThingFilterDef>.Add(rotten);
        ThingDef steel = PlainDef("RegressionSteel"), wood = PlainDef("RegressionWood");
        ThingFilter filter = new ThingFilter();
        filter.SetAllow(steel, true);
        filter.SetAllow(rotten, false);
        MethodInfo change = mod.GetType("RiMCP.Command.ZoneCommandService", true).GetMethod("ChangeItemsOnly", Static);
        Func<Action<ThingFilter>, bool> edit = action => (bool)change.Invoke(null, new object[] { filter, action });

        Check(edit(f => f.SetDisallowAll()) && !filter.Allows(steel), "disallowing everything changes the accepted items");
        Check(!filter.Allows(rotten), "the player's special filter must survive disallowAll, which the game's setter resets");
        Check(!edit(f => f.SetDisallowAll()), "nothing changed must report nothing changed");
        filter.SetAllow(steel, true);
        Check(edit(f => { f.SetAllow(steel, false); f.SetAllow(wood, true); }), "a different set of items with the same count is a change");
        Check(!filter.Allows(rotten), "special filters stay as they were after any edit");
    }

    private static void CheckSpecialFilterEntries()
    {
        ThingCategoryDef weapons = Category("RegressionEntryWeapons");
        DefDatabase<ThingCategoryDef>.Add(weapons);
        ThingDef knife = PlainDef("RegressionEntryKnife");
        knife.thingCategories = new List<ThingCategoryDef> { weapons };
        weapons.childThingDefs.Add(knife);
        DefDatabase<ThingDef>.Add(knife);
        Func<string, bool, SpecialThingFilterDef> special = (name, configurable) =>
        {
            SpecialThingFilterDef def = (SpecialThingFilterDef)FormatterServices.GetUninitializedObject(typeof(SpecialThingFilterDef));
            def.defName = name;
            def.parentCategory = weapons;
            def.configurable = configurable;
            def.workerClass = typeof(RegressionMatchAll);
            DefDatabase<SpecialThingFilterDef>.Add(def);
            return def;
        };
        SpecialThingFilterDef smeltable = special("RegressionEntrySmeltable", true);
        SpecialThingFilterDef biocoded = special("RegressionEntryBiocoded", true);
        SpecialThingFilterDef fixedByGame = special("RegressionEntryGameOnly", false);
        // The player unticked the category, which also turned its special filters off; the
        // building refuses biocoded weapons whatever its settings.
        ThingFilter filter = new ThingFilter();
        filter.SetAllow(smeltable, false);
        filter.SetAllow(biocoded, false);
        ThingFilter limit = new ThingFilter();
        limit.SetAllow(knife, true);
        limit.SetAllow(biocoded, false);

        MethodInfo apply = mod.GetType("RiMCP.Command.ZoneCommandService", true).GetMethod("ApplyEntry", Static);
        List<object> entries = new List<object>();
        Func<string, bool, Dictionary<string, object>> entry = (name, allow) =>
        {
            apply.Invoke(null, new object[] { filter, limit, name, allow, entries });
            return (Dictionary<string, object>)entries.Last();
        };
        Func<Dictionary<string, object>, string, string> names = (dto, key) => dto.ContainsKey(key) ? string.Join(",", (string[])dto[key]) : "";

        Dictionary<string, object> knifeEntry = entry("RegressionEntryKnife", true);
        Check((string)knifeEntry["outcome"] == "applied" && filter.Allows(knife), "allowing a thing applies");
        Check(!filter.Allows(smeltable) && names(knifeEntry, "specialFiltersOff") == "RegressionEntrySmeltable"
            && names(knifeEntry, "fixedSpecialFiltersOff") == "RegressionEntryBiocoded",
            "special filters stay off, and the entry says which still refuse it: those it can allow by name, and the building's");
        Dictionary<string, object> smeltableEntry = entry("RegressionEntrySmeltable", true);
        Check((string)smeltableEntry["kind"] == "specialFilter" && (string)smeltableEntry["outcome"] == "applied" && filter.Allows(smeltable), "a named special filter changes");
        Check((string)entry("RegressionEntryBiocoded", true)["outcome"] == "rejected" && !filter.Allows(biocoded), "a special filter the building refuses cannot be allowed");
        Check((string)entry("RegressionEntryGameOnly", false)["outcome"] == "rejected" && filter.Allows(fixedByGame), "a special filter the game sets cannot be changed");
        Dictionary<string, object> again = entry("RegressionEntryKnife", true);
        Check((string)again["outcome"] == "alreadySatisfied" && names(again, "specialFiltersOff") == "" && names(again, "fixedSpecialFiltersOff") == "RegressionEntryBiocoded",
            "only what still refuses it is listed");
        Check((string)entry("RegressionEntrySmeltable", true)["outcome"] == "alreadySatisfied", "an allowed special filter is already satisfied");
    }

    private static void CheckIngredientKinds()
    {
        ThingDef steel = PlainDef("RegressionKindSteel"), wood = PlainDef("RegressionKindWood");
        ThingFilter either = new ThingFilter();
        either.SetAllow(steel, true);
        either.SetAllow(wood, true);
        typeof(ThingFilter).GetField("customSummary", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(either, "steel or wood");
        IngredientCount ten = new IngredientCount { filter = either };
        ten.SetBaseCount(10);
        RecipeDef recipe = new RecipeDef { defName = "RegressionKinds", ingredients = new List<IngredientCount> { ten } };
        ThingFilter allowed = new ThingFilter();
        allowed.SetAllow(steel, true);
        allowed.SetAllow(wood, true);
        Bill_Production bill = (Bill_Production)FormatterServices.GetUninitializedObject(typeof(Bill_Production));
        bill.recipe = recipe;
        bill.ingredientFilter = allowed;
        Func<ThingDef, int, Thing> stack = (def, count) =>
        {
            Thing thing = (Thing)FormatterServices.GetUninitializedObject(typeof(Thing));
            thing.def = def;
            thing.stackCount = count;
            return thing;
        };
        List<Thing> usable = new List<Thing> { stack(steel, 6), stack(wood, 6) };
        Type status = mod.GetType("RiMCP.Read.BillStatus", true);
        Func<string, object[], object> need = (method, args) => ((IList)status.GetMethod(method, Static).Invoke(null, args))[0];

        object single = need("SingleKind", new object[] { bill, usable });
        Check(!Field<bool>(single, "Enough") && Field<float>(single, "Available") == 6f, "six of each kind is not ten of one kind");
        object mixed = need("Mixed", new object[] { bill, usable, true });
        Check(Field<bool>(mixed, "Enough") && Field<float>(mixed, "Available") == 12f, "mixing kinds adds them up");
        usable.Add(stack(steel, 5));
        Check(Field<bool>(need("SingleKind", new object[] { bill, usable }), "Enough"), "two stacks of one kind together are enough");
    }

    private static void CheckMapLayers()
    {
        Type service = mod.GetType("RiMCP.Read.MapViewReadService", true);
        object roof = ((Array)service.GetField("Layers", Static).GetValue(null)).GetValue(0);
        MethodInfo draw = service.GetNestedType("Grid", BindingFlags.NonPublic).GetMethod("Draw", Static);
        MethodInfo layerDto = service.GetMethod("LayerDto", Static);
        Func<Func<IntVec3, char>, Dictionary<string, object>> layer = symbol => (Dictionary<string, object>)layerDto.Invoke(null, new[] { roof, draw.Invoke(null, new object[] { 10, 20, 4, 3, symbol }) });

        Dictionary<string, object> open = layer(cell => cell.x == 10 ? '?' : '-');
        Check(open.Count == 1 && (int)open["markedCells"] == 0, "a layer that marks nothing must leave out its rows and legend");

        Dictionary<string, object> roofed = layer(cell => cell.x == 10 ? 'R' : cell.z == 22 ? '?' : '-');
        string[] rows = (string[])roofed["rows"];
        Check((int)roofed["markedCells"] == 3 && rows.Length == 3 && rows[0] == "R???" && rows[2] == "R---", "rows run north to south: " + string.Join("|", rows));
        string[] symbols = ((Dictionary<string, object>)roofed["legend"]).Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();
        Check(symbols.SequenceEqual(new[] { "-", "?", "R" }), "the legend lists only the symbols shown: " + string.Join(",", symbols));
    }

    // A 10x10 map made without the game, with a real roof grid and the real roof areas over their
    // own cell grids. Painting itself (Area.Set) needs the game's path and region grids, so the
    // checks stop at the plan, which decides every cell before anything changes.
    private static Map RoofMap(out Area buildRoof, out Area noRoof)
    {
        Map map = (Map)FormatterServices.GetUninitializedObject(typeof(Map));
        map.info = new MapInfo { Size = new IntVec3(10, 1, 10) };
        map.cellIndices = new CellIndices(map);
        map.roofGrid = new RoofGrid(map);
        AreaManager manager = (AreaManager)FormatterServices.GetUninitializedObject(typeof(AreaManager));
        manager.map = map;
        buildRoof = RoofArea(typeof(Area_BuildRoof), manager);
        noRoof = RoofArea(typeof(Area_NoRoof), manager);
        typeof(AreaManager).GetField("areas", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, new List<Area> { buildRoof, noRoof });
        map.areaManager = manager;
        return map;
    }

    private static Area RoofArea(Type type, AreaManager manager)
    {
        Area area = (Area)FormatterServices.GetUninitializedObject(type);
        area.areaManager = manager;
        typeof(Area).GetField("innerGrid", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(area, new BoolGrid(manager.map));
        return area;
    }

    private static void SetRoof(Map map, int x, int z, RoofDef roof)
    {
        RoofDef[] grid = (RoofDef[])typeof(RoofGrid).GetField("roofGrid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(map.roofGrid);
        grid[map.cellIndices.CellToIndex(new IntVec3(x, 0, z))] = roof;
    }

    private static RoofDef ThickRoof()
    {
        return new RoofDef { defName = "RegressionThickRoof", isThickRoof = true, isNatural = true };
    }

    private static RoofDef BuiltRoof()
    {
        return new RoofDef { defName = "RegressionBuiltRoof" };
    }

    private static void CheckRoofAreaPaint()
    {
        Area buildRoof, noRoof;
        Map map = RoofMap(out buildRoof, out noRoof);
        // Along z = 0: (0, 0) unexplored, (1, 0) under overhead mountain, (2, 0) built roof in the
        // build-roof area, (3, 0) built roof in the no-roof area, (4, 0) open sky in neither.
        SetRoof(map, 1, 0, ThickRoof());
        SetRoof(map, 2, 0, BuiltRoof());
        SetRoof(map, 3, 0, BuiltRoof());
        buildRoof.InnerGrid[new IntVec3(2, 0, 0)] = true;
        noRoof.InnerGrid[new IntVec3(3, 0, 0)] = true;
        Type roofAreas = mod.GetType("RiMCP.Command.RoofAreas", true);
        MethodInfo plan = roofAreas.GetMethod("Plan", Static);
        Func<IntVec3, bool> fogged = cell => cell.x == 0 && cell.z == 0;
        List<IntVec3> row = Enumerable.Range(0, 5).Select(x => new IntVec3(x, 0, 0)).ToList();
        Func<Area, bool, object> paint = (area, add) => plan.Invoke(null, new object[] { map, area, row, 0, add, fogged });
        Func<object, Dictionary<string, object>> dto = planned => (Dictionary<string, object>)planned.GetType().GetMethod("ToDto").Invoke(planned, null);
        Func<object, string> painted = planned => string.Join(" ", Field<List<IntVec3>>(planned, "Cells").Select(cell => cell.x.ToString()).ToArray());

        object removing = paint(noRoof, true);
        Dictionary<string, object> removal = dto(removing);
        string[] reasons = ((object[])removal["rejected"]).Cast<Dictionary<string, object>>().Select(rejected => (string)rejected["reason"]).ToArray();
        Check(painted(removing) == "2 4" && (int)removal["applied"] == 2 && (int)removal["alreadySatisfied"] == 1 && (int)removal["rejectedCount"] == 2,
            "noRoof paints explored cells without a thick roof that are not in it yet: painted " + painted(removing));
        Check(reasons.Length == 2 && reasons[0] == "Unexplored." && reasons[1].StartsWith("Overhead mountain"), "noRoof refuses unexplored cells and overhead mountain: " + string.Join(" | ", reasons));
        Check((int)removal["roofsToRemove"] == 1 && (int)removal["takenFromBuildRoof"] == 1, "one painted cell has a roof to remove and was in the build-roof area");

        object building = paint(buildRoof, true);
        Dictionary<string, object> build = dto(building);
        Check(painted(building) == "1 3 4" && (int)build["alreadySatisfied"] == 1 && (int)build["rejectedCount"] == 1,
            "buildRoof paints every explored cell not in it yet, overhead mountain too, as its tool does: painted " + painted(building));
        Check((int)build["roofsToBuild"] == 1 && (int)build["takenFromNoRoof"] == 1, "one painted cell has no roof yet and one leaves the no-roof area");
        Check(ReferenceEquals(Field<object>(building, "Other"), noRoof) && ReferenceEquals(Field<object>(removing, "Other"), buildRoof), "each roof area clears the other");

        object clearing = paint(noRoof, false);
        Dictionary<string, object> clear = dto(clearing);
        Check(painted(clearing) == "3" && (int)clear["alreadySatisfied"] == 3 && (int)clear["rejectedCount"] == 1 && !clear.ContainsKey("roofsToRemove"),
            "removing takes out only the area's explored cells, with no roof work: painted " + painted(clearing));

        MethodInfo named = roofAreas.GetMethod("Named", Static);
        Check(ReferenceEquals(named.Invoke(null, new object[] { map, "NOROOF" }), noRoof) && ReferenceEquals(named.Invoke(null, new object[] { map, "buildRoof" }), buildRoof) && named.Invoke(null, new object[] { map, "home" }) == null,
            "set_area finds the roof areas by name, in any case");
        Check((string)roofAreas.GetMethod("Id", Static).Invoke(null, new object[] { noRoof }) == "noRoof", "a roof area reads back by its set_area name");

        Type service = mod.GetType("RiMCP.Read.MapViewReadService", true);
        object layer = ((Array)service.GetField("Layers", Static).GetValue(null)).Cast<object>().Single(each => Field<string>(each, "Name") == "roofAreas");
        Func<IntVec3, Map, char> symbol = Field<Func<IntVec3, Map, char>>(layer, "Symbol");
        string shown = new string(row.Select(cell => symbol(cell, map)).ToArray());
        Check(shown == "--BN-", "the roofAreas layer shows the build-roof and no-roof areas: " + shown);
    }

    private static void CheckRoofCounts()
    {
        Area buildRoof, noRoof;
        Map map = RoofMap(out buildRoof, out noRoof);
        // Along z = 1: overhead mountain, a built roof, a built roof in the no-roof area, open sky in
        // the no-roof area, and open sky.
        SetRoof(map, 0, 1, ThickRoof());
        SetRoof(map, 1, 1, BuiltRoof());
        SetRoof(map, 2, 1, BuiltRoof());
        noRoof.InnerGrid[new IntVec3(2, 0, 1)] = true;
        noRoof.InnerGrid[new IntVec3(3, 0, 1)] = true;
        object[] args = { map, Enumerable.Range(0, 5).Select(x => new IntVec3(x, 0, 1)).ToList(), 0, 0, 0 };
        mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("CountRoofs", Static).Invoke(null, args);
        Check((int)args[2] == 3 && (int)args[3] == 1 && (int)args[4] == 1,
            "roofed " + args[2] + ", thick " + args[3] + ", queued for removal " + args[4] + "; expected 3, 1 and 1");
    }

    private static void CheckRoofWarning()
    {
        MethodInfo warn = mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("RoofWarning", Static);
        Func<int, int, int, int, string> warning = (cells, roofed, thick, queued) => (string)warn.Invoke(null, new object[] { cells, roofed, thick, queued });
        Check(warning(10, 5, 0, 0) == null && warning(10, 0, 0, 0) == null && warning(0, 0, 0, 0) == null, "half the zone or less under a roof is not a warning");
        string mostly = warning(10, 6, 0, 0);
        Check(mostly != null && mostly.Contains("6 of 10") && mostly.Contains("never grows") && mostly.Contains("noRoof") && mostly.Contains("set_area") && mostly.Contains("move it"), "most roofed: " + mostly);
        string mountain = warning(10, 8, 8, 0);
        Check(mountain.Contains("overhead mountain") && mountain.Contains("move the zone") && !mountain.Contains("noRoof"), "only mountain roofs must say to move: " + mountain);
        string queued = warning(10, 7, 2, 5);
        Check(queued.Contains("already queued") && queued.Contains("2 of them are overhead mountain"), "removal queued: " + queued);
        string mixed = warning(10, 7, 2, 1);
        Check(mixed.Contains("noRoof") && mixed.Contains("2 of them"), "some mountain, some free to remove: " + mixed);

        // The command's counts come from a zone's own cells, and the warning from them.
        Area buildRoof, noRoof;
        Map map = RoofMap(out buildRoof, out noRoof);
        for (int x = 0; x < 3; x++) SetRoof(map, x, 1, BuiltRoof());
        SetRoof(map, 3, 1, ThickRoof());
        Zone_Growing zone = (Zone_Growing)FormatterServices.GetUninitializedObject(typeof(Zone_Growing));
        ZoneManager manager = (ZoneManager)FormatterServices.GetUninitializedObject(typeof(ZoneManager));
        typeof(ZoneManager).GetField("map", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(manager, map);
        typeof(Zone).GetField("zoneManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(zone, manager);
        typeof(Zone).GetField("cells", BindingFlags.Instance | BindingFlags.Public).SetValue(zone, Enumerable.Range(0, 5).Select(x => new IntVec3(x, 0, 1)).ToList());
        ThingDef crop = PlantDef(0.51f, false);
        typeof(Zone_Growing).GetField("plantDefToGrow", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(zone, crop);
        object[] args = { zone, null };
        var roofs = (Dictionary<string, object>)mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("Roofs", Static).Invoke(null, args);
        Check((int)roofs["roofedCells"] == 4 && (int)roofs["thickRoofedCells"] == 1 && !roofs.ContainsKey("roofRemovalQueued"), "roofs: " + string.Join(", ", roofs.Keys));
        Check(((string)args[1]).Contains("4 of 5") && ((string)args[1]).Contains("get no sun"), "the warning counts the zone's cells: " + args[1]);

        // A crop that grows in the dark, or in caves, is not at fault under a roof: no warning, same counts.
        MethodInfo needsSun = mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("NeedsSun", Static);
        Func<float, bool, bool> needs = (glow, cave) => (bool)needsSun.Invoke(null, new object[] { PlantDef(glow, cave) });
        Check(needs(0.51f, false) && !needs(0f, false) && !needs(0.51f, true) && (bool)needsSun.Invoke(null, new object[] { null }), "only a crop that needs light needs the sun");
        crop.plant.growMinGlow = 0f;
        args = new object[] { zone, null };
        roofs = (Dictionary<string, object>)mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("Roofs", Static).Invoke(null, args);
        Check(args[1] == null && (int)roofs["roofedCells"] == 4, "a fungus under a roof is not warned about, and its roofs are still counted");

        // Cells within a lamp's overlight radius are lit by it.
        Type lampType = typeof(List<KeyValuePair<IntVec3, float>>);
        var lamps = new List<KeyValuePair<IntVec3, float>> { new KeyValuePair<IntVec3, float>(new IntVec3(2, 0, 2), 7f) };
        MethodInfo lit = mod.GetType("RiMCP.Read.GrowingSummary", true).GetMethod("LitByOverlight", Static);
        Check((bool)lit.Invoke(null, new object[] { new IntVec3(2, 0, 8), lamps }) && !(bool)lit.Invoke(null, new object[] { new IntVec3(2, 0, 10), lamps }), "a sun lamp lights cells within its overlight radius, not beyond");
    }

    // A plant def made without the game's content loading, which its constructor would start.
    private static ThingDef PlantDef(float growMinGlow, bool cavePlant)
    {
        ThingDef def = (ThingDef)FormatterServices.GetUninitializedObject(typeof(ThingDef));
        def.plant = new PlantProperties { growMinGlow = growMinGlow, cavePlant = cavePlant };
        return def;
    }

    private static void CheckFishingZones()
    {
        Type summary = mod.GetType("RiMCP.Read.FishingSummary", true);
        foreach (string name in new[] { "OverTargetPopulation", "UnderTargetResourceCount" })
        {
            Delegate getter = (Delegate)summary.GetField(name, Static).GetValue(null);
            Check(getter.Method.DeclaringType == typeof(Zone_Fishing), name + " must read the game's Zone_Fishing member, not the fallback");
        }
        Func<bool, bool, bool, string> unavailable = (odyssey, researched, god) => (string)summary.GetMethod("Unavailable", Static).Invoke(null, new object[] { odyssey, (Func<bool>)(() => researched), god });
        // Fishing research is null without Odyssey, so it must not be asked for first.
        Check(((string)summary.GetMethod("Unavailable", Static).Invoke(null, new object[] { false, (Func<bool>)(() => { throw new Exception("research asked for without Odyssey"); }), false })).Contains("Odyssey"), "the Odyssey check comes before the research");

        // Each kind makes its own zone type: fishing must not fall through to a growing zone.
        MethodInfo zoneType = mod.GetType("RiMCP.Command.ZoneCommandService", true).GetMethod("ZoneTypeFor", Static);
        Check((Type)zoneType.Invoke(null, new object[] { "stockpile" }) == typeof(Zone_Stockpile) && (Type)zoneType.Invoke(null, new object[] { "growing" }) == typeof(Zone_Growing) && (Type)zoneType.Invoke(null, new object[] { "fishing" }) == typeof(Zone_Fishing), "each set_zone kind maps to its zone type");
        ExpectCommandError(400, () => Invoke("RiMCP.Command.ZoneCommandService", "ZoneTypeFor", "bogus"));
        Check(unavailable(false, true, true).Contains("Odyssey"), "without Odyssey a fishing zone is refused, even in god mode: " + unavailable(false, true, true));
        Check(unavailable(true, false, false).Contains("Fishing research"), "unresearched fishing is refused: " + unavailable(true, false, false));
        Check(unavailable(true, true, false) == null && unavailable(true, false, true) == null, "researched, or in god mode, fishing is available");
        MethodInfo mismatch = summary.GetMethod("WaterMismatch", Static);
        Check(mismatch.Invoke(null, new object[] { WaterBodyType.Freshwater, WaterBodyType.Freshwater }) == null, "the same kind of water is accepted");
        string refusal = (string)mismatch.Invoke(null, new object[] { WaterBodyType.Freshwater, WaterBodyType.Saltwater });
        Check(refusal.Contains("freshwater") && refusal.Contains("saltwater") && refusal.Contains("separate zone"), "another kind of water is refused: " + refusal);

        object spec = Tool("set_zone");
        var kinds = (string[])((Dictionary<string, object>)ToolProperties(spec)["kind"])["enum"];
        Check(kinds.SequenceEqual(new[] { "stockpile", "growing", "fishing" }), "set_zone kinds: " + string.Join(", ", kinds));
        Check(Field<string>(spec, "Description").Contains("fishing") && Field<string>(spec, "Description").Contains("roofs") && Field<string>(spec, "Description").Contains("warnings"), "set_zone documents fishing zones and the roof warning");
        Check(Field<string>(Tool("set_growing_zone"), "Description").Contains("warnings") && Field<string>(Tool("list_zones"), "Description").Contains("fishPopulation"), "set_growing_zone and list_zones document the new fields");
        Check(Field<string[]>(spec, "BodyKeys").Contains("kind"), "kind is sent in the body");
    }

    private static void CheckRoofSchemas()
    {
        var layers = (Dictionary<string, object>)ToolProperties(Tool("get_map_view"))["layers"];
        string[] offered = (string[])((Dictionary<string, object>)layers["items"])["enum"];
        string[] handled = ((Array)mod.GetType("RiMCP.Read.MapViewReadService", true).GetField("Layers", Static).GetValue(null)).Cast<object>().Select(layer => Field<string>(layer, "Name")).ToArray();
        Check(offered.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(handled.OrderBy(name => name, StringComparer.Ordinal)), "get_map_view offers " + string.Join(", ", offered) + " but draws " + string.Join(", ", handled));
        string areaId = (string)((Dictionary<string, object>)ToolProperties(Tool("set_area"))["areaId"])["description"];
        Check(new[] { "\"noRoof\"", "\"buildRoof\"", "\"home\"" }.All(areaId.Contains), "set_area's areaId must name the areas it takes by name: " + areaId);
    }

    // set_plan: declaration, the game members it uses, and the checks that need no game.
    private static void CheckPlanTool()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        object plan = Tool("set_plan");
        Check(Field<string>(plan, "HandlerId") == "set-plan" && Field<string>(plan, "Group") == "administration" && Field<string>(plan, "Method") == "PUT" && Field<string>(plan, "PathTemplate") == "/v1/plans", "set_plan is an Administration tool at PUT /v1/plans");
        Delegate handler = handlers["set-plan"] as Delegate;
        Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == "PlanCommandService.SetPlan", "set_plan must be handled by PlanCommandService.SetPlan");
        Check(Field<string[]>(plan, "BodyKeys").SequenceEqual(new[] { "mapId", "color", "add", "remove", "requestId", "expectedLoadId" }), "set_plan sends its fields in the body, with the load guard");
        Check(ToolProperties(plan).ContainsKey("color") && ToolProperties(plan).ContainsKey("add") && ToolProperties(plan).ContainsKey("remove") && ToolProperties(plan).ContainsKey("requestId"), "set_plan takes color, add, remove and requestId");

        // The game's own members the tool paints with.
        Check(typeof(Designator_Plan_Add).GetField("colorDef", BindingFlags.Instance | BindingFlags.NonPublic) != null, "Designator_Plan_Add keeps its colour in colorDef");
        Check(typeof(Designator_Plan_Add).GetProperty("Colors", BindingFlags.Static | BindingFlags.Public) != null, "the game lists the plan colours in Designator_Plan_Add.Colors");
        Check(typeof(Designator_Plan_Remove).GetMethod("DesignateSingleCell") != null && typeof(PlanManager).GetMethod("PlanAt") != null, "the Remove plan tool and PlanManager.PlanAt exist");

        Func<string, object> setPlan = body => Invoke("RiMCP.Command.PlanCommandService", "SetPlan", Request("/v1/plans", "PUT", body), Route());
        ExpectCommandError(400, () => setPlan("{}"));
        ExpectCommandError(400, () => setPlan("{\"color\":\"Red\"}"));
        ExpectCommandError(400, () => setPlan("{\"add\":[{\"x\":1,\"z\":1}]}"));
        ExpectCommandError(400, () => setPlan("{\"color\":\"NoSuchColour\",\"add\":[{\"x\":1,\"z\":1}]}"));
        ExpectCommandError(400, () => setPlan("{\"color\":\"NoSuchColour\",\"remove\":[{\"x\":1,\"z\":1}]}"));
        ExpectCommandError(400, () => setPlan("{\"add\":[{\"x\":1,\"z\":1}],\"requestId\":\"" + new string('x', 101) + "\"}"));

        // A planning colour is found by defName or label, in any case, and listed when one is wrong.
        ColorDef red = (ColorDef)FormatterServices.GetUninitializedObject(typeof(ColorDef));
        red.defName = "RegressionPlanRed";
        red.label = "regression red";
        red.colorType = ColorType.Planning;
        DefDatabase<ColorDef>.Add(red);
        MethodInfo find = mod.GetType("RiMCP.Command.PlanCommandService", true).GetMethod("FindColor", Static);
        Check(find.Invoke(null, new object[] { "regressionplanred" }) == red && find.Invoke(null, new object[] { "Regression Red" }) == red, "a plan colour is found by defName or label");
        try
        {
            setPlan("{\"color\":\"NoSuchColour\",\"add\":[{\"x\":1,\"z\":1}]}");
            throw new Exception("an unknown colour must be refused");
        }
        catch (Exception e) when (e.GetType().Name == "CommandException")
        {
            Check(e.Message.Contains("RegressionPlanRed") && e.Message.Contains("Regression red"), "the refusal lists the valid colours: " + e.Message);
        }
        // Valid input only lacks a game.
        ExpectCommandError(409, () => setPlan("{\"color\":\"RegressionPlanRed\",\"add\":[{\"x\":1,\"z\":1,\"width\":4,\"height\":3}]}"));
        ExpectCommandError(409, () => setPlan("{\"remove\":[{\"x\":1,\"z\":1}]}"));
    }

    // list_traders, get_trade and execute_trade: routes, groups, schemas, and the key format.
    private static void CheckFloorTools()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        object remove = Tool("remove_floor");
        Check(Field<string>(remove, "HandlerId") == "remove-floor" && Field<string>(remove, "Group") == "orders" && Field<string>(remove, "Method") == "POST" && Field<string>(remove, "PathTemplate") == "/v1/floors/remove", "remove_floor is an Orders tool at POST /v1/floors/remove");
        Delegate handler = handlers["remove-floor"] as Delegate;
        Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == "BuildService.RemoveFloor", "remove_floor must be handled by BuildService.RemoveFloor");
        Check(Field<string[]>(remove, "BodyKeys").SequenceEqual(new[] { "mapId", "rects", "cancel", "requestId", "expectedLoadId" }), "remove_floor sends its fields in the body, with the load guard");
        Check(((string[])Field<Dictionary<string, object>>(remove, "InputSchema")["required"]).SequenceEqual(new[] { "rects" }), "remove_floor needs rects");
        Check((bool)Field<Dictionary<string, object>>(remove, "Annotations")["destructiveHint"], "removing a floor is destructive");

        object place = Tool("place_blueprint");
        var items = (Dictionary<string, object>)((Dictionary<string, object>)ToolProperties(place)["placements"])["items"];
        var itemProperties = (Dictionary<string, object>)items["properties"];
        Check(new[] { "def", "stuff", "x", "z", "x2", "z2", "rotation" }.All(itemProperties.ContainsKey), "a placement takes a rectangle's second corner");
        Check(((object[])items["required"]).Cast<string>().SequenceEqual(new[] { "def", "x", "z" }), "a rectangle needs no more than a position");
        Check(Field<string>(place, "Description").Contains("WoodPlankFloor") && Field<string>(place, "Description").Contains("x2"), "place_blueprint documents floors and the rectangle");

        // Shape errors are turned away before anything needs a game; input that passes only lacks one.
        Func<string, object> placeBody = placements => Invoke("RiMCP.Command.BuildService", "PlaceBlueprint", Request("/v1/blueprints", "POST", "{\"placements\":[" + placements + "]}"), Route());
        ExpectCommandError(400, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":1,\"z\":1,\"x2\":3}"));
        ExpectCommandError(400, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":1,\"z\":1,\"z2\":3}"));
        ExpectCommandError(400, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":0,\"z\":0,\"x2\":60,\"z2\":0}"));
        ExpectCommandError(400, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":0,\"z\":0,\"x2\":0,\"z2\":60}"));
        ExpectCommandError(400, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":0,\"z\":0,\"x2\":59,\"z2\":59},{\"def\":\"WoodPlankFloor\",\"x\":100,\"z\":100,\"x2\":100,\"z2\":100}"));
        ExpectCommandError(409, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":3,\"z\":3,\"x2\":1,\"z2\":1}"));
        ExpectCommandError(409, () => placeBody("{\"def\":\"WoodPlankFloor\",\"x\":0,\"z\":0,\"x2\":59,\"z2\":59}"));

        Func<string, object> removeBody = body => Invoke("RiMCP.Command.BuildService", "RemoveFloor", Request("/v1/floors/remove", "POST", body), Route());
        ExpectCommandError(400, () => removeBody("{}"));
        ExpectCommandError(400, () => removeBody("{\"rects\":[]}"));
        ExpectCommandError(400, () => removeBody("{\"rects\":[{\"x\":1,\"z\":1}],\"requestId\":\"" + new string('x', 101) + "\"}"));
        ExpectCommandError(409, () => removeBody("{\"rects\":[{\"x\":1,\"z\":1,\"width\":4,\"height\":3}]}"));

        // A terrain the architect menu does not offer is refused by name, whichever database it is in.
        TerrainDef bare = (TerrainDef)FormatterServices.GetUninitializedObject(typeof(TerrainDef));
        bare.defName = "RegressionBareGround";
        bare.label = "bare ground";
        DefDatabase<TerrainDef>.Add(bare);
        Check(!bare.BuildableByPlayer, "the seeded terrain is in no architect category");
        ExpectCommandError(400, () => Invoke("RiMCP.Command.BuildPlacement", "Resolve", "RegressionBareGround", null, null, "placements[0]."));
        ExpectCommandError(400, () => Invoke("RiMCP.Command.BuildPlacement", "Resolve", "NoSuchFloor", null, null, "placements[0]."));

        // A floor template (Carpet) is not a floor: the refusal names the floors the game made from it.
        TerrainTemplateDef template = (TerrainTemplateDef)FormatterServices.GetUninitializedObject(typeof(TerrainTemplateDef));
        template.defName = "RegressionCarpet";
        DefDatabase<TerrainTemplateDef>.Add(template);
        TerrainDef red = (TerrainDef)FormatterServices.GetUninitializedObject(typeof(TerrainDef));
        red.defName = "RegressionCarpetRed";
        red.designationCategory = (DesignationCategoryDef)FormatterServices.GetUninitializedObject(typeof(DesignationCategoryDef));
        DefDatabase<TerrainDef>.Add(red);
        try
        {
            Invoke("RiMCP.Command.BuildPlacement", "Resolve", "RegressionCarpet", null, null, "placements[0].");
            throw new Exception("a template must be refused");
        }
        catch (Exception e) when (e.GetType().Name == "CommandException")
        {
            Check(e.Message.Contains("RegressionCarpetRed") && e.Message.Contains("template"), "the refusal lists the generated floors: " + e.Message);
        }
    }

    private static void CheckCellSweep()
    {
        Type sweepType = mod.GetType("RiMCP.Command.CellSweep", true);
        MethodInfo reject = sweepType.GetMethod("Reject");
        object sweep = Activator.CreateInstance(sweepType);
        for (int i = 0; i < 14; i++) reject.Invoke(sweep, new object[] { new IntVec3(i, 0, 0), "Cannot be built on." });
        for (int i = 0; i < 3; i++) reject.Invoke(sweep, new object[] { new IntVec3(i, 0, 1), "Space already occupied." });
        sweepType.GetMethod("Apply").Invoke(sweep, null);
        sweepType.GetMethod("Apply").Invoke(sweep, null);
        sweepType.GetMethod("Satisfy").Invoke(sweep, null);
        Check(Field<int>(sweep, "Cells") == 20 && Field<int>(sweep, "Applied") == 2 && Field<int>(sweep, "AlreadySatisfied") == 1 && Field<int>(sweep, "Rejected") == 17, "every cell is counted once");
        Check((string)sweepType.GetProperty("Outcome").GetValue(sweep, null) == "applied", "a rectangle where any cell took the floor is applied");
        object[] reasons = (object[])sweepType.GetMethod("Reasons").Invoke(sweep, null);
        var first = (Dictionary<string, object>)reasons[0];
        var second = (Dictionary<string, object>)reasons[1];
        Check(reasons.Length == 2 && (string)first["reason"] == "Cannot be built on." && (int)first["count"] == 14 && (int)second["count"] == 3, "reasons come most common first, each with its full count");
        Check(((object[])first["positions"]).Length == 10 && ((object[])second["positions"]).Length == 3, "a reason names only its first positions, and the count still covers them all");

        Func<Action<object>, string> outcomeOf = fill =>
        {
            object one = Activator.CreateInstance(sweepType);
            fill(one);
            return (string)sweepType.GetProperty("Outcome").GetValue(one, null);
        };
        Check(outcomeOf(s => sweepType.GetMethod("Satisfy").Invoke(s, null)) == "alreadySatisfied", "a rectangle that already has the floor is alreadySatisfied");
        Check(outcomeOf(s => reject.Invoke(s, new object[] { IntVec3.Zero, "Cannot be built on." })) == "rejected", "a rectangle where no cell can take the floor is rejected");
        Check(outcomeOf(s => { }) == "rejected", "a rectangle with no cell on the map is rejected");

        // Corners come in either order, and a side is at most 60 cells.
        CellRect rect = (CellRect)Invoke("RiMCP.Command.CellSweep", "Between", 3, 5, 1, 2, "placements[0]");
        Check(rect.minX == 1 && rect.maxX == 3 && rect.minZ == 2 && rect.maxZ == 5 && rect.Area == 12, "the rectangle runs between the corners: " + rect);
        rect = (CellRect)Invoke("RiMCP.Command.CellSweep", "Between", 0, 0, 59, 59, "placements[0]");
        Check(rect.Area == 3600, "60 by 60 cells is allowed");
        ExpectCommandError(400, () => Invoke("RiMCP.Command.CellSweep", "Between", 0, 0, 60, 0, "placements[0]"));
    }

    private static void CheckRoomTool()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        object spec = Tool("list_rooms");
        Check(Field<string>(spec, "HandlerId") == "rooms" && Field<string>(spec, "Group") == "observe" && Field<string>(spec, "Method") == "GET" && Field<string>(spec, "PathTemplate") == "/v1/rooms", "list_rooms is an Observe read at GET /v1/rooms");
        Delegate handler = handlers["rooms"] as Delegate;
        Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == "RoomReadService.ListRooms", "list_rooms must be handled by RoomReadService.ListRooms");
        Check(new[] { "roles", "rooms", "include", "detail", "limit", "cursor", "mapId" }.All(Field<string[]>(spec, "QueryKeys").Contains), "list_rooms reads its filters, sections and paging from the query");
        Check((bool)Field<Dictionary<string, object>>(spec, "Annotations")["readOnlyHint"], "list_rooms changes nothing");

        // The sections the tool offers are the sections it knows.
        string[] known = (string[])mod.GetType("RiMCP.Read.RoomReadService", true).GetField("SectionNames", Static).GetValue(null);
        var include = (Dictionary<string, object>)ToolProperties(spec)["include"];
        string[] offered = (string[])((Dictionary<string, object>)include["items"])["enum"];
        Check(offered.SequenceEqual(known), "list_rooms offers " + string.Join(", ", offered) + " but knows " + string.Join(", ", known));
        Check(Field<string>(spec, "Description").Contains("0.3") && Field<string>(spec, "Description").Contains("RoomTempTracker"), "list_rooms documents the light threshold and the wall rule");

        Func<string, object> sections = path => Invoke("RiMCP.Read.RoomReadService", "ReadSections", Invoke("RiMCP.Read.ReadRequest", "FromUri", new Uri("http://127.0.0.1" + path)));
        Func<object, string> flags = value => string.Join(",", new[] { "Doors", "Walls", "Light", "Floor", "Contents", "Cells" }.Where(name => (bool)value.GetType().GetField(name).GetValue(value)).ToArray());
        Check(flags(sections("/v1/rooms")) == "", "the default answer is the summary: no section is asked for");
        Check(flags(sections("/v1/rooms?detail=normal")) == "Doors,Walls,Light,Floor,Contents", "detail normal gives every section but the cells");
        Check(flags(sections("/v1/rooms?detail=full")) == "Doors,Walls,Light,Floor,Contents,Cells", "detail full gives the cells too");
        Check(flags(sections("/v1/rooms?include=cells,doors")) == "Doors,Cells", "include asks for single sections, the cells included");
        Check(flags(sections("/v1/rooms?include=Light")) == "Light", "section names are not case-sensitive");
        ExpectBridgeError(400, () => sections("/v1/rooms?include=beds"));
        ExpectBridgeError(409, () => Invoke("RiMCP.Read.RoomReadService", "ListRooms", Request("/v1/rooms"), Route()));

        // Room ids are built from the lowest, westmost cell of the room, on its map.
        Map map = (Map)FormatterServices.GetUninitializedObject(typeof(Map));
        map.uniqueID = 3;
        object index = Activator.CreateInstance(mod.GetType("RiMCP.Read.RoomIndex", true), new object[] { map });
        Room room = (Room)FormatterServices.GetUninitializedObject(typeof(Room));
        Check((string)index.GetType().GetMethod("Register").Invoke(index, new object[] { room, new IntVec3(12, 0, 7) }) == "room:3:12,7", "a room is named by its map and anchor cell");
    }

    private static void CheckRoomMeasures()
    {
        Type measures = mod.GetType("RiMCP.Read.RoomMeasures", true);
        var cells = new[] { new IntVec3(7, 0, 3), new IntVec3(3, 0, 3), new IntVec3(2, 0, 4), new IntVec3(4, 0, 3), new IntVec3(2, 0, 3), new IntVec3(3, 0, 4) }.ToList();
        var bounds = (Dictionary<string, object>)measures.GetMethod("Bounds").Invoke(null, new object[] { cells });
        Check((int)bounds["x1"] == 2 && (int)bounds["z1"] == 3 && (int)bounds["x2"] == 7 && (int)bounds["z2"] == 4, "the bounding box spans every cell");
        Check(measures.GetMethod("Bounds").Invoke(null, new object[] { new List<IntVec3>() }) == null, "no cells have no box");
        IntVec3 anchor = (IntVec3)measures.GetMethod("Anchor").Invoke(null, new object[] { cells });
        Check(anchor.x == 2 && anchor.z == 3, "the anchor is the westmost cell of the lowest row: " + anchor);
        var rows = ((object[])measures.GetMethod("Runs").Invoke(null, new object[] { cells })).Cast<Dictionary<string, object>>().ToList();
        Check(rows.Count == 2 && (int)rows[0]["z"] == 3 && (int)rows[1]["z"] == 4, "rows run from the south");
        var runs = ((object[])rows[0]["runs"]).Cast<int[]>().ToList();
        Check(runs.Count == 2 && runs[0].SequenceEqual(new[] { 2, 4 }) && runs[1].SequenceEqual(new[] { 7, 7 }), "consecutive cells make one run: " + string.Join(";", runs.Select(run => run[0] + "-" + run[1]).ToArray()));
        Check(((object[])rows[1]["runs"]).Cast<int[]>().Single().SequenceEqual(new[] { 2, 3 }), "the next row has its own run");

        // Light: dark is less than 0.3, with the sky as it is and with the lamps alone.
        Type lightType = measures.GetNestedType("Light");
        object light = Activator.CreateInstance(lightType);
        MethodInfo add = lightType.GetMethod("Add");
        add.Invoke(light, new object[] { 0.1f, 0.1f });
        add.Invoke(light, new object[] { 0.9f, 0.2f });
        add.Invoke(light, new object[] { 0.3f, 0.3f });
        var lit = (Dictionary<string, object>)lightType.GetMethod("ToDto").Invoke(light, null);
        Check((int)lit["darkCells"] == 1 && (int)lit["litCells"] == 2 && (int)lit["darkCellsWithoutSky"] == 2, "a cell with exactly 0.3 glow is not dark, and night counts the lamps alone");
        Check(Math.Abs(Convert.ToDouble(lit["minGlow"]) - 0.1) < 0.001 && Math.Abs(Convert.ToDouble(lit["minGlowWithoutSky"]) - 0.1) < 0.001, "the dimmest cell is reported");
        Check(!((Dictionary<string, object>)lightType.GetMethod("ToDto").Invoke(Activator.CreateInstance(lightType), null)).ContainsKey("minGlow"), "no cells have no dimmest glow");

        // Walls: what the cells two steps out from the edge of the room are.
        Type exposure = measures.GetNestedType("Exposure");
        Type listType = typeof(List<>).MakeGenericType(exposure);
        IList exposures = (IList)Activator.CreateInstance(listType);
        foreach (string name in new[] { "Outdoors", "Outdoors", "Solid", "Solid", "Solid", "OtherRoom", "Door" }) exposures.Add(Enum.Parse(exposure, name));
        var walls = (Dictionary<string, object>)measures.GetMethod("Walls").Invoke(null, new object[] { exposures });
        Check((int)walls["equalizeCells"] == 7 && (int)walls["thinToOutdoors"] == 2 && (int)walls["thinToRooms"] == 1 && (int)walls["thick"] == 3 && (int)walls["toDoors"] == 1 && Math.Abs(Convert.ToDouble(walls["thickShare"]) - 0.43) < 0.001, "walls are counted by what is two cells out");
        Check(!((Dictionary<string, object>)measures.GetMethod("Walls").Invoke(null, new object[] { Activator.CreateInstance(listType) })).ContainsKey("thickShare"), "a room with no equalization cells has no thick share");

        // Floor: natural ground against laid floors, and by terrain with what each does to the room.
        Type floorCell = measures.GetNestedType("FloorCell");
        Func<string, bool, float, float, object> cell = (name, constructed, beauty, cleanliness) =>
        {
            object value = Activator.CreateInstance(floorCell);
            floorCell.GetField("DefName").SetValue(value, name);
            floorCell.GetField("Label").SetValue(value, name.ToLowerInvariant());
            floorCell.GetField("Constructed").SetValue(value, constructed);
            floorCell.GetField("Beauty").SetValue(value, beauty);
            floorCell.GetField("Cleanliness").SetValue(value, cleanliness);
            return value;
        };
        IList floors = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(floorCell));
        for (int i = 0; i < 3; i++) floors.Add(cell("Soil", false, -3f, -1f));
        for (int i = 0; i < 5; i++) floors.Add(cell("WoodPlankFloor", true, 0f, 0f));
        var floor = (Dictionary<string, object>)measures.GetMethod("Floor").Invoke(null, new object[] { floors, true });
        var byTerrain = ((object[])floor["byTerrain"]).Cast<Dictionary<string, object>>().ToList();
        Check((int)floor["constructedCells"] == 5 && (int)floor["naturalCells"] == 3 && (string)floor["dominant"] == "WoodPlankFloor", "floor cells are split into laid and natural");
        Check(byTerrain.Count == 2 && (string)byTerrain[0]["defName"] == "WoodPlankFloor" && (int)byTerrain[0]["cells"] == 5 && Convert.ToDouble(byTerrain[1]["beauty"]) == -3 && Convert.ToDouble(byTerrain[1]["cleanliness"]) == -1, "terrains come most cells first with their beauty and cleanliness");
        Check(!((Dictionary<string, object>)measures.GetMethod("Floor").Invoke(null, new object[] { floors, false })).ContainsKey("byTerrain"), "the terrain list comes only on request");
    }

    private static void CheckZoneTerrain()
    {
        Type zoneTerrain = mod.GetType("RiMCP.Read.ZoneTerrain", true);
        Type cellType = zoneTerrain.GetNestedType("TerrainCell");
        Func<string, bool, float, bool, bool, object> cellOf = (name, water, factor, temporary, underWater) =>
        {
            object value = Activator.CreateInstance(cellType);
            cellType.GetField("DefName").SetValue(value, name);
            cellType.GetField("IsWater").SetValue(value, water);
            cellType.GetField("ExtraDeteriorationFactor").SetValue(value, factor);
            cellType.GetField("Temporary").SetValue(value, temporary);
            cellType.GetField("WaterUnderTemporary").SetValue(value, underWater);
            return value;
        };
        Func<string, bool, float, object> cell = (name, water, factor) => cellOf(name, water, factor, false, false);
        IList cells = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(cellType));
        for (int i = 0; i < 2; i++) cells.Add(cell("Soil", false, 0f));
        for (int i = 0; i < 3; i++) cells.Add(cell("WaterShallow", true, 3f));
        cells.Add(cell("WaterMovingShallow", true, 3f));
        cells.Add(cell("WoodPlankFloor", false, 0f));
        for (int i = 0; i < 4; i++) cells.Add(cellOf("ThinIce", false, 0f, true, true));
        cells.Add(cellOf("ThinIce", false, 0f, true, false));
        var summary = (Dictionary<string, object>)zoneTerrain.GetMethod("Summarize").Invoke(null, new object[] { cells });
        var counts = (Dictionary<string, object>)summary["terrainCounts"];
        Check(counts.Count == 5 && (int)counts["ThinIce"] == 5 && (int)counts["Soil"] == 2 && (int)counts["WaterShallow"] == 3 && (int)counts["WaterMovingShallow"] == 1 && (int)counts["WoodPlankFloor"] == 1, "terrainCounts maps each def to its cells");
        var wet = ((object[])summary["terrainDeterioration"]).Cast<Dictionary<string, object>>().ToList();
        Check(wet.Count == 2 && (string)wet[0]["defName"] == "WaterShallow" && (int)wet[0]["cells"] == 3 && Convert.ToDouble(wet[0]["extraDeteriorationFactor"]) == 3 && (string)wet[1]["defName"] == "WaterMovingShallow", "only terrains with a factor above 0 are listed, most cells first");
        Check((int)summary["waterCells"] == 4, "waterCells counts every water terrain, and not the ice over water");
        var temporary = (Dictionary<string, object>)summary["temporaryCells"];
        Check(temporary.Count == 1 && (int)temporary["ThinIce"] == 5 && (int)summary["waterUnderTemporaryCells"] == 4, "ice is counted as temporary, and the water under it apart from water now");
        Check(!wet.Any(row => (string)row["defName"] == "ThinIce"), "a factor of 0 is not listed");
        cells.Add(cell("Mud", false, -0.5f));
        Check(((object[])((Dictionary<string, object>)zoneTerrain.GetMethod("Summarize").Invoke(null, new object[] { cells }))["terrainDeterioration"]).Length == 3, "a factor other than 0 is listed, as the game tests it");
        var dry = (Dictionary<string, object>)zoneTerrain.GetMethod("Summarize").Invoke(null, new object[] { Activator.CreateInstance(typeof(List<>).MakeGenericType(cellType)) });
        Check(((Dictionary<string, object>)dry["temporaryCells"]).Count == 0 && (int)dry["waterUnderTemporaryCells"] == 0, "no cells have no temporary terrain");
        Check(((Dictionary<string, object>)dry["terrainCounts"]).Count == 0 && ((object[])dry["terrainDeterioration"]).Length == 0 && (int)dry["waterCells"] == 0, "no cells give empty counts");

        object spec = Tool("get_zone");
        var include = (Dictionary<string, object>)ToolProperties(spec)["include"];
        Check(((string[])((Dictionary<string, object>)include["items"])["enum"]).SequenceEqual(new[] { "terrain" }), "get_zone offers include terrain");
        string description = Field<string>(spec, "Description");
        Check(new[] { "terrainCounts", "terrainDeterioration", "extraDeteriorationFactor", "waterCells", "temporaryCells", "waterUnderTemporaryCells" }.All(description.Contains), "get_zone documents the terrain fields");
        Func<string, object> zoneSections = path => Invoke("RiMCP.Read.ZoneReadService", "CheckSections", Invoke("RiMCP.Read.ReadRequest", "FromUri", new Uri("http://127.0.0.1" + path)));
        zoneSections("/v1/zones/x?include=terrain");
        ExpectBridgeError(400, () => zoneSections("/v1/zones/x?include=terrian"));
    }

    private static void CheckTradeTools()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        var expected = new[]
        {
            new[] { "list_traders", "traders", "observe", "GET", "/v1/traders", "TradeReadService.ListTraders" },
            new[] { "get_trade", "trade", "observe", "GET", "/v1/trade", "TradeReadService.GetTrade" },
            new[] { "execute_trade", "execute-trade", "orders", "POST", "/v1/trade", "TradeCommandService.ExecuteTrade" }
        };
        foreach (string[] row in expected)
        {
            object spec = Tool(row[0]);
            Check(Field<string>(spec, "HandlerId") == row[1] && Field<string>(spec, "Group") == row[2] && Field<string>(spec, "Method") == row[3] && Field<string>(spec, "PathTemplate") == row[4],
                row[0] + " is " + Field<string>(spec, "HandlerId") + " in " + Field<string>(spec, "Group") + " at " + Field<string>(spec, "Method") + " " + Field<string>(spec, "PathTemplate"));
            Delegate handler = handlers[row[1]] as Delegate;
            Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == row[5], row[0] + " must be handled by " + row[5]);
        }
        Check(Field<string[]>(Tool("execute_trade"), "BodyKeys").SequenceEqual(new[] { "mapId", "traderId", "negotiatorId", "buy", "sell", "maxColonyCost", "minColonyGain", "requestId", "expectedLoadId" }), "execute_trade sends its fields in the body, with the load guard");
        Check(ToolProperties(Tool("execute_trade")).ContainsKey("expectedLoadId"), "execute_trade takes expectedLoadId");
        Check(new[] { "traderId", "negotiatorId", "query", "def" }.All(Field<string[]>(Tool("get_trade"), "QueryKeys").Contains), "get_trade reads its filters from the query");

        Func<string, string[]> required = name => (string[])Field<Dictionary<string, object>>(Tool(name), "InputSchema")["required"];
        Check(required("get_trade").SequenceEqual(new[] { "traderId" }), "get_trade needs a trader");
        Check(required("execute_trade").SequenceEqual(new[] { "traderId", "negotiatorId" }), "execute_trade needs a trader and a negotiator");
        foreach (string side in new[] { "buy", "sell" })
        {
            var items = (Dictionary<string, object>)((Dictionary<string, object>)ToolProperties(Tool("execute_trade"))[side])["items"];
            Check(((object[])items["required"]).Cast<string>().SequenceEqual(new[] { "key", "count" }), "each " + side + " item needs a key and a count");
        }

        // The key format is documented where keys are read and where they are used.
        foreach (string name in new[] { "get_trade", "execute_trade" })
        {
            string description = Field<string>(Tool(name), "Description");
            Check(description.Contains("def[:stuff][@quality]") && description.Contains("pawn:<thingId>"), name + " documents the tradeable key");
        }
        Check(Field<string>(Tool("execute_trade"), "Description").Contains("Shown in game"), "execute_trade says it is shown in game");
        Func<string, bool> readOnly = name => (bool)Field<Dictionary<string, object>>(Tool(name), "Annotations")["readOnlyHint"];
        Check(readOnly("list_traders") && readOnly("get_trade") && !readOnly("execute_trade"), "the trade reads are reads and the deal is a write");
    }

    // fire_incident: its route, group and schema, and exactly the allow-listed incidents.
    private static void CheckIncidentTool()
    {
        IDictionary handlers = (IDictionary)mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetField("Handlers", Static).GetValue(null);
        object spec = Tool("fire_incident");
        Check(Field<string>(spec, "HandlerId") == "fire-incident" && Field<string>(spec, "Group") == "gameSettings" && Field<string>(spec, "Method") == "POST" && Field<string>(spec, "PathTemplate") == "/v1/incidents", "fire_incident is a POST in the game settings group");
        Delegate handler = handlers["fire-incident"] as Delegate;
        Check(handler != null && handler.Method.DeclaringType.Name + "." + handler.Method.Name == "IncidentCommandService.FireIncident", "fire_incident must be handled by IncidentCommandService.FireIncident");
        Check(Field<string[]>(spec, "BodyKeys").SequenceEqual(new[] { "mapId", "incident", "points", "requestId", "expectedLoadId" }), "fire_incident sends its fields in the body, with the load guard");
        Check(ToolProperties(spec).ContainsKey("expectedLoadId") && ((string[])Field<Dictionary<string, object>>(spec, "InputSchema")["required"]).SequenceEqual(new[] { "incident", "expectedLoadId" }), "fire_incident takes expectedLoadId and needs it, with an incident");
        Check(!(bool)Field<Dictionary<string, object>>(spec, "Annotations")["readOnlyHint"], "fire_incident is a write");
        string[] offered = (string[])((Dictionary<string, object>)ToolProperties(Tool("fire_incident"))["incident"])["enum"];
        string[] allowed = (string[])mod.GetType("RiMCP.Command.IncidentCommandService", true).GetField("Allowed", Static).GetValue(null);
        Check(allowed.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(new[] { "OrbitalTraderArrival", "RaidEnemy", "TraderCaravanArrival" }), "the allowlist is the two traders and the raid: " + string.Join(", ", allowed));
        Check(offered.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(allowed.OrderBy(name => name, StringComparer.Ordinal)), "fire_incident offers exactly its allowlist");
    }

    // A caravan places bought goods beside what is already there, so they can merge into a stack: that is
    // an arrival, and goods that never come are still a failure.
    private static void CheckTradeArrival()
    {
        Func<int, int, int, int, int, int, bool> arrived = (traderBefore, traderAfter, count, onMap, colonyBefore, colonyAfter) =>
            (bool)Invoke("RiMCP.Command.TradeCommandService", "BuyArrived", traderBefore, traderAfter, count, onMap, colonyBefore, colonyAfter);
        Check(arrived(206, 203, 3, 3, 10, 13), "goods that arrived verify");
        Check(arrived(206, 203, 3, 3, 10, 10), "goods placed outside what the colony counts still verify");
        Check(arrived(206, 203, 3, 0, 10, 13), "goods the colony counts verify even when the map shows no new stack");
        Check(!arrived(206, 203, 3, 0, 10, 10), "goods that never arrive do not verify");
        Check(!arrived(206, 206, 3, 3, 10, 13), "a trader that kept its goods does not verify");
        Check(!arrived(206, 203, 3, 2, 10, 12), "fewer goods than bought do not verify");

        // A stack of 10 already on the ground that grows to 13 is a gain of 3, a new stack counts in full,
        // and a stack that shrank counts for nothing.
        var after = new List<KeyValuePair<int, KeyValuePair<string, int>>>
        {
            new KeyValuePair<int, KeyValuePair<string, int>>(1, new KeyValuePair<string, int>("Pemmican", 13)),
            new KeyValuePair<int, KeyValuePair<string, int>>(2, new KeyValuePair<string, int>("Silver", 144)),
            new KeyValuePair<int, KeyValuePair<string, int>>(3, new KeyValuePair<string, int>("MealSurvivalPack", 20))
        };
        var before = new Dictionary<int, int> { { 1, 10 }, { 3, 30 } };
        var gains = (Dictionary<string, int>)Invoke("RiMCP.Command.TradeCommandService", "GainByDef", before, after);
        Check(gains["Pemmican"] == 3 && gains["Silver"] == 144 && !gains.ContainsKey("MealSurvivalPack") && gains.Count == 2, "gains: " + string.Join(", ", gains.Select(pair => pair.Key + "=" + pair.Value).ToArray()));
    }

    // The goods a deal brings are read by the production Snapshot code, which must see a minified purchase
    // under the item's own def, as the tradeable names it, and a stack that grew as a gain.
    private static void CheckTradeArrivals()
    {
        Type snapshot = mod.GetType("RiMCP.Command.TradeCommandService+Snapshot", true);
        MethodInfo of = snapshot.GetMethod("Of", Static);
        MethodInfo arrivals = snapshot.GetMethod("Arrivals", Static);
        Func<string, int, int, Thing> item = (def, id, count) => TradeThing(def, id, count, -1);
        MinifiedThing table = (MinifiedThing)FormatterServices.GetUninitializedObject(typeof(MinifiedThing));
        table.def = NamedDef("MinifiedThing");
        table.thingIDNumber = 40;
        table.stackCount = 1;
        ThingOwner<Thing> holder = new ThingOwner<Thing>();
        holder.TryAdd(item("Table2x2c", 41, 1), false);
        typeof(MinifiedThing).GetField("innerContainer", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(table, holder);
        Check(ReferenceEquals(table.GetInnerIfMinified(), holder[0]), "the test's minified thing holds its table");

        Thing pemmican = item("Pemmican", 1, 10);
        Thing meal = item("MealSurvivalPack", 2, 30);
        object before = of.Invoke(null, new object[] { new Thing[] { pemmican, meal } });
        // After: pemmican grew 10 to 13, the meals shrank, a table in a minified box and silver are new.
        Thing grown = item("Pemmican", 1, 13);
        Thing fewer = item("MealSurvivalPack", 2, 20);
        Thing silver = item("Silver", 3, 144);
        object found = arrivals.Invoke(null, new object[] { new Thing[] { grown, fewer, silver, table }, before });
        Func<string, int> gained = def => (int)found.GetType().GetMethod("GainedOnMap").Invoke(found, new object[] { def });
        Check(gained("Pemmican") == 3, "a stack that grew gained the difference: " + gained("Pemmican"));
        Check(gained("Silver") == 144 && gained("MealSurvivalPack") == 0, "new stacks count in full and shrunk ones for nothing");
        Check(gained("Table2x2c") == 1 && gained("MinifiedThing") == 0, "a minified purchase counts under the table's own def, which is what a tradeable's def is");
    }

    private static void CheckTradeInputs()
    {
        Func<string, object> execute = body => Invoke("RiMCP.Command.TradeCommandService", "ExecuteTrade", Request("/v1/trade", "POST", body), Route());
        string line = "{\"key\":\"Steel\",\"count\":5}";
        string ids = "\"traderId\":\"Human1\",\"negotiatorId\":\"Human2\"";
        ExpectCommandError(400, () => execute("{}"));
        ExpectCommandError(400, () => execute("{\"traderId\":\"Human1\",\"buy\":[" + line + "]}"));
        ExpectCommandError(400, () => execute("{\"negotiatorId\":\"Human2\",\"buy\":[" + line + "]}"));
        ExpectCommandError(400, () => execute("{" + ids + "}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[],\"sell\":[]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[{\"key\":\"Steel\"}]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[{\"key\":\"Steel\",\"count\":0}]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"sell\":[{\"key\":\"Steel\",\"count\":-3}]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"sell\":[{\"key\":\"Steel\",\"count\":1000001}]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[{\"key\":\" \",\"count\":1}]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[" + line + "," + line + "]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[" + line + "],\"sell\":[" + line + "]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[" + string.Join(",", Enumerable.Range(0, 51).Select(i => "{\"key\":\"Item" + i + "\",\"count\":1}").ToArray()) + "]}"));
        ExpectCommandError(400, () => execute("{" + ids + ",\"buy\":[" + line + "],\"requestId\":\"" + new string('x', 101) + "\"}"));
        // Input that passes is turned away only for lack of a loaded game, before anything runs.
        ExpectCommandError(409, () => execute("{" + ids + ",\"buy\":[" + line + "],\"sell\":[{\"key\":\"Gold\",\"count\":2}],\"requestId\":\"deal-1\"}"));

        ExpectBridgeError(400, () => Invoke("RiMCP.Read.TradeReadService", "GetTrade", Request("/v1/trade"), Route()));
        ExpectBridgeError(400, () => Invoke("RiMCP.Read.TradeReadService", "GetTrade", Request("/v1/trade?negotiatorId=Human2"), Route()));
        ExpectBridgeError(409, () => Invoke("RiMCP.Read.TradeReadService", "GetTrade", Request("/v1/trade?traderId=Human1&query=steel&limit=5"), Route()));
        ExpectBridgeError(409, () => Invoke("RiMCP.Read.TradeReadService", "ListTraders", Request("/v1/traders"), Route()));
    }

    private static ThingWithComps TradeThing(string defName, int id, int count, int hitPoints, string stuff = null, QualityCategory? quality = null, int stackLimit = 0)
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        ThingWithComps thing = (ThingWithComps)FormatterServices.GetUninitializedObject(typeof(ThingWithComps));
        thing.def = NamedDef(defName, stackLimit);
        thing.thingIDNumber = id;
        thing.stackCount = count;
        typeof(Thing).GetField("hitPointsInt", Fields).SetValue(thing, hitPoints);
        if (stuff != null)
        {
            typeof(Thing).GetField("stuffInt", Fields).SetValue(thing, NamedDef(stuff));
        }
        if (quality.HasValue)
        {
            CompQuality comp = (CompQuality)FormatterServices.GetUninitializedObject(typeof(CompQuality));
            typeof(CompQuality).GetField("qualityInt", Fields).SetValue(comp, quality.Value);
            thing.compQuality = comp;
        }
        return thing;
    }

    // A ThingDef made without its constructor, which needs the game's graphics.
    private static ThingDef NamedDef(string defName, int stackLimit = 0)
    {
        ThingDef def = Blank<ThingDef>();
        def.defName = defName;
        def.stackLimit = stackLimit;
        def.category = ThingCategory.Item;
        return def;
    }

    private static Tradeable Tradeables(Thing[] colony, Thing[] trader)
    {
        Tradeable tradeable = new Tradeable();
        tradeable.thingsColony.AddRange(colony);
        tradeable.thingsTrader.AddRange(trader);
        return tradeable;
    }

    private static TradeDeal DealOf(IEnumerable<Tradeable> tradeables)
    {
        TradeDeal deal = (TradeDeal)FormatterServices.GetUninitializedObject(typeof(TradeDeal));
        typeof(TradeDeal).GetField("tradeables", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(deal, tradeables.ToList());
        return deal;
    }

    // The game builds its tradeables again every session, so the keys must come out the same from fresh
    // objects, whatever order the goods and the things within a tradeable come in, and whatever their hit
    // points do meanwhile.
    private static void CheckTradeKeys()
    {
        Func<bool, Dictionary<string, int>> keysOf = changed =>
        {
            var built = new List<Tradeable>
            {
                Tradeables(new Thing[] { TradeThing("Steel", 1, 100, -1), TradeThing("Steel", 9, 40, -1) }, new Thing[] { TradeThing("Steel", 2, 200, -1) }),
                Tradeables(new Thing[0], new Thing[] { TradeThing("Apparel_Parka", 3, 1, 80, "Leather_Wolf", QualityCategory.Good) }),
                Tradeables(new Thing[0], new Thing[] { TradeThing("Apparel_Parka", 4, 1, 80, "Leather_Wolf", QualityCategory.Normal) }),
                Tradeables(new Thing[] { TradeThing("MeleeWeapon_LongSword", 5, 1, changed ? 95 : 40, "Steel", QualityCategory.Normal) }, new Thing[0]),
                Tradeables(new Thing[0], new Thing[] { TradeThing("MeleeWeapon_LongSword", 6, 1, changed ? 30 : 90, "Steel", QualityCategory.Normal), TradeThing("MeleeWeapon_LongSword", 10, 1, 90, "Steel", QualityCategory.Normal) }),
                Tradeables(new Thing[0], new Thing[] { TradeThing("Gold", 7, 30, -1) }),
                Tradeables(new Thing[] { TradeThing("Apparel_Hat", 2, 1, 60, null, null, 1) }, new Thing[] { TradeThing("Apparel_Hat", 8, 1, 60, null, null, 1) })
            };
            if (changed)
            {
                built.Reverse();
                foreach (Tradeable tradeable in built)
                {
                    tradeable.thingsColony.Reverse();
                    tradeable.thingsTrader.Reverse();
                }
            }
            IList rows = (IList)Invoke("RiMCP.Read.TradeSupport", "Rows", DealOf(built));
            var result = new Dictionary<string, int>();
            foreach (object row in rows)
            {
                Tradeable tradeable = Field<Tradeable>(row, "Tradeable");
                result[Field<string>(row, "Key")] = (tradeable.thingsTrader.Count > 0 ? tradeable.thingsTrader : tradeable.thingsColony).Min(thing => thing.thingIDNumber);
            }
            Check(result.Count == rows.Count, "every row has its own key");
            return result;
        };
        Dictionary<string, int> first = keysOf(false);
        Dictionary<string, int> again = keysOf(true);
        Check(first.Count == again.Count && first.All(pair => again.ContainsKey(pair.Key) && again[pair.Key] == pair.Value), "keys name the same goods in a freshly built deal, reordered, with other hit points: " + string.Join(", ", first.Keys));
        var wanted = new Dictionary<string, int>
        {
            { "Steel", 2 }, { "Gold", 7 }, { "Apparel_Parka:Leather_Wolf@Good", 3 }, { "Apparel_Parka:Leather_Wolf@Normal", 4 },
            { "Apparel_Hat#8", 8 }, { "MeleeWeapon_LongSword:Steel@Normal#5", 5 }, { "MeleeWeapon_LongSword:Steel@Normal#6", 6 }
        };
        Check(first.Count == wanted.Count && wanted.All(pair => first.ContainsKey(pair.Key) && first[pair.Key] == pair.Value), "keys are def[:stuff][@quality], with the lowest thing number where several tradeables share one or an item never stacks: " + string.Join(", ", first.Select(pair => pair.Key + "=" + pair.Value).ToArray()));

        // Any thing of a tradeable finds it, so a key outlives the stack it named; a number belongs to its own key.
        Type rowType = mod.GetType("RiMCP.Read.TradeRow", true);
        Func<string, Tradeable, object> makeRow = (key, tradeable) =>
        {
            object row = Activator.CreateInstance(rowType);
            rowType.GetField("Key").SetValue(row, key);
            rowType.GetField("Tradeable").SetValue(row, tradeable);
            return row;
        };
        object herd = makeRow("pawn:Muffalo10", Tradeables(new Thing[] { TradeThing("Muffalo", 10, 1, -1), TradeThing("Muffalo", 11, 1, -1) }, new Thing[0]));
        object swords = makeRow("MeleeWeapon_LongSword:Steel@Normal#6", Tradeables(new Thing[0], new Thing[] { TradeThing("MeleeWeapon_LongSword", 6, 1, 90, "Steel", QualityCategory.Normal), TradeThing("MeleeWeapon_LongSword", 10, 1, 90, "Steel", QualityCategory.Normal) }));
        IList rowsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType));
        rowsList.Add(herd);
        rowsList.Add(swords);
        Func<string, object> find = key => Invoke("RiMCP.Read.TradeSupport", "FindRow", rowsList, key);
        Check(ReferenceEquals(find("pawn:Muffalo10"), herd) && ReferenceEquals(find(" pawn:Muffalo11 "), herd), "a pawn key finds its group by any member");
        Check(ReferenceEquals(find("MeleeWeapon_LongSword:Steel@Normal#6"), swords) && ReferenceEquals(find("MeleeWeapon_LongSword:Steel@Normal#10"), swords), "a numbered key finds its tradeable by any of its things");
        Check(find("MeleeWeapon_LongSword:Steel@Good#6") == null && find("MeleeWeapon_LongSword:Steel@Normal#99") == null, "a number only finds the key it belongs to");
        Check(find("pawn:Muffalo99") == null && find("Steel") == null && find(null) == null && find("  ") == null, "an unknown key finds nothing");

        // What a deal left is counted over the planned things only, wherever the game regrouped them.
        Func<int[], bool, int> countOf = (ids, traderSide) => (int)Invoke("RiMCP.Read.TradeSupport", "CountOf", rowsList, new HashSet<int>(ids), traderSide);
        Check(countOf(new[] { 10, 11 }, false) == 2 && countOf(new[] { 11 }, false) == 1 && countOf(new[] { 99 }, false) == 0, "colony-side things are counted by their numbers");
        Check(countOf(new[] { 6, 10 }, true) == 2 && countOf(new[] { 6 }, true) == 1 && countOf(new[] { 11 }, true) == 0, "trader-side things are counted by their numbers, and the other side's are not");
    }

    // A trade session is the game's statics for as long as the call lasts, and the game never clears
    // them itself, so a trader left there by an earlier window must neither block nor survive a session.
    private sealed class StaleTrader : ITrader
    {
        public TraderKindDef TraderKind { get { return null; } }
        public IEnumerable<Thing> Goods { get { return new Thing[0]; } }
        public int RandomPriceFactorSeed { get { return 0; } }
        public string TraderName { get { return "stale"; } }
        public bool CanTradeNow { get { return true; } }
        public float TradePriceImprovementOffsetForPlayer { get { return 0f; } }
        public Faction Faction { get { return null; } }
        public TradeCurrency TradeCurrency { get { return TradeCurrency.Silver; } }
        public IEnumerable<Thing> ColonyThingsWillingToBuy(Pawn playerNegotiator) { return new Thing[0]; }
        public void GiveSoldThingToTrader(Thing toGive, int countToGive, Pawn playerNegotiator) { }
        public void GiveSoldThingToPlayer(Thing toGive, int countToGive, Pawn playerNegotiator) { }
    }

    private static void CheckTradeSessionLifecycle()
    {
        Type sessionType = mod.GetType("RiMCP.Read.TradeSupport+Session", true);
        Func<ITrader, Func<TradeDeal>, IDisposable> open = (trader, makeDeal) => (IDisposable)Activator.CreateInstance(sessionType, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new object[] { trader, null, makeDeal }, null);
        ITrader staleTrader = new StaleTrader();
        TradeDeal staleDeal = DealOf(new Tradeable[0]);
        TradeDeal mine = DealOf(new Tradeable[0]);
        ITrader savedTrader = TradeSession.trader;
        Pawn savedNegotiator = TradeSession.playerNegotiator;
        TradeDeal savedDeal = TradeSession.deal;
        bool savedGift = TradeSession.giftMode;
        try
        {
            TradeSession.trader = staleTrader;
            TradeSession.deal = staleDeal;
            TradeSession.giftMode = true;
            ITrader trader = new StaleTrader();
            using (IDisposable session = open(trader, () => mine))
            {
                Check(ReferenceEquals(TradeSession.trader, trader) && ReferenceEquals(TradeSession.deal, mine) && !TradeSession.giftMode, "inside a session the game's statics are the session's, even with a stale trader left there");
            }
            Check(ReferenceEquals(TradeSession.trader, staleTrader) && ReferenceEquals(TradeSession.deal, staleDeal) && TradeSession.giftMode, "a session puts the statics back as it found them");

            TradeSession.trader = null;
            TradeSession.deal = null;
            TradeSession.giftMode = false;
            try
            {
                open(trader, () => { throw new InvalidOperationException("no deal"); });
                throw new Exception("a deal that cannot be built must fail the session");
            }
            catch (TargetInvocationException e)
            {
                Check(e.InnerException is InvalidOperationException, "the failure is the deal's own");
            }
            Check(TradeSession.trader == null && TradeSession.deal == null && !TradeSession.Active, "a session that fails to open leaves nothing behind");
        }
        finally
        {
            TradeSession.trader = savedTrader;
            TradeSession.playerNegotiator = savedNegotiator;
            TradeSession.deal = savedDeal;
            TradeSession.giftMode = savedGift;
        }
        Check((bool)Invoke("RiMCP.Command.TradeCommandService", "SilverVerified", 1169, 1025, 144), "the trader's silver falls by what the colony gains");
        Check((bool)Invoke("RiMCP.Command.TradeCommandService", "SilverVerified", 500, 620, -120), "and rises by what the colony pays");
        Check(!(bool)Invoke("RiMCP.Command.TradeCommandService", "SilverVerified", 500, 500, -120), "silver that did not move does not verify");
    }

    // fire_incident is off by default, refuses before anything else is looked at, works only in the world
    // the player allowed, and no tool can turn it on.
    private static void CheckIncidentGate()
    {
        Type runtime = mod.GetType("RiMCP.Bridge.BridgeRuntime", true);
        FieldInfo settingsField = runtime.GetField("settings", Static);
        Type settingsType = mod.GetType("RiMCP.Settings.RiMCPSettings", true);
        object settings = Activator.CreateInstance(settingsType);
        FieldInfo worldField = settingsType.GetField("TestIncidentWorld");
        Check((int)worldField.GetValue(settings) == 0, "test incidents allow no world in new settings");
        Func<string, object> fire = body => Invoke("RiMCP.Command.IncidentCommandService", "FireIncident", Request("/v1/incidents", "POST", body), Route());
        Func<int> world = () => (int)runtime.GetProperty("TestIncidentWorld", Static).GetValue(null);
        Action<string, Action> refused = (what, call) =>
        {
            try { call(); }
            catch (Exception e)
            {
                while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                Check(e.GetType().Name == "CommandException" && (int)e.GetType().GetField("StatusCode").GetValue(e) == 403, what + " must be refused with 403, got " + e.GetType().Name + ": " + e.Message);
                Check(e.Message.Contains("Nothing was sent to the game"), what + ": the refusal says nothing was sent: " + e.Message);
                return;
            }
            throw new Exception(what + " must be refused, but the call succeeded");
        };
        object saved = settingsField.GetValue(null);
        try
        {
            settingsField.SetValue(null, null);
            Check(world() == 0, "with no settings loaded no world is allowed");
            refused("a call with no settings", () => fire("{\"incident\":\"RaidEnemy\",\"expectedLoadId\":\"x\"}"));
            settingsField.SetValue(null, settings);
            Check(world() == 0, "with no world allowed none is");
            refused("a raid with no world allowed", () => fire("{\"incident\":\"RaidEnemy\",\"points\":80,\"requestId\":\"x\",\"expectedLoadId\":\"x\"}"));
            refused("an incident outside the allowlist while off", () => fire("{\"incident\":\"Disease_Flu\"}"));
            refused("an empty call while off", () => fire("{}"));

            // Through the router, with every group on, the closed gate still refuses.
            MethodInfo handle = mod.GetType("RiMCP.Bridge.BridgeRouter", true).GetMethod("Handle", Static);
            object response = handle.Invoke(null, new[] { Request("/v1/incidents", "POST", "{\"incident\":\"TraderCaravanArrival\"}") });
            Check((int)response.GetType().GetField("StatusCode").GetValue(response) == 403 && ((string)response.GetType().GetField("Body").GetValue(response)).Contains("testing only"), "the router refuses fire_incident while it is off");

            // With a world allowed, the call is looked at: expectedLoadId, only the allowlist, points only
            // for a raid, a loaded game, and then the world itself.
            worldField.SetValue(settings, 1234567);
            Check(world() == 1234567, "the allowed world is the one set");
            ExpectCommandError(400, () => fire("{\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(400, () => fire("{\"incident\":\"Disease_Flu\",\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(400, () => fire("{\"incident\":\"RaidEnemy\"}"));
            ExpectCommandError(400, () => fire("{\"incident\":\"TraderCaravanArrival\",\"points\":50,\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(400, () => fire("{\"incident\":\"RaidEnemy\",\"points\":0,\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(400, () => fire("{\"incident\":\"RaidEnemy\",\"points\":5001,\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(409, () => fire("{\"incident\":\"RaidEnemy\",\"points\":80,\"expectedLoadId\":\"x\"}"));
            ExpectCommandError(409, () => fire("{\"incident\":\"orbitaltraderarrival\",\"expectedLoadId\":\"x\"}"));
        }
        finally
        {
            settingsField.SetValue(null, saved);
        }

        // The world rule: the world the player allowed, by its saved random value, and no other; a colony's
        // name, which a naming dialog can set, plays no part.
        Func<int, int, bool> allowed = (named, current) => (bool)Invoke("RiMCP.Command.IncidentCommandService", "WorldAllowed", named, current);
        Check(allowed(1234567, 1234567) && allowed(-5, -5), "the allowed world is allowed");
        Check(!allowed(1234567, 7654321) && !allowed(0, 0) && !allowed(0, 1234567) && !allowed(1234567, 0), "any other world, an unknown one, or none allowed is refused");

        // Nothing an agent can call carries the setting: no schema names it, and the settings
        // object is read by the gate and written only by the settings window.
        foreach (object spec in (IEnumerable)mod.GetType("RiMCP.Shared.ToolManifest", true).GetProperty("McpTools", Static).GetValue(null))
        {
            if (Field<Dictionary<string, object>>(spec, "InputSchema").ContainsKey("properties"))
            {
                Check(!ToolProperties(spec).Keys.Any(key => key.IndexOf("testIncident", StringComparison.OrdinalIgnoreCase) >= 0), Field<string>(spec, "Name") + " must not take the incident setting");
            }
        }
        Check(!Field<string[]>(Tool("set_game_settings"), "BodyKeys").Any(key => key.IndexOf("incident", StringComparison.OrdinalIgnoreCase) >= 0), "set_game_settings does not reach the incident setting");
    }

    // A call to an orbital trade ship is supported (it only queues the comms console job); other comms calls stay refused.
    private static void CheckTradeRefusalsPointToTools()
    {
        Type actions = mod.GetType("RiMCP.Command.GameActions", true);
        Func<string, string> option = type => (string)actions.GetMethod("OptionOriginReason", Static).Invoke(null, new object[] { type, null });
        Check(option("PassingShip") != null && option("Faction") != null && option("Building_CommsConsole") != null, "other comms calls stay refused as before");
        Check(option("TradeShip") == null, "a trade ship has no refusal of its own any more");
        MethodInfo calledShip = actions.GetMethod("CalledShip", Static);
        TradeShip tradeShip = (TradeShip)FormatterServices.GetUninitializedObject(typeof(TradeShip));
        // The shape the compiler gives PassingShip.CommFloatMenuOption's lambdas: a closure holding this.
        Action viaShip = new ShipClosure { ship = tradeShip }.Run;
        Check(ReferenceEquals(calledShip.Invoke(null, new object[] { viaShip }), tradeShip), "the ship a call captured is found");
        Check(calledShip.Invoke(null, new object[] { (Action)Log.Clear }) == null && calledShip.Invoke(null, new object[] { null }) == null, "an action with no ship has none");
        MethodInfo forOption2 = actions.GetMethod("ForOption", Static);
        FloatMenuOptionProvider fromThing = (FloatMenuOptionProvider)Activator.CreateInstance(typeof(FloatMenuOptionProvider_FromThing));
        FloatMenuOption call = (FloatMenuOption)FormatterServices.GetUninitializedObject(typeof(FloatMenuOption));
        MethodInfo shipReason = actions.GetMethod("ShipCallReason", Static);
        Check(shipReason.Invoke(null, new object[] { tradeShip, null }) != null, "no pawn: refused");
        Pawn someone = (Pawn)FormatterServices.GetUninitializedObject(typeof(Pawn));
        Check(shipReason.Invoke(null, new object[] { tradeShip, someone }) != null, "no map: refused");
        // A faction's call runs in Faction's own code and stays refused through ForOption.
        MethodInfo factionStep = typeof(Faction).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).First(method => method.ReturnType == typeof(void) && method.GetParameters().Length == 0 && !method.IsAbstract);
        call.action = (Action)Delegate.CreateDelegate(typeof(Action), FormatterServices.GetUninitializedObject(typeof(Faction)), factionStep);
        Check(Field<string>(forOption2.Invoke(null, new object[] { fromThing, call, null }), "Unsupported") != null, "a call to a faction stays refused");
        // The compiler's shape the lookup relies on: a closure inside PassingShip holding a PassingShip, with the call's lambdas.
        Type closure = typeof(PassingShip).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(type => type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(field => field.FieldType == typeof(PassingShip))
                && type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any(method => method.Name.Contains("CommFloatMenuOption")));
        Check(closure != null, "PassingShip.CommFloatMenuOption's lambdas still live in a closure that holds the ship");
        Action viaOther = new ShipClosure { ship = (PassingShip)FormatterServices.GetUninitializedObject(typeof(PassingShip)) }.Run;
        object other = calledShip.Invoke(null, new object[] { viaOther });
        Check(other != null && !(other is TradeShip), "any other passing ship is found as no trade ship, so its call falls to the PassingShip refusal");
        MethodInfo forOption = actions.GetMethod("ForOption", Static);
        FloatMenuOptionProvider trade = (FloatMenuOptionProvider)Activator.CreateInstance(typeof(FloatMenuOptionProvider_Trade));
        FloatMenuOption made = (FloatMenuOption)FormatterServices.GetUninitializedObject(typeof(FloatMenuOption));
        made.action = Log.Clear;
        object origin = forOption.Invoke(null, new object[] { trade, made, null });
        string reason = Field<string>(origin, "Unsupported");
        Check(reason != null && reason.Contains("execute_trade") && !reason.Contains("cannot trade yet"), "the Trade option points to the trade tools: " + reason);
    }

    private sealed class ShipClosure
    {
        public PassingShip ship;

        public void Run()
        {
        }
    }

    private static void ExpectCommandError(int status, Action action)
    {
        ExpectError("RiMCP.Command.CommandException", status, action);
    }

    private static void ExpectBridgeError(int status, Action action)
    {
        ExpectError("RiMCP.Bridge.BridgeException", status, action);
    }

    private static void ExpectError(string type, int status, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            if (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            Check(e.GetType().FullName == type, "expected a controlled " + type + ", got " + e.GetType().Name + ": " + e.Message);
            Check((int)e.GetType().GetField("StatusCode").GetValue(e) == status, "expected status " + status + ", got " + e.GetType().GetField("StatusCode").GetValue(e));
            return;
        }
        throw new Exception("expected status " + status + " but the call succeeded");
    }

    private static object Detail(string name) => Enum.Parse(mod.GetType("RiMCP.Read.ReadDetail", true), name);
    private static object Request(string path, string method = "GET", string body = null) =>
        Activator.CreateInstance(mod.GetType("RiMCP.Bridge.BridgeRequest", true), new object[] { method, new Uri("http://127.0.0.1" + path), body });
    private static object Route(string key = null, string value = null)
    {
        var values = new Dictionary<string, string>();
        if (key != null) values[key] = value;
        return Activator.CreateInstance(mod.GetType("RiMCP.Bridge.RouteMatch", true), new object[] { values });
    }
    private static Dictionary<string, object> Call(string service, string method, string path, string key = null, string value = null, string ns = "RiMCP.Read.")
    {
        object response = Invoke(ns + service, method, Request(path), Route(key, value));
        Check((int)response.GetType().GetField("StatusCode").GetValue(response) == 200, "endpoint did not return status 200");
        return Json.Deserialize<Dictionary<string, object>>((string)response.GetType().GetField("Body").GetValue(response));
    }
    private static object Invoke(string type, string method, params object[] args)
    {
        try { return mod.GetType(type, true).GetMethod(method, Static).Invoke(null, args); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
    }
    private static Dictionary<string, object> Data(Dictionary<string, object> envelope) => (Dictionary<string, object>)envelope["data"];
    private static ArrayList Rows(object value) => (ArrayList)value;
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }
    private static void Test(string name, Action test)
    {
        try
        {
            test();
            passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            failed++;
            Console.WriteLine("FAIL " + name + ": " + e.GetType().Name + ": " + e.Message);
            if (Environment.GetEnvironmentVariable("RIMCP_TRACE") != null) Console.WriteLine(e);
        }
    }
}

// A special filter that matches every thing, for storage tests.
public sealed class RegressionMatchAll : SpecialThingFilterWorker
{
    public override bool Matches(Thing t)
    {
        return true;
    }
}

// A special filter that refuses every thing of every kind it covers.
public sealed class RegressionAlwaysMatches : SpecialThingFilterWorker
{
    public override bool Matches(Thing t)
    {
        return true;
    }

    public override bool AlwaysMatches(ThingDef def)
    {
        return true;
    }
}

// A modded-style def subclass: its defs are stored in DefDatabase<WorkTypeDef>.
internal sealed class ProbeWorkTypeDef : WorkTypeDef
{
}

// A window whose Escape only closes it, as Window's own does.
public sealed class RegressionNotice : Window
{
    public override void DoWindowContents(UnityEngine.Rect inRect)
    {
    }
}

// A mod window whose Escape runs its own code.
public sealed class RegressionCancelNotice : Window
{
    public override void DoWindowContents(UnityEngine.Rect inRect)
    {
    }

    public override void OnCancelKeyPressed()
    {
        Close(false);
    }
}

// A naming dialog whose naming code is recorded instead of naming anything.
public sealed class RegressionNamingDialog : Dialog_NamePlayerFactionAndSettlement
{
    private List<string> given;

    public RegressionNamingDialog(RimWorld.Planet.Settlement settlement) : base(settlement)
    {
    }

    // Made without its constructor, so made on first use.
    public List<string> Given => given ?? (given = new List<string>());

    protected override void Named(string s)
    {
        Given.Add("faction:" + s);
    }

    protected override void NamedSecond(string s)
    {
        Given.Add("settlement:" + s);
    }
}

// Another mod, for its settings window.
public sealed class RegressionMod : Mod
{
    public RegressionMod(ModContentPack content) : base(content)
    {
    }
}
