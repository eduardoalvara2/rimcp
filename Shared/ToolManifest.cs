#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace RiMCP.Shared
{
    internal sealed class ToolSpec
    {
        public readonly string HandlerId;
        // Access group from ToolGroups; null for bridge routes that are always reachable.
        public readonly string Group;
        public readonly string Name;
        public readonly string Description;
        public readonly string Method;
        public readonly string PathTemplate;
        public readonly string[] QueryKeys;
        public readonly string[] BodyKeys;
        public readonly Dictionary<string, object> InputSchema;
        public readonly Dictionary<string, object> Annotations;
        public readonly bool ExposeAsMcp;

        public ToolSpec(string handlerId, string group, string name, string description, string method, string pathTemplate, string[] queryKeys, string[] bodyKeys, Dictionary<string, object> inputSchema, Dictionary<string, object> annotations, bool exposeAsMcp)
        {
            HandlerId = handlerId;
            Group = group;
            Name = name;
            Description = description;
            Method = method;
            PathTemplate = pathTemplate;
            QueryKeys = queryKeys ?? new string[0];
            BodyKeys = bodyKeys ?? new string[0];
            InputSchema = inputSchema ?? new Dictionary<string, object>();
            Annotations = annotations ?? new Dictionary<string, object>();
            ExposeAsMcp = exposeAsMcp;
        }

        public Dictionary<string, object> ToDto()
        {
            return J(
                F("handlerId", HandlerId),
                F("group", Group),
                F("name", Name),
                F("description", Description),
                F("method", Method),
                F("pathTemplate", PathTemplate),
                F("queryKeys", QueryKeys),
                F("bodyKeys", BodyKeys),
                F("inputSchema", InputSchema),
                F("annotations", Annotations),
                F("exposeAsMcp", ExposeAsMcp));
        }

        private static KeyValuePair<string, object> F(string name, object value)
        {
            return new KeyValuePair<string, object>(name, value);
        }

        private static Dictionary<string, object> J(params KeyValuePair<string, object>[] fields)
        {
            Dictionary<string, object> dto = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> field in fields)
            {
                dto[field.Key] = field.Value;
            }
            return dto;
        }
    }

    internal sealed class ToolProperty
    {
        public readonly string Name;
        public readonly Dictionary<string, object> Schema;

        public ToolProperty(string name, Dictionary<string, object> schema)
        {
            Name = name;
            Schema = schema;
        }
    }

    // Players enable tools by group. A tool added later inherits its group's setting.
    internal static class ToolGroups
    {
        public const string Observe = "observe";
        public const string Diagnostics = "diagnostics";
        public const string Time = "time";
        public const string Administration = "administration";
        public const string Orders = "orders";
        public const string PawnControl = "pawnControl";
        public const string Decisions = "decisions";
        public const string GameSettings = "gameSettings";
        public const string GameSetup = "gameSetup";

        public static readonly string[] All = { Observe, Diagnostics, Time, Administration, Orders, PawnControl, Decisions, GameSettings, GameSetup };

        public static string Label(string group)
        {
            switch (group)
            {
                case Observe: return "Observe";
                case Diagnostics: return "Diagnostics";
                case Time: return "Time";
                case Administration: return "Administration";
                case Orders: return "Orders";
                case PawnControl: return "Pawn control";
                case Decisions: return "Decisions";
                case GameSettings: return "Game settings";
                case GameSetup: return "Game setup";
                default: return group;
            }
        }

        public static string Description(string group)
        {
            switch (group)
            {
                case Observe: return "Read the colony, pawns, map, defs, and time status.";
                case Diagnostics: return "Read loaded mods, the game log, and game options.";
                case Time: return "Pause, set the speed, and advance time.";
                case Administration: return "Change work priorities, assignments, policies, bills, research, and animal training.";
                case Orders: return "Map orders: forbid, haul, cut, harvest, mine, deconstruct, and cancel; animal designations; and blueprints.";
                case PawnControl: return "Draft pawns and give them direct orders: equip, wear, move, attack, rescue, and tend.";
                case Decisions: return "Answer letters and quest offers: who joins the colony, what comes to it, and which rewards.";
                case GameSettings: return "Change the storyteller, difficulty, and global game options.";
                case GameSetup: return "Save, load, and leave games, and set up new ones. It can abandon a colony or overwrite a save, so only Full control includes it.";
                default: return "";
            }
        }
    }

    internal static class ToolManifest
    {
        public const string Version = "1";

        public static readonly string[] SharedReadKeys = { "mapId", "detail", "include", "limit", "cursor", "idsOnly" };

        private static readonly ToolSpec[] specs = Create();

        public static IEnumerable<ToolSpec> All
        {
            get { return specs; }
        }

        public static IEnumerable<ToolSpec> McpTools
        {
            get { return specs.Where(spec => spec.ExposeAsMcp); }
        }

        public static Dictionary<string, object> ToDto()
        {
            return J(
                F("manifestVersion", Version),
                F("tools", specs.Select(spec => spec.ToDto()).ToArray()));
        }

        public static void Validate(IEnumerable<string> knownHandlerIds)
        {
            List<string> errors = new List<string>();
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> handlers = knownHandlerIds == null
                ? null
                : new HashSet<string>(knownHandlerIds, StringComparer.Ordinal);

            foreach (ToolSpec spec in specs)
            {
                string routeKey = spec.Method + " " + spec.PathTemplate;
                if (!routes.Add(routeKey))
                {
                    errors.Add("Duplicate route " + routeKey);
                }
                if (handlers != null && !handlers.Contains(spec.HandlerId))
                {
                    errors.Add("Unknown handlerId " + spec.HandlerId + " for " + routeKey);
                }
                if (!spec.ExposeAsMcp)
                {
                    continue;
                }
                if (string.IsNullOrWhiteSpace(spec.Name))
                {
                    errors.Add("Missing MCP name for " + routeKey);
                }
                if (!ToolGroups.All.Contains(spec.Group))
                {
                    errors.Add("Unknown access group '" + spec.Group + "' for " + spec.Name);
                }
                else if (!names.Add(spec.Name))
                {
                    errors.Add("Duplicate MCP tool " + spec.Name);
                }
                foreach (string capture in PathCaptures(spec.PathTemplate))
                {
                    if (!SchemaHasProperty(spec.InputSchema, capture))
                    {
                        errors.Add("Path capture {" + capture + "} is missing from input schema for " + spec.Name);
                    }
                }
            }

            if (errors.Count > 0)
            {
                throw new InvalidOperationException("Invalid RimMCP tool manifest: " + string.Join("; ", errors.ToArray()));
            }
        }

        private static ToolSpec[] Create()
        {
            return new[]
            {
                Get(ToolGroups.Observe, "game-context", "get_game_context", "Game-wide context: the current map and map ids, time, pause and speed, storyteller and difficulty, and loaded mods.", "/v1/game-context", Input()),
                Get(ToolGroups.Diagnostics, "mods", "list_mods", "Loaded mods in load order (positions from 0), or scope=installed for every installed mod, with the game version, pending changes, and the game's warnings about the mod list.", "/v1/mods", Input(IdsOnly(), Prop("scope", EnumString("Mod inventory to inspect. Defaults to loaded.", "loaded", "installed")), Prop("query", Str("Optional search text for mod name or package id."))), "scope", "query"),
                Get(ToolGroups.Diagnostics, "mod", "get_mod", "One mod's metadata, dependencies, compatibility, assemblies, and settings panel names (not its settings values).", "/v1/mods/{packageId}", RequiredOnly(Prop("packageId", Str("Exact package id from list_mods, preserving any suffix distinguishing local and Workshop copies.")))),
                Get(ToolGroups.Diagnostics, "game-log", "get_game_log", "Recent in-game log entries, newest first (not the full Player.log). include=[\"stackTrace\"] or detail=full adds stack traces. The cursor is an offset into the current history.", "/v1/debug/log", Input(Prop("level", EnumString("Severity filter. Defaults to all.", "all", "message", "warning", "error")), Prop("query", Str("Optional case-insensitive search in messages and stack traces."))), "level", "query"),
                Get(ToolGroups.Diagnostics, "game-settings", "get_game_settings", "Global game options and the colony's storyteller and difficulty, with the choices. Global options work without a colony.", "/v1/settings", RequiredOnly()),
                Put(ToolGroups.GameSettings, "set-game-settings", "set_game_settings", "Change global options or the colony's storyteller or difficulty preset; only the fields given change. Changing only the storyteller keeps a custom difficulty.", "/v1/settings", GameSettingsInput(), IdempotentMutation(), Body("storytellerDefName", "difficultyDefName", "runInBackground", "pauseOnLoad", "automaticPauseMode", "autosaveIntervalDays", "volumeMaster", "volumeMusic")),
                Get(ToolGroups.Observe, "colony-status", "get_colony_status", "Colony dashboard: top risks with drill-down hints; medical, with bleeding pawns most urgent first and the hours until blood loss kills each; and food: stored meals and raw nutrition, daily use, days left, and the daily trend over up to three days. Only stored food counts.", "/v1/colony-status", Input()),
                Get(ToolGroups.Observe, "pawns", "list_pawns", "Pawns by filter, with pawns another pawn carries (carriedBy). Each has bleedRatePerDay and hoursUntilBloodLossDeath as the Health tab computes them, null when not bleeding. filter colonists returns the colony's people, slaves included (each row's role says colonist or slave); filter slaves returns slaves only. A humanlike who is not a colonist, or a slave, has a `guest` object as get_pawn describes it. include=[\"assignments\"] adds Assign-tab settings, and include=[\"assignmentOptions\"] the valid choices for them. Every pawn row here has `developmentalStage` (Newborn, Baby, Child or Adult, humanlikes only), `lodger` only for a quest lodger (`quest` as the Quests tab names it; `questId`, which may point to a hidden quest that list_quests does not list, such as Permit_CallLaborers; and `leavesInTicks`: ticks until the lodger leaves, read from the timers the game runs: the quest's departure delay (refugees: GuestsDepartsIn in the Quests tab), the shuttle's arrival delay plus the pickup wait the quest then gives the shuttle (the latest they leave; sent early they go sooner; only the arrival when the quest has no such wait), or the landed pickup shuttle's remaining wait; null means no known timer, not that they stay for good), and `inspiration` only when inspired (`defName`, `label`, `ticksLeft`).", "/v1/pawns", Input(IdsOnly(), Prop("filter", PawnFilter())), "filter"),
                Get(ToolGroups.Observe, "pawn", "get_pawn", "Everything about one pawn, by ThingID or load id, also while another pawn carries it. A humanlike who is not a colonist and is a prisoner, a slave, held by another faction, downed, or would join if helped has a `guest` object (also in list_pawns). Always: `status` (prisoner, slave, guest or none), `isPrisoner`, `isSlave`, `hostFaction`, `downed`, `recruitable` (Pawn_GuestTracker.Recruitable; false is Non-recruitable in the prisoner tab), `canBeCaptured` (the game's GenAI.CanBeCaptured: only the pawn's kind, life stage and state, not whether anyone can reach them) and `captureOffered` (downed, spawned, not already the colony's prisoner, and the game would list them for rescue: the Capture option the float menu shows, before any colonist's reach, which list_pawn_actions answers). `willJoinIfRescued` is Pawn_MindState.WillJoinColonyIfRescued and covers only the Offer help path: the float menu then offers Offer help (`joinOption` offerHelp, or freePrisoner for a prisoner another faction holds) instead of Rescue, and the pawn joins the colony at once when a colonist reaches them, with no recovery first. Rescue joins by another rule, `joinAfterRescue` (never, chance or certain; Pawn_GuestTracker.Notify_PawnUndowned): never unless the pawn has no faction or a faction with rescueesCanJoin (in Core only the hidden Ancients; a pod-crash refugee often has a random other faction, so it is never), is no baby, no prisoner and has not left after a rescue before; then a roll seeded by the pawn, 50%, or certain when the weather is unsafe for them now (outdoor temperature outside their safe range, toxic fallout or noxious haze; the roll happens when the pawn recovers, so `certain` can change by then). A baby never joins this way. The roll itself is not read. For the colony's prisoners: `recruitMethod` (`resistance`: the game has no recruit chance for a human; each warden conversation in Reduce resistance mode lowers resistance by the warden's negotiation ability times mood and opinion factors, a warden talks to a prisoner at most twice a day, and once resistance is 0 the next conversation in Attempt to recruit mode always recruits; `chance`: a wild man, recruited by a roll), `recruitState` (notRecruitable, resistanceRemaining, readyToRecruit, byChance; readyToRecruit needs `recruitAttemptsOn`, the Attempt to recruit mode, to come true), `recruitAttemptsOn`, `resistance` (as the prisoner tab shows it, at least 0.1 while above 0; omitted when not recruitable or a wild man), `will` (Ideology only; omitted without it and for a wild man) and `interactionMode` (the game's PrisonerInteractionModeDef: label and stable defName). For the colony's slaves: `slaveInteractionMode` (SlaveInteractionModeDef), `suppression` (0 to 1, the slave tab's bar) and `suppressionFallRate` (the slave tab's SlaveSuppressionFallRate stat as the game computes it). The pawn has `developmentalStage` (Newborn, Baby, Child or Adult, humanlikes only), `lodger` only for a quest lodger (`quest` as the Quests tab names it; `questId`, which may point to a hidden quest that list_quests does not list, such as Permit_CallLaborers; and `leavesInTicks`: ticks until the lodger leaves, read from the timers the game runs: the quest's departure delay (refugees: GuestsDepartsIn in the Quests tab), the shuttle's arrival delay plus the pickup wait the quest then gives the shuttle (the latest they leave; sent early they go sooner; only the arrival when the quest has no such wait), or the landed pickup shuttle's remaining wait; null means no known timer, not that they stay for good), and `inspiration` only when inspired (`defName`, `label`, `ticksLeft`). Not found says, when it can, where the pawn is instead: dead, on another map, kidnapped, or in a caravan.", "/v1/pawns/{id}", Required(Prop("id", Str("Pawn ThingID or load id.")))),
                Get(ToolGroups.Observe, "resources", "list_resources", "Map resources grouped by def, with food, medicine, stack, forbidden, roof, and rot details. Fogged items are hidden.", "/v1/resources", Input(IdsOnly())),
                Get(ToolGroups.Observe, "things", "find_things", "Find haulable items (resources, food, medicine, weapons, apparel, chunks, corpses, minified buildings) with id, position, count, forbidden, and storage. Filter by def, category, excludeCategory, label, forbidden, inStorage, or distance from x and z, which sorts by distance. Unexplored areas are not searched.", "/v1/things", Input(IdsOnly(), Prop("def", Str("Exact ThingDef defName, such as Steel or MealSimple.")), Prop("category", Str("ThingCategoryDef defName, such as Foods, Medicine, Weapons, or ResourcesRaw.")), Prop("excludeCategory", J(F("type", "array"), F("items", J(F("type", "string"))), F("description", "ThingCategoryDef defNames to leave out, subcategories included."))), Prop("query", Str("Text to find in the item label or defName.")), Prop("forbidden", Bool("Only forbidden (true) or only allowed (false) items.")), Prop("inStorage", Bool("Only items in storage that accepts them (true), or only items outside it (false).")), Prop("x", Int("Search centre x.", 0, 1000)), Prop("z", Int("Search centre z.", 0, 1000)), Prop("radius", Int("Search radius in cells around x and z.", 1, 500))), "def", "category", "excludeCategory", "query", "forbidden", "inStorage", "x", "z", "radius"),
                Get(ToolGroups.Observe, "map-view", "get_map_view", "A character map of an area, one character per cell: rows[0] is the north edge (z = origin.z + height - 1), each row running west to east from origin.x. Each cell shows its top feature: pawn, building or blueprint, tree, item, zone, water, or fertility. Capital letters are colonists, named in the legend, which lists only symbols shown; unexplored cells are blank. Defaults to 32x32 around the colonists, at most 40x40. layers adds grids of roofs (roof), the build-roof and no-roof areas (roofAreas), or orders (designations).", "/v1/map/view", InputWithOptionalMap(true, new string[0], Prop("x", Int("West edge of the view.", 0, 1000)), Prop("z", Int("South edge of the view.", 0, 1000)), Prop("width", Int("Columns, 1 to 40. Defaults to 32.", 1, 40)), Prop("height", Int("Rows, 1 to 40. Defaults to 32.", 1, 40)), Prop("layers", J(F("type", "array"), F("items", EnumString("Extra layer.", "roof", "designations", "roofAreas")), F("description", "Extra grids to include.")))), "x", "z", "width", "height", "layers"),
                Get(ToolGroups.Observe, "check-placement", "check_placement", "Check whether a building or floor fits at x and z, or find where it fits in an area up to 20x20, with the game's build checks. Returns fitting positions (nearest the middle first) with footprint and interaction cell offsets, rejections grouped by reason, the cost, and blockers such as missingMaterial or noConstructor. Changes nothing; uses the map shown in game.", "/v1/placement", InputWithOptionalMap(true, new[] { "def", "x", "z" }, Prop("def", Str("Building or floor defName, such as Campfire, FueledStove, ButcherSpot, Wall, or WoodPlankFloor.")), Prop("stuff", Str("Material defName for buildings made from one, such as WoodLog or Steel. Defaults to the game's choice.")), Prop("rotation", EnumString("Facing. Defaults to the building's usual facing.", "north", "east", "south", "west")), Prop("x", Int("Position x, or the west edge of the positions to check.", 0, 1000)), Prop("z", Int("Position z, or the south edge of the positions to check.", 0, 1000)), Prop("width", Int("Positions to check west to east, 1 to 20. Defaults to 1.", 1, 20)), Prop("height", Int("Positions to check south to north, 1 to 20. Defaults to 1.", 1, 20))), "def", "stuff", "rotation", "x", "z", "width", "height"),
                Get(ToolGroups.Observe, "work", "list_work", "List work priorities, current jobs, draft state, schedules, and allowed-area context for core pawns.", "/v1/work", Input()),
                Get(ToolGroups.Observe, "production", "list_production", "Production bills, each with a state (active, suspended, done, paused, or targetReached) and, when active, what blocks it: missingIngredients, noWorker, needsFuel, or workbenchUnusable. detail=normal adds the usable ingredients needed and available. Reserved ingredients still count.", "/v1/production", Input()),
                Get(ToolGroups.Observe, "bill", "get_bill", "One bill by id: state, blockers, and the usable ingredients it needs and has (allowed, unforbidden, in its radius, reachable).", "/v1/bills/{id}", Required(Prop("id", Str("Bill id returned by list_production.")))),
                Put(ToolGroups.Administration, "set-bill", "set_bill", "Update (mode=update) or delete (mode=delete) a bill by id. search_defs lists bill mode defs; list_zones gives stockpile ids for SpecificStockpile.", "/v1/bills/{id}", SetBillInput(), IdempotentDestructiveMutation(), Body("mapId", "mode", "suspended", "repeatModeDefName", "repeatCount", "targetCount", "pauseWhenSatisfied", "unpauseWhenYouHave", "ingredientSearchRadius", "allowedSkillMin", "allowedSkillMax", "storeModeDefName", "storeZoneId")),
                Get(ToolGroups.Observe, "workshops", "list_workshops", "Workbenches that take bills, with bill and recipe counts. include=[\"recipes\"] or detail=full adds the recipes that can be added.", "/v1/workshops", Input()),
                Get(ToolGroups.Observe, "workshop", "get_workshop", "Get one workshop by ThingID or load id, including current bills and available recipes that can be added at that bench.", "/v1/workshops/{id}", Required(Prop("id", Str("Workshop ThingID or load id from list_workshops.")))),
                Post(ToolGroups.Administration, "add-bill-to-workshop", "add_bill_to_workshop", "Add a bill for a recipe; duplicates are allowed. As in game, it does the recipe once unless repeatModeDefName is Forever, or TargetCount with targetCount. search_defs lists bill mode defs; list_zones gives stockpile ids for SpecificStockpile.", "/v1/workshops/{workshopId}/bills", AddBillToWorkshopInput(), AdditiveMutation(), Body("mapId", "recipeDefName", "suspended", "repeatModeDefName", "repeatCount", "targetCount", "pauseWhenSatisfied", "unpauseWhenYouHave", "ingredientSearchRadius", "allowedSkillMin", "allowedSkillMax", "storeModeDefName", "storeZoneId", "requestId")),
                Get(ToolGroups.Observe, "surgeries", "list_surgeries", "The operations a pawn's Health tab offers, as its Operations list shows them: each option's recipe, body part (its index for add_surgery_bill), disabledReason, missing ingredients, skills needed, and alreadyQueued; then the operations queued and billCapacity. As in game, implants and drugs not on the map are left out, and only the colony's pawns, its prisoners, guests in its care who cannot move, and downed animals have operations.", "/v1/pawns/{pawnId}/surgeries", InputWithOptionalMap(true, new[] { "pawnId" }, Prop("pawnId", Str("Pawn ThingID or load id.")))),
                Post(ToolGroups.Administration, "add-surgery-bill", "add_surgery_bill", "Queue an operation from list_surgeries (recipeDefName, and partIndex for one done on a body part) as clicking it in the Health tab does, with the same checks; the same operation can be queued twice, as in game. If the game asks first, as for an implant a royal title forbids, dialogs has the question for answer_dialog. warnings say what would keep it from being done, such as no doctor with the skills or no medical bed.", "/v1/pawns/{pawnId}/surgeries", AddSurgeryBillInput(), Mutation(false, true), Body("mapId", "recipeDefName", "partIndex", "requestId")),
                Get(ToolGroups.Observe, "zones", "list_zones", "Stockpiles, growing zones, fishing zones (Odyssey: waterType, fishableCells, fishPopulation against maxFishPopulation, the repeat settings, and blockers), and areas. Growing zones count roofedCells, which get no sunlight, thickRoofedCells (overhead mountain, never removable), and roofRemovalQueued, roofed cells in the no-roof area. Stockpiles show priority and accepts: the top-level categories taken fully (all), partly (some), or not at all (none), counting special filters that are off, and hit point and quality ranges when narrowed.", "/v1/zones", Input()),
                Get(ToolGroups.Observe, "zone", "get_zone", "Get full details for one zone or area by id, with the first 200 cells. Also the terrain under the zone, which get_map_view hides under a zone mark. terrainCounts maps TerrainDef defName to the number of the zone\'s cells on it, as the game reads the terrain (what deterioration uses): temporary ice or floodwater first, then a bridge, floor or substructure over the ground; a bridge over water reads as Bridge, with factor 0. terrainDeterioration lists the terrains with an extraDeteriorationFactor other than 0 as rows of defName, cells and extraDeteriorationFactor (things lying on them deteriorate that much faster; water has 3). waterCells counts cells on water now. Water frozen over reads as ice, not water, so temporaryCells (defName -> cells, for temporary terrain such as ThinIce or Odyssey floodwater) and waterUnderTemporaryCells (cells with temporary terrain over water: frozen now, or flooded, and water again when it thaws or the flood passes) tell a freeze or flood from dry ground. include=[\"terrain\"] adds the terrain defName to each listed cell.", "/v1/zones/{id}", Required(Prop("id", Str("Zone id returned by list_zones.")), Prop("include", J(F("type", "array"), F("items", EnumString("Section.", "terrain")), F("description", "terrain: each listed cell carries its terrain defName. Other names are refused."))))),
                Get(ToolGroups.Observe, "environment", "get_environment", "Weather, season, conditions, hazards, and enclosed rooms with role, size, unroofed cells, and temperature. Rooms open to the outdoors or under fog are not listed. list_rooms reads the rooms in full: position, the game's room stats, doors, walls, light, floor, and contents.", "/v1/environment", Input()),
                Get(ToolGroups.Observe, "rooms", "list_rooms", "The base as rooms: every enclosed room (not outdoors, not under fog) with a stable-while-it-keeps-its-shape id, the role the game gives it (role.defName and label), bbox and cellCount, the room stats exactly as the game computes them (stats by RoomStatDef defName: Impressiveness, Beauty, Space, Cleanliness, Wealth, FoodPoisonChance, ResearchSpeedFactor, InfectionChanceFactor, SurgerySuccessChanceCleanlinessFactor, and the DLC ones; statLabels names the stage, such as decent or dirty), temperatureC and comfortable (16 to 26), usesOutdoorTemperature, psychologicallyOutdoors, roof counts (roofed, unroofed, thick, thin), doorCount, walls (the cells two steps out from the room's edge that RoomTempTracker pulls its temperature toward: thinToOutdoors are single walls against open air, the leaks; thin walls to other rooms; thick are two or more cells of wall, which the room leans through toward the outdoor temperature at half strength instead of the neighbour's air; not in a vacuum biome; and thickShare), light (darkCells with less than 0.3 glow, the WorkSpeedGlobal threshold, from the glow grid with the sky as it is now, and darkCellsWithoutSky for the lamps as they are now, without the sky; litCells, minGlow, lampsOn, lampsOff, lampsScheduledOff), floor (constructedCells against naturalCells, and dominant terrain), and contents (counts by kind: beds, workTables, stoves, butcherTables, researchBenches, coolers, heaters, vents, lamps, shelves, stockpileCells, explosives, otherBuildings). The default is this summary for each room. detail normal adds the door list (position, to the room or outdoors on its other side, heldOpen), the leak positions, the lamps, terrain by def with its beauty and cleanliness, and things: the contents by kind with ids, positions and details (beds with ownerType (colonist, slave or prisoner), owners, medical and slots; work tables with bills; coolers, heaters and vents with rotation, target, power, and for a cooler its cold and hot sides with the room and roof there; shelves; stockpile zones with their cells in the room; explosives by def). include picks single sections (doors, walls, light, floor, contents, cells); cells, as rows of runs, comes only with include or detail full. roles and rooms filter by RoomRoleDef defName and by room id; limit and cursor page. Changes nothing; works on any loaded map.", "/v1/rooms", Input(Prop("roles", J(F("type", "array"), F("items", Str("RoomRoleDef defName, such as Bedroom, Kitchen, Laboratory, Hospital, Storeroom, or Workshop.")), F("description", "Only rooms with one of these roles."))), Prop("rooms", J(F("type", "array"), F("items", Str("Room id from an earlier list_rooms.")), F("description", "Only these rooms."))), Prop("limit", Int("Rooms per page; defaults to 20.", 1, 200)), Prop("include", J(F("type", "array"), F("items", EnumString("Section.", "doors", "walls", "light", "floor", "contents", "cells")), F("description", "Sections to add to each room without raising detail.")))), "roles", "rooms"),
                Get(ToolGroups.Observe, "power", "get_power", "Get power grid, stored energy, generation/consumption, and powered component context.", "/v1/power", Input()),
                Get(ToolGroups.Observe, "threats", "list_threats", "Active threats: hostiles, manhunters, predators, and fires. Fogged ones are hidden.", "/v1/threats", Input()),
                Get(ToolGroups.Observe, "research", "get_research", "Current research, what stops it (noProject, missingResearchBench, or noResearcher), and paged projects; availableOnly lists those that can start now.", "/v1/research", Input(Prop("availableOnly", Bool("Only projects that can be started now. Needs a loaded colony."))), "availableOnly"),
                Get(ToolGroups.Observe, "ideoligions", "list_ideoligions", "Ideoligions with identity, memes, culture, and mode flags; active=false and an empty list without Ideology.", "/v1/ideoligions", Input()),
                Get(ToolGroups.Observe, "ideoligion", "get_ideoligion", "Get full details for one ideoligion by id returned from list_ideoligions, including description and precepts.", "/v1/ideoligions/{id}", Required(Prop("id", Str("Ideoligion id returned by list_ideoligions.")))),
                Get(ToolGroups.Observe, "quests", "list_quests", "Quests as the Quests tab lists them, hidden ones left out; tab picks available, active, or historical (with dismissed ones). An available quest shows canAccept (else reason and unmetRequirements), expiresInTicks, rewardChoices (each with index, value, and needsAccepter), and accepters: the colonists who can accept it. An accepted quest shows its accepter and the reward chosen. detail=normal adds the description and parts.", "/v1/quests", Input(Prop("tab", EnumString("Quests tab. Defaults to all three.", "available", "active", "historical"))), "tab"),
                Post(ToolGroups.Decisions, "answer-letter", "answer_letter", "Answer a letter waiting (letterId) as its dialog does, by option and revision from get_events; refused if its options changed since. dismiss: true dismisses it where the game allows. Shown in game. If the answer leads to another question, dialogs has it for answer_dialog.", "/v1/letters/{letterId}/answer", AnswerLetterInput(), Mutation(false, true), Body("option", "revision", "dismiss", "requestId")),
                Post(ToolGroups.Decisions, "respond-to-quest", "respond_to_quest", "Accept a quest offer as the Quests tab does, or dismiss or restore a quest. An offer with rewardChoices is accepted for one (reward, its index), and one that needs an accepter takes accepter, one of its accepters in list_quests. If the game asks first, as before giving royal favor, dialogs has the question for answer_dialog. Shown in game.", "/v1/quests/{questId}/response", RespondToQuestInput(), Mutation(false, true), Body("action", "reward", "accepter", "requestId")),
                Post(ToolGroups.Observe, "answer-dialog", "answer_dialog", "Answer a dialog an agent's call opened, or one list_dialogs lists (interactionId), by page and option id, as clicking it does, under the same rules as the call that opened it; cancel: true closes it as Escape does, where allowed. Refused once that page is no longer showing: the player answered or closed it, or it moved on or changed, which makes a new page to read. Needs the tool that opened it to be on: dismiss_dialog for the game's own. A naming dialog (kind naming), such as the game's question to name the faction and settlement, is answered with option ok and each name its names list asks for (factionName, settlementName), checked with the dialog's own rules and applied as its OK button does; a refused name gives the reason.", "/v1/interactions/{interactionId}/answer", AnswerDialogInput(), Mutation(false, true), Body("page", "option", "value", "cancel", "aimId", "aimX", "aimZ", "factionName", "settlementName", "requestId")),
                Get(ToolGroups.Observe, "dialogs", "list_dialogs", "Every window that pauses the game, and every dialog. Dialogs agents' calls opened (origin agent) and dialogs the game opened on its own, such as a scenario's intro or a mod's notice (origin game), have an interactionId, page, and options for answer_dialog; answering a game's dialog needs dismiss_dialog to be on. A naming dialog, such as naming the faction and settlement, lists names: each answer_dialog field it asks for, its text now (the game's suggestion), and maxLength. Other windows have a windowId, and canDismiss when dismiss_dialog may close them; windows that appeared just after the player clicked or pressed a key, the player's own windows and those opened over them, confirmations that cannot be undone, comms calls, and dialogs left to the player are the player's, with the reason. blocksTime says whether any pauses the game. An open Gravship launch window (opened by prepare_gravship_launch or by the player) is the player's to begin: it is listed with launch, which describes it as prepare_gravship_launch does (roles, checkboxes, canBegin, blockingIssues, expectedQuality and qualityFactors). Works at the main menu.", "/v1/dialogs", RequiredOnly()),
                Post(ToolGroups.Decisions, "dismiss-dialog", "dismiss_dialog", "Close a window from list_dialogs' unsupported with canDismiss (windowId) as its close button does: a mod's window, such as an update notice, that the game opened and that pauses it. The game's own windows, which may hold the player's changes, the player's, and those without a close control are refused. A repeat is alreadySatisfied. A dialog with an interactionId is answered with answer_dialog instead.", "/v1/dialogs/{windowId}/dismiss", DismissDialogInput(), IdempotentMutation(), Body("requestId")),
                Post(ToolGroups.Administration, "assign-owner", "assign_owner", "Assign a pawn to a bed, throne, or other building with owners, or unassign one, with the Assign dialog's checks (who it takes, bed size and kind, ideoligion). Assigning to a full bed replaces an owner, as in game; unassigned lists who lost it.", "/v1/buildings/{buildingId}/owners", AssignOwnerInput(), Mutation(false, true), Body("mapId", "pawnId", "action", "requestId")),
                Get(ToolGroups.Observe, "pawn-actions", "list_pawn_actions", "The right-click menu a player pawn gets on a thing (targetId) or a cell (x and z), as the game builds it: each option's id, text, disabled, origin (the mod, for mod content), and unsupported with why, such as trading, which opens a window agents cannot use. A thing gives its own options and its cell's; a cell gives everything there. Uses the map shown in game.", "/v1/pawns/{pawnId}/actions", InputWithOptionalMap(true, new[] { "pawnId" }, Prop("pawnId", Str("Pawn ThingID or load id.")), Prop("targetId", Str("A thing's or pawn's ThingID or load id.")), Prop("x", Int("Cell x.", 0, 1000)), Prop("z", Int("Cell z.", 0, 1000))), "targetId", "x", "z"),
                Post(ToolGroups.PawnControl, "choose-pawn-action", "choose_pawn_action", "Choose an option from list_pawn_actions (its revision and option, with the same target) as clicking it does; refused if the menu changed since. A mod's option that asks for a target takes aimId, or aimX and aimZ, checked against the mod's own rules; without one its targeting is cancelled. dialogs has any question that follows, for answer_dialog. Choosing \"Call <ship>\" on a powered comms console for an orbital trade ship only sends the pawn to the console: the game opens the trade window there for the player, which agents leave alone (a pawn already at the console may open it within the call, then listed as left for the player; list_traders names the best negotiator). Calls to factions stay unsupported.", "/v1/pawns/{pawnId}/actions", ChoosePawnActionInput(), Mutation(false, true), Body("mapId", "targetId", "x", "z", "revision", "option", "aimId", "aimX", "aimZ", "requestId")),
                Get(ToolGroups.Observe, "gizmos", "list_gizmos", "The buttons a building or pawn (thingId) shows when selected: id, label, kind (toggle with on, action, or target with what it takes), disabledReason, origin, unsupported with why, and the tool that presses it. detail=normal adds descriptions.", "/v1/things/{thingId}/gizmos", InputWithOptionalMap(true, new[] { "thingId" }, Prop("thingId", Str("The building's or pawn's ThingID or load id.")), Prop("detail", EnumString("Defaults to summary.", "summary", "normal", "full")))),
                Post(ToolGroups.Administration, "set-building-toggle", "set_building_toggle", "Turn one of the game's building toggles on or off (gizmo and revision from list_gizmos), such as a power switch, a door held open, a medical bed, or a turret's hold fire. A power switch changes once a colonist flicks it; pending says so.", "/v1/buildings/{buildingId}/toggles", SetBuildingToggleInput(), IdempotentMutation(), Body("mapId", "gizmo", "revision", "on", "requestId")),
                Post(ToolGroups.PawnControl, "use-gizmo", "use_gizmo", "Press a button from list_gizmos (gizmo and revision) as a click does: an action, a toggle on a pawn or from a mod (on), or a target button with targetId or x and z, and destinationX and destinationZ for a two-step ability, checked with the button's own rules before it is given. dialogs has any question that follows, for answer_dialog.", "/v1/things/{thingId}/gizmos", UseGizmoInput(), Mutation(false, true), Body("mapId", "gizmo", "revision", "on", "targetId", "x", "z", "destinationX", "destinationZ", "requestId")),
                Post(ToolGroups.PawnControl, "prepare-gravship-launch", "prepare_gravship_launch", "Open the game's own \"Gravship launch\" window already filled, for the player to finish. It presses the pilot console's \"Launch...\" button as a click does, then, through the window's own role assignments and rules, puts pilotId in the pilot role, copilotId (optional) in the copilot role, and each of crewIds in the crew, and, when crewIds is given (an empty list means nobody else), moves every other candidate to \"Not participating\"; when crewIds is left out the crew the game's own auto-fill chose is kept and only the pilot and copilot are moved into their seats; the three checkboxes (forceVisitorsToLeave, boardColonyAnimals, boardColonyMechanoids) are set only when given, and otherwise keep the game's default, on. THIS TOOL NEVER BEGINS THE LAUNCH: it does not press Begin or call the window's start action, and the ship does not move; the window stays open, pausing the game, until the player presses Begin or Cancel in game. On a window this tool opened Begin is by mouse only: the Enter key is turned off (closeOnAccept), so typing in the chat cannot begin it. Refused, with the game's own reason, when the button is unavailable (no fuel, a cooldown, a broken console) or a pawn cannot take the place (downed, bleeding, in a mental state, cannot reach the console or the ship, a prisoner as crew, and so on). A refused call leaves no window open. If a ritual window is already open (the player opened it, or an earlier call did) the call is refused and the window left untouched, since it may hold the player's choices; the player cancels it or begins, then call again. Returns the window as the player sees it: who is pilot, copilot and crew, who is not participating, the checkboxes, canBegin and blockingIssues, and the expectedQuality with its qualityFactors. list_dialogs describes an open launch window the same way (under unsupported, launch). list_gizmos shows the button as unsupported for use_gizmo.", "/v1/things/{thingId}/gravship-launch", PrepareGravshipLaunchInput(), Mutation(false, false), Body("mapId", "pilotId", "copilotId", "crewIds", "forceVisitorsToLeave", "boardColonyAnimals", "boardColonyMechanoids", "requestId")),
                Get(ToolGroups.Observe, "mechanitor", "get_mechanitor", "A mechanitor's mechs as the Mechs tab and control group buttons show them (list_gizmos leaves those buttons out): canControlMechs with the reason, bandwidth, each control group (numbered from 1) with its work mode and mechs (drafted, controlled, energy), mechs beyond the bandwidth, and the work modes groups can take.", "/v1/pawns/{pawnId}/mechs", InputWithOptionalMap(true, new[] { "pawnId" }, Prop("pawnId", Str("The mechanitor's ThingID or load id.")))),
                Put(ToolGroups.PawnControl, "set-mech-control", "set_mech_control", "Set one of a mechanitor's control groups (controlGroup, from get_mechanitor): assign moves mechs the mechanitor oversees into it, as the Mechs tab does, then workMode sets its work mode for all its mechs, as the group button's menu does, only while the mechanitor can control mechs and for a group with mechs. Returns get_mechanitor's view after the change.", "/v1/pawns/{pawnId}/mechs/{controlGroup}", SetMechControlInput(), IdempotentMutation(), Body("mapId", "workMode", "assign")),
                Get(ToolGroups.Observe, "events", "get_events", "What the game is telling the player: alerts (with culprits: the pawns, things, or places they concern, up to 10 of culpritCount), letters waiting (text, expiry, quest, and a choice letter's options), and the History tab's letters and messages. Without since, history has the latest entries; with since (history.cursor from the last call), the entries after it, oldest first, with more if another page follows. repeated lists messages the game repeated since; reset means since was from another load, and incomplete that some entries may have been dropped. detail=normal adds alert explanations and letter texts in history.", "/v1/events", ObjectSchema(J(F("since", Str("history.cursor from the previous call.")), F("limit", Int("History entries; defaults to 20.", 1, 100)), F("detail", EnumString("Defaults to summary.", "summary", "normal", "full")))), "since"),
                Get(ToolGroups.Observe, "chat", "get_chat", "The in-game chat with the player (the assistant's button in the bottom bar; its name is a setting): entries after an id, each with id, from (player or assistant), text, at (UTC), and tick (left out without a game), plus lastId, logId (names this game process) and reset. after defaults to 0, which reads the whole chat (the last 300 entries, kept until the game closes, across loaded saves). waitSeconds waits off the game's main thread until the player writes something new after that id, or the time ends. If after is higher than lastId (a cursor kept from an earlier run), the whole chat is returned at once with reset: true, so keep logId with your cursor and expect a reset when it changes. Answers even while a save loads or saves. Works at the main menu; the window exists only in game.", "/v1/chat/messages", ObjectSchema(J(F("after", J(F("type", "integer"), F("minimum", 0), F("description", "Return entries with an id above this. Defaults to 0."))), F("waitSeconds", J(F("type", "integer"), F("minimum", 0), F("maximum", 50), F("description", "Wait up to this long for a player entry after `after`; returns at once if there is one. Defaults to 0."))))), "after", "waitSeconds"),
                PostAnyGame(ToolGroups.Observe, "send-message", "send_message", "Say something to the player in the in-game chat (shown in the chat window, kept whole) and as a game message; letter: true sends a letter titled with the assistant's name in the letter stack instead of the message. Returns the entry id. Needs no game: at the main menu it only joins the chat. Read the player's answers with get_chat.", "/v1/chat/messages", ObjectSchema(J(F("text", J(F("type", "string"), F("minLength", 1), F("maxLength", 4000), F("description", "The message, up to 4000 characters."))), F("letter", Bool("Send a letter titled with the assistant's name instead of a message. Defaults to false."))), "text"), AdditiveMutation(), Body("text", "letter")),
                Get(ToolGroups.Observe, "buildings", "list_buildings", "Colony buildings, compact by default; detail=normal adds size, passability, power, battery, fuel, and billGiver. category filters by production, power, bed, storage, or a defName substring; every bed has a `bed` object: ownerType (colonist, slave, prisoner, or animal), humanlike, forBabies (a crib), forPrisoners, forSlaves, inPrisonCell, deathrest (a deathrest casket), medical, slots, owners and occupants (each {ids:{id,loadId}, name, label}, as pawns are named elsewhere), and freeSlots: the slots the game would give a newcomer adult humanlike of the bed's own kind (RestUtility rules): none in a crib, an animal bed or a deathrest casket (animal beds count free slots without a patient); none in a prisoner bed outside a prison cell; a medical bed's slots without a patient; an unowned bed takes a colonist in one slot and a slave or prisoner in any; a partly owned bed takes no colonist (the game asks for a lover of an owner) and a slave or prisoner in a slot without an owner; include=[\"contents\"] adds storage contents.", "/v1/buildings", Input(Prop("category", BuildingCategory())), "category"),
                Get(ToolGroups.Observe, "building", "get_building", "One building by ThingID or load id: size, passability, power, fuel, bills, and storage contents; a bed also has the `bed` object list_buildings describes (owners and occupants are {ids, name, label} pawns).", "/v1/buildings/{id}", Required(Prop("id", Str("Building ThingID or load id from list_buildings.")))),
                Get(ToolGroups.Observe, "world", "list_world", "List world-level context: factions and world objects.", "/v1/world", Input()),
                Get(ToolGroups.Observe, "defs-search", "search_defs", "Search loaded defs by kind (any Def type without the Def suffix, aliases such as research, or all), query, and category. sourceMod is the defining mod, not later patchers.", "/v1/defs/search", Input(Prop("kind", DefKind()), Prop("query", Str("Search text for defName, label, or description.")), Prop("category", Str("Optional category filter."))), "kind", "query", "category"),
                Get(ToolGroups.Observe, "def", "get_def", "One def by defName, optionally of a kind as in search_defs. sourceMod is the defining mod, not later patchers. A research project also has what it needs to start, such as requiresMechanitor, and with a colony loaded canStartNow and the startRequirements not met.", "/v1/defs/{defName}", Required(Prop("defName", Str("Def name to retrieve.")), Prop("kind", DefKind())), "kind"),
                Put(ToolGroups.PawnControl, "set-pawn-drafted", "set_pawn_drafted", "Draft or undraft one player-controlled pawn by ThingID or load id.", "/v1/pawns/{pawnId}/drafted", RequiredWithMap(Prop("pawnId", Str("Pawn ThingID or load id.")), Prop("drafted", Bool("Whether the pawn should be drafted."))), IdempotentMutation(), Body("mapId", "drafted")),
                Put(ToolGroups.Administration, "set-pawn-work-priority", "set_pawn_work_priority", "Set a player pawn's priority for a work type: 0 disables it, 1 is highest, 4 lowest.", "/v1/pawns/{pawnId}/work/{workTypeDefName}", RequiredWithMap(Prop("pawnId", Str("Pawn ThingID or load id.")), Prop("workTypeDefName", Str("WorkTypeDef defName.")), Prop("priority", Int("Priority from 0 to 4.", 0, 4))), IdempotentMutation(), Body("mapId", "priority")),
                Put(ToolGroups.Administration, "set-pawn-assignment", "set_pawn_assignment", "Set one Assign-style pawn setting: schedule, policy, medical care, self-tend, hostility response, allowed area, carried medicine, or prisoner interaction.", "/v1/pawns/{pawnId}/assignments/{assignmentKind}", PawnAssignmentInput(), IdempotentMutation(), Body("mapId", "assignments", "policyKind", "policyId", "care", "enabled", "mode", "areaId", "count", "medicineDefName", "interactionModeDefName")),
                Put(ToolGroups.Orders, "designate-animal", "designate_animal", "Set or clear one animal's hunt, tame, or slaughter designation.", "/v1/animals/{pawnId}/designation", RequiredWithMap(Prop("pawnId", Str("Animal pawn ThingID or load id.")), Prop("action", AnimalDesignationAction())), IdempotentDestructiveMutation(), Body("mapId", "action")),
                Put(ToolGroups.Administration, "set-animal-training", "set_animal_training", "Set desired training flags for one colony animal by TrainableDef defName.", "/v1/animals/{pawnId}/training", RequiredWithMap(Prop("pawnId", Str("Colony animal pawn ThingID or load id.")), Prop("assignments", TrainingAssignments())), IdempotentMutation(), Body("mapId", "assignments")),
                Put(ToolGroups.Administration, "set-research-current", "set_research_project", "Set the current research project by ResearchProjectDef defName. A project that cannot start yet is refused naming what it needs, such as its prerequisites, a research bench, or a mechanitor. Returns blockers that would stop it progressing, such as a missing research bench.", "/v1/research/current", RequiredOnly(Prop("projectDefName", Str("ResearchProjectDef defName."))), IdempotentMutation(), Body("projectDefName")),
                Put(ToolGroups.Orders, "designate", "designate", "Order things by thingIds or by cell rectangles (optionally one defName): forbid, unforbid, haul, cut, harvest, chopWood, mine, deconstruct, or cancel. Uses the game's checks; each target is applied, alreadySatisfied, or rejected with the reason. haul marks things not hauled automatically; cut leaves grown trees, which chopWood fells; harvest takes ripe crops and wild plants. Unexplored cells are never mined. Acts on the map shown in game.", "/v1/designations", DesignateInput(), Mutation(true, true), Body("mapId", "kind", "thingIds", "rects", "defName")),
                Post(ToolGroups.Orders, "place-blueprint", "place_blueprint", "Place up to 50 blueprints (def, optional stuff and rotation, at x and z) with the game's build tool, so research and placement rules apply. def is a building or a floor: any TerrainDef the architect menu offers, such as WoodPlankFloor or CarpetRed (search_defs kind terrain), which takes no stuff or rotation and is checked by the game's floor rules (the terrain's affordances, research, a cell that already has it). A floor may be a rectangle: x, z to x2, z2 (corners in either order, each side at most 60, up to 3600 cells a call); each cell is tried alone, the ones that cannot take it are skipped, and the entry counts applied, alreadySatisfied and rejected cells with reasons (each reason with its count and first positions), the cost per cell and the total cost, and the work per cell. Each placement is applied, alreadySatisfied (with what is there: blueprint, frame, or built), or rejected with the reason; blockers lists missing materials or builders. check_placement finds spots, for floors too; remove_floor takes a floor off, and designate cancel cancels a floor blueprint not built yet. Acts on the map shown in game.", "/v1/blueprints", PlaceBlueprintInput(), IdempotentMutation(), Body("mapId", "placements", "requestId")),
                Post(ToolGroups.Orders, "remove-floor", "remove_floor", "Remove constructed floors from cells with the game's Remove floor tool, for mistakes: it marks each cell for a colonist with Construction to take the floor off (at once in god mode), leaving the ground under it. rects are cell rectangles (x, z, width, height). Each cell is applied, alreadySatisfied (already marked), or rejected with a reason, grouped with counts: natural ground has no floor to remove, a wall or rock fills the cell, a building needs the floor, or the cell is unexplored. cancel takes the pending removal orders off instead. blockers says when no colonist has Construction on. Acts on the map shown in game.", "/v1/floors/remove", RemoveFloorInput(), IdempotentDestructiveMutation(), Body("mapId", "rects", "cancel", "requestId")),
                Put(ToolGroups.Administration, "set-zone", "set_zone", "Create (kind and add, with requestId), grow, shrink, rename, or delete (by zoneId) a stockpile, growing or fishing zone (fishing needs Odyssey and the Fishing research; it takes only water with fish in it, and one kind of water, fresh or salt, for each zone). Cells are checked as the game's zone tools do; rejected cells are listed with reasons. A zone grows only into touching cells and keeps its connected part after removals. set_storage changes what a stockpile takes. The answer for a growing zone has roofs (roofedCells, thickRoofedCells, roofRemovalQueued) and a warnings entry when most of its cells are under a roof, which keeps out the sun; the zone is still made. A fishing zone answers with fishing: its waterType, fishableCells, fishPopulation, maxFishPopulation and what stops fishing. Acts on the map shown in game.", "/v1/zones", SetZoneInput(), Mutation(false, true), Body("mapId", "zoneId", "kind", "add", "remove", "delete", "label", "requestId")),
                Put(ToolGroups.Administration, "set-storage", "set_storage", "Set a stockpile's or storage building's priority and what it accepts. allow and disallow take category or thing names (such as FoodMeals or MealSimple), after allowAll or disallowAll; each entry is applied, alreadySatisfied, or rejected. Special filters (such as AllowRotten) change only when named; specialFiltersOff lists those still refusing part of an allowed entry, and fixedSpecialFiltersOff those the building refuses whatever its settings. accepts summarises the result as list_zones does.", "/v1/storage", SetStorageInput(), IdempotentMutation(), Body("mapId", "zoneId", "buildingId", "priority", "allowAll", "disallowAll", "allow", "disallow")),
                Put(ToolGroups.Administration, "set-growing-zone", "set_growing_zone", "Set a growing zone's crop (one the game's crop menu offers) and whether to sow it and cut other plants. Returns its growing state: sowableCells, sown, harvestable, averageGrowth, notGrowing with reasons (resting is the normal night rest, about 19:00 to 6:00; tooDark; temperature; other), and blockers such as noPlantableCells, outOfSeason, or noGrower. roofedCells counts the cells under a roof, and warnings says so when most of the zone is roofed (it never grows then, except under a sun lamp: paint noRoof with set_area or move it).", "/v1/growing", SetGrowingZoneInput(), IdempotentMutation(), Body("mapId", "zoneId", "plant", "allowSow", "allowCut")),
                Put(ToolGroups.Administration, "set-area", "set_area", "Paint rectangles into or out of the Home area (areaId home), an allowed area, or a roof area, rename or delete an allowed area, or create one by leaving out areaId (with requestId). Roof areas follow the game's roof tools: colonists with Construction remove the roofs in noRoof (never overhead mountain, refused per cell) and build them in buildRoof, and adding cells to either takes them out of the other; unexplored cells are refused. added reports roofsToRemove or roofsToBuild.", "/v1/areas", SetAreaInput(), Mutation(false, true), Body("mapId", "areaId", "label", "add", "remove", "delete", "requestId")),
                Put(ToolGroups.Administration, "set-plan", "set_plan", "Paint the planning overlay (Architect, Orders, Plan) with the game's own Plan tools, in one of its colours, or take cells out of it. Plans change nothing in the colony; they only mark cells for the player. color (a defName or the label the colour menu shows) is required to add; the valid colours are in every response and in the error for a wrong one. add paints rectangles as the Plan tool does: cells touching a plan of that colour join it, and a cell in a plan of another colour moves to this one (takenFromOtherColours counts them); cells already that colour are alreadySatisfied; the map edge is refused as in game. remove takes cells out as the Remove plan tool does (every colour unless color is given, which then removes only that colour; a cell with no plan is alreadySatisfied), and a plan split in two stays two plans. Returns added and removed (applied, alreadySatisfied, rejectedCount, rejected with reasons, outsideMap), plans (each colour's plan and cell counts on the map now) and colors. The player's selection is left as it was. Acts on the map shown in game.", "/v1/plans", SetPlanInput(), IdempotentDestructiveMutation(), Body("mapId", "color", "add", "remove", "requestId")),
                Post(ToolGroups.PawnControl, "order-pawn", "order_pawn", "Order one player pawn with the game's right-click checks: equip or wear (targetId of an item), move to x and z (to a standable cell nearby, given as destination), attack (targetId; ranged pawns are refused out of range, others melee), rescue a downed pawn, or tend a pawn. move, attack, and tend need a drafted pawn. The order replaces the current job; equip and wear can queue behind it instead, like shift-click. Returns jobIssued, alreadySatisfied, rejected with the game's reason, or awaitingInput when the game asks the player. Acts on the map shown in game.", "/v1/pawns/{pawnId}/orders", OrderPawnInput(), Mutation(true, true), Body("mapId", "order", "targetId", "x", "z", "queue", "requestId")),
                Get(ToolGroups.Observe, "traders", "list_traders", "The traders on a map that the colony could trade with now: trade caravans (visitor pawns that can trade) and orbital trade ships passing, each with a stable traderId, kind (caravan or orbital), label, traderKind, faction, ticksUntilDeparture (ships), canTrade with a reason when not, and negotiators: the colonists who could trade with it as the game allows (able to talk, not downed or in a mental state, Social not disabled, the permit a trader asks for, and for a caravan a path to it; for a ship a powered, reachable comms console and a powered orbital trade beacon), with their price improvement and, for a ship, the console used. unavailable says why the others cannot. Changes nothing; no window opens. get_trade lists the goods and execute_trade deals.", "/v1/traders", InputWithOptionalMap(true, new string[0])),
                Get(ToolGroups.Observe, "trade", "get_trade", "What a trader and a colonist negotiating would trade, as the trade window shows it, read through the game's own trade session, which opens and closes inside the call (no window, nothing left behind). Each tradeable has a stable key, label, defName, colonyCount and traderCount, buyPrice (what the colony pays per unit) and sellPrice (what it gets) at this negotiator's prices, and whether the trader and the colony will trade it. The summary has both sides' silver. Key format: def[:stuff][@quality] for items, such as Steel, Apparel_Parka:Leather_Wolf@Good or MeleeWeapon_LongSword:Steel@Normal, with #<thingNumber> added where one key covers several tradeables or the item never stacks (hit point bands, weapons, apparel, genepacks), the number being the lowest thing number on the trader's side (the colony's when the trader has none), which hauling or eating the colony's stacks does not change; pawn:<thingId> for animals and people. Any thing of a tradeable finds it, so a key still works after a stack was used up. The keys stay the same between calls even though the game builds its tradeables again each session, so use them in execute_trade. Lists are long: filter with query (text in the label, defName or key) or def (exact defName), page with limit and cursor; detail summary gives short rows, normal adds stuff, quality, hit points, market value and pawn ids. Needs a trader that list_traders says canTrade, and no trade window open in game.", "/v1/trade", Input(new[] { "traderId" }, Prop("traderId", Str("traderId from list_traders.")), Prop("negotiatorId", Str("A colonist from that trader's negotiators, whose prices apply. Defaults to the one with the best price improvement.")), Prop("query", Str("Text to find in the label, defName or key.")), Prop("def", Str("Exact ThingDef defName, such as Silver or Steel."))), "traderId", "negotiatorId", "query", "def"),
                Post(ToolGroups.Orders, "execute-trade", "execute_trade", "Trade with a caravan or an orbital ship as the trade window does, through the game's own TradeSession and deal execution (no window opens, and the negotiator does not walk anywhere). buy and sell are lists of {key, count} with keys from get_trade (def[:stuff][@quality][#thingNumber], or pawn:<thingId>); an item is bought or sold, not both. Every count is checked first against what each side has and will trade, and the silver as the window checks it: the colony must afford the net cost, and the trader must be able to pay what it owes; the deal runs only if all pass, and refusals say why (a ship takes only goods near a powered orbital trade beacon and its silver is only that near a beacon; a caravan takes goods in the home area or storage). The game then settles it: a caravan's goods are placed near the trader and a ship's arrive by drop pod near a beacon, which the answer reports. The answer verifies the result: silver before and after, each item's counts before and after, where the goods went, and warnings when anything differs. Optional maxColonyCost and minColonyGain guard the silver (refused before anything is traded if prices moved since get_trade). Two lines on the same tradeable (identical animals, or stacks the game trades as one) are refused; give one line with the total. Shown in game as a message. A requestId retry returns the original result.", "/v1/trade", ExecuteTradeInput(), Mutation(false, true), Body("mapId", "traderId", "negotiatorId", "buy", "sell", "maxColonyCost", "minColonyGain", "requestId")),
                Post(ToolGroups.GameSettings, "fire-incident", "fire_incident", "For testing only; refused unless the player used the Allow test incidents in this colony button on the Safety tab of RimMCP's settings for the loaded world, which no tool can do, so it works only in the colony they chose. expectedLoadId is required. Fires one incident on a map now, with the storyteller's default parameters for it, forced: TraderCaravanArrival, OrbitalTraderArrival, or RaidEnemy (with optional points, default 60, so a colony can practise on a small raid, such as capturing a downed raider). Nothing else can be fired. Returns whether it fired and the letter it produced, with the faction, and for a raid its strategy, arrival and pawn count.", "/v1/incidents", FireIncidentInput(), Mutation(false, true), Body("mapId", "incident", "points", "requestId")),
                Put(ToolGroups.Time, "set-game-speed", "set_game_speed", "Pause the game or set its speed. Also ends any running advance_time.", "/v1/time/speed", RequiredOnly(Prop("speed", EnumString("Game speed. Ultrafast needs development mode.", "Paused", "Normal", "Fast", "Superfast", "Ultrafast"))), IdempotentMutation(), Body("speed")),
                Post(ToolGroups.Time, "advance-time", "advance_time", "Run the game up to 24 in-game hours, then pause; it stops and pauses early on a stopOn condition, and reports what happened and why it ended. One run at a time; a requestId retry returns the existing run (the last 32 are kept). waitSeconds waits for the result; otherwise follow with get_advance. Cancelling the call does not stop the run; set_game_speed does.", "/v1/time/advance", AdvanceTimeInput(), Mutation(false, false), Body("hours", "speed", "stopOn", "requestId"), "waitSeconds"),
                Get(ToolGroups.Observe, "get-advance", "get_advance", "The game's tick and speed, and an advance_time run (the latest, or runId): its status, what happened, and why it ended. waitSeconds waits for it to end.", "/v1/time/advance", InputWithOptionalMap(false, new string[0], Prop("runId", J(F("type", "integer"), F("minimum", 1), F("description", "Run id returned by advance_time. Defaults to the most recent run."))), Prop("waitSeconds", WaitSeconds())), "runId", "waitSeconds"),
                Get(ToolGroups.Observe, "get-operation", "get_operation", "An operation by operationId (a save, load, world generation, site search, and so on): its state (queued, running, awaitingConfirmation, succeeded, failed, unverified, declined, cancelled, revoked, or interruptedByChange), step, the game's pending question, and result. Works while RimWorld loads and across game changes. Running operations and the last 32 finished are kept, and requestIds of the last 1,000 requests. waitSeconds waits for it to finish.", "/v1/operations/{operationId}", InputWithOptionalMap(false, new[] { "operationId" }, Prop("operationId", Str("Operation id returned by the tool that started it.")), Prop("waitSeconds", OperationWaitSeconds())), "waitSeconds"),
                PostAnyGame(ToolGroups.Observe, "cancel-operation", "cancel_operation", "Stop an operation at its next safe step, keeping what it did; an uninterruptible step such as loading finishes first. Needs the tool that started it to be on. Works while RimWorld loads.", "/v1/operations/{operationId}/cancel", RequiredOnly(Prop("operationId", Str("Operation id returned by the tool that started it."))), IdempotentMutation(), Body()),
                Get(ToolGroups.Observe, "list-saves", "list_saves", "Save files, newest first: name, time, size, game version, whether its mods match the running ones, and commitment mode. loadedColony says whether the loaded colony is in commitment mode. Works at the main menu.", "/v1/saves", PagedInput()),
                Post(ToolGroups.GameSetup, "save-game", "save_game", "Save the colony under a name (an operation; see get_operation). It succeeds only when verified, since the game hides its own save errors: the file is complete and nothing was logged as an error while saving. failed or unverified means don't rely on it. overwrite replaces an existing save. Not in commitment mode." + OperationRetries, "/v1/saves", SaveGameInput(), Mutation(false, true), Body("name", "overwrite", "requestId"), "waitSeconds"),
                Post(ToolGroups.GameSetup, "load-game", "load_game", "Load a save (an operation; see get_operation). With a colony loaded, give saveFirst (a save name) or discardUnsaved: true; saving first pauses and holds the game until it is replaced, and a failed save stops the load. If the save's version or mods differ, the game asks the player and the operation waits (awaitingConfirmation). Not while a commitment-mode game is loaded." + OperationRetries, "/v1/session/load", ReplaceInput(true), Mutation(false, true), Body("name", "saveFirst", "discardUnsaved", "overwrite", "requestId"), "waitSeconds"),
                Post(ToolGroups.GameSetup, "leave-game", "leave_game", "Return to the main menu (an operation; see get_operation). Give saveFirst (a save name) or discardUnsaved: true; saving first pauses and leaves in the same moment, and a failed save stops it. Commitment-mode games save to their own slot, as in game, and take neither." + OperationRetries, "/v1/session/leave", ReplaceInput(false), Mutation(false, true), Body("saveFirst", "discardUnsaved", "overwrite", "requestId"), "waitSeconds"),
                Get(ToolGroups.Observe, "list-scenarios", "list_scenarios", "Scenarios for a new game, as the scenario screen lists them, and whether RimMCP can set each up (supported); manualScreens lists screens to finish in game. Works at the main menu.", "/v1/setup/scenarios", PagedInput()),
                Get(ToolGroups.Observe, "get-setup", "get_setup", "The new game being set up: its screen (stage), revision, choices, and options. Setup commands take this revision as expectedRevision and are refused if anyone, such as the player, changed the setup since (lastChangeExternal); handoff says when to finish a screen in game. At the customIdeoligion stage it shows the ideoligion, each precept's id and box options, the meme catalog, and blocksNext.", "/v1/setup", ObjectSchema(J(F("include", J(F("type", "array"), F("items", J(F("type", "string"), F("enum", A("preceptOptions")))), F("description", "preceptOptions adds every option the custom ideoligion screen's Add buttons offer, allowed or with the reason.")))))),
                PostAnyGame(ToolGroups.Observe, "find-starting-sites", "find_starting_sites", "Search the world for settleable starting tiles (an operation; see get_operation), longest growing period first, by biome, hilliness, river, road, coast, temperature, rainfall, growing days, and distance to other factions' settlements, optionally leaving out tiles that would cost goodwill. Each site names its nearest counted settlement and any it encroaches on. Needs the starting site screen." + OperationRetries, "/v1/setup/sites/search", SiteSearchInput(), ReadOnly(), Body("biomes", "hilliness", "river", "road", "coastal", "minTemperature", "maxTemperature", "minRainfall", "maxRainfall", "minGrowingDays", "minSettlementDistance", "maxSettlementDistance", "settlementRelations", "avoidEncroaching", "limit", "requestId"), "waitSeconds"),
                Post(ToolGroups.GameSetup, "start-setup", "start_setup", "Start setting up a new game from a scenario (an operation; see get_operation), opening the game's setup screens as New colony does. With a colony loaded, give saveFirst or discardUnsaved, as for leave_game. Then: set_setup_storyteller, generate_world, choose_starting_site, set_setup_ideoligion (Ideology), set_starting_pawns, and start_game." + OperationRetries, "/v1/setup", StartSetupInput(), Mutation(false, true), Body("scenario", "category", "saveFirst", "discardUnsaved", "overwrite", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "cancel-setup", "cancel_setup", "Abandon the new game being set up, dropping its world and colonists, and return to the main menu (an operation; see get_operation)." + OperationRetries, "/v1/setup/cancel", ObjectSchema(J(F("requestId", RequestIdProperty()), F("waitSeconds", OperationWaitSeconds()))), Mutation(false, true), Body("requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "setup-back", "setup_back", "Go back one setup screen, as its Back button does. Choices made on later screens may be lost, as in game.", "/v1/setup/back", RevisionInput(), Mutation(false, false), Body("expectedRevision")),
                PostAnyGame(ToolGroups.GameSetup, "set-setup-storyteller", "set_setup_storyteller", "Choose the storyteller, difficulty, and commitment mode, then go on to the world screen. For the custom difficulty, custom sets the panel's controls: base is the preset to start from (default: the current custom values, or Rough), and settings sets controls by name, within their own ranges and steps, as get_setup lists them.", "/v1/setup/storyteller", StorytellerSetupInput(), Mutation(false, false), Body("storyteller", "difficulty", "commitmentMode", "custom", "expectedRevision")),
                PostAnyGame(ToolGroups.GameSetup, "generate-world", "generate_world", "Set the world screen's options and generate the world (an operation; see get_operation), ending at the starting site screen. Options left out keep their values. Other requests wait while it generates." + OperationRetries, "/v1/setup/world", WorldSetupInput(), Mutation(false, false), Body("seed", "coverage", "rainfall", "temperature", "population", "landmarkDensity", "pollution", "expectedRevision", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "choose-starting-site", "choose_starting_site", "Choose the starting tile, and optionally map size and season, then go on (an operation; see get_operation). The game's checks apply; settling near another faction makes the game ask (awaitingConfirmation), for the player or, with unattended setup, answer_confirmation." + OperationRetries, "/v1/setup/site", SiteSetupInput(), Mutation(false, false), Body("tileId", "mapSize", "startingSeason", "expectedRevision", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "set-setup-ideoligion", "set_setup_ideoligion", "Choose the ideoligion (Ideology). classic and preset (with an optional structure meme) go on to the next screen; saved loads a file (an operation, since the game may ask about its version or mods); customFixed and customFluid create one from structure and memes under the meme dialogs' rules (one structure; 1 to 4 memes, exactly 1 if fluid; none excluding another), for edit_setup_ideoligion to change.", "/v1/setup/ideoligion", IdeoligionSetupInput(), Mutation(false, false), Body("mode", "preset", "structure", "memes", "file", "expectedRevision", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "edit-setup-ideoligion", "edit_setup_ideoligion", "Edit the custom ideoligion with the screen's rules. Parts apply in order, each applied, alreadySatisfied, or rejected with the game's reason: randomize; structure and memes (precepts, styles, and description then regenerate, so give memes first; a rejection stops the rest); culture; styles; precepts (add an option an Add button offers, or by id replaceWith, regenerate, rename, or remove, as its box allows; new ids carry through the request); names. done runs the screen's Next. Refused while a dialog is open. With no ideoligion yet, structure and memes create one.", "/v1/setup/ideoligion/edit", EditIdeoligionInput(), Mutation(false, true), Body("randomize", "structure", "memes", "culture", "styles", "precepts", "name", "adjective", "memberName", "done", "expectedRevision")),
                PostAnyGame(ToolGroups.GameSetup, "set-starting-pawns", "set_starting_pawns", "Arrange, reroll, and rename starting colonists (an operation; see get_operation), in order: order (as dragging does; the first startingCount start), preferences (age and xenotype with Biotech, rerolling the slot), rerolls (Randomize until a colonist meets its criteria or maxAttempts runs out), then names. Slots refer to the new order. The result says what matched and what is missing, with the roster. Stops if anyone else changes the setup." + OperationRetries, "/v1/setup/pawns", PawnsSetupInput(), Mutation(false, true), Body("order", "preferences", "rerolls", "names", "expectedRevision", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "start-game", "start_game", "Start the colony from the last setup screen (an operation; see get_operation); the result has the new loadId. The player approves this exact setup in game first (awaitingConfirmation) unless unattended setup is on, and a change while asking withdraws it. The game also asks if no colonist can do a required job." + OperationRetries, "/v1/setup/start", RevisionInput(true), Mutation(false, false), Body("expectedRevision", "requestId"), "waitSeconds"),
                PostAnyGame(ToolGroups.GameSetup, "answer-confirmation", "answer_confirmation", "Answer the game's question during an operation, by confirmationId from get_operation, such as settling near a faction. Only with unattended setup on; otherwise the player answers in game. Refused once the question is stale.", "/v1/operations/{operationId}/answer", AnswerInput(), Mutation(false, false), Body("confirmationId", "accept")),
                RouteOnly("tools", "GET", "/v1/tools"),
                RouteOnly("access", "GET", "/v1/access")
            };
        }

        // How long an operation's requestId is remembered: OperationRunner.MaxRequestRecords.
        private const string OperationRetries = " A requestId retry returns the original operation.";

        // An operation outlives the game it started in, so acting on it does not depend on which game
        // is loaded: no expectedLoadId.
        // Setup commands, likewise, act on the setup at a revision rather than on a loaded game.
        private static ToolSpec PostAnyGame(string group, string handlerId, string name, string description, string pathTemplate, Dictionary<string, object> inputSchema, Dictionary<string, object> annotations, string[] bodyKeys, params string[] queryKeys)
        {
            return new ToolSpec(handlerId, group, name, description, "POST", pathTemplate, queryKeys, bodyKeys, inputSchema, annotations, true);
        }

        private static Dictionary<string, object> RequestIdProperty()
        {
            return J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries."));
        }

        private static Dictionary<string, object> ExpectedRevision()
        {
            return J(F("type", "integer"), F("minimum", 0), F("description", "get_setup's revision; refused if the setup changed since."));
        }

        private static Dictionary<string, object> StrArray(string description)
        {
            return J(F("type", "array"), F("items", J(F("type", "string"))), F("maxItems", 50), F("description", description));
        }

        private static Dictionary<string, object> RevisionInput(bool operation = false)
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["expectedRevision"] = ExpectedRevision();
            if (operation)
            {
                props["requestId"] = RequestIdProperty();
                props["waitSeconds"] = OperationWaitSeconds();
            }
            return ObjectSchema(props, "expectedRevision");
        }

        private static Dictionary<string, object> StartSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["scenario"] = Str("Scenario name, as list_scenarios shows it, such as Crashlanded.");
            props["category"] = Str("The scenario's category from list_scenarios, such as FromDef for a built-in one or CustomLocal for the player's own. Needed only when two share a name.");
            props["saveFirst"] = Str("When a colony is loaded: save it under this name first. Give this or discardUnsaved.");
            props["discardUnsaved"] = Bool("When a colony is loaded: drop any unsaved changes. Give this or saveFirst.");
            props["overwrite"] = Bool("Let saveFirst replace an existing save with that name.");
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props, "scenario");
        }

        private static Dictionary<string, object> StorytellerSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["storyteller"] = Str("StorytellerDef name, such as Cassandra, Phoebe, or Randy.");
            props["difficulty"] = Str("DifficultyDef name: a preset, such as Peaceful, Easy, Medium, Rough, Hard, or Extreme, or the custom difficulty.");
            props["custom"] = J(
                F("type", "object"),
                F("description", "With the custom difficulty: the panel's settings."),
                F("properties", J(
                    F("base", Str("A preset to start from, as the panel's Reset menu does.")),
                    F("settings", J(
                        F("type", "array"),
                        F("maxItems", 80),
                        F("items", J(
                            F("type", "object"),
                            F("properties", J(
                                F("setting", Str("The setting's name, as get_setup lists it, such as threatScale or allowMortars.")),
                                F("value", J(F("type", "number"), F("description", "A slider's value, in its range and steps."))),
                                F("enabled", Bool("A checkbox, as the panel shows it.")))),
                            F("required", A("setting")),
                            F("additionalProperties", false))))))),
                F("additionalProperties", false));
            props["commitmentMode"] = Bool("true for commitment mode (one save, kept as you play), false to save and reload any time.");
            props["expectedRevision"] = ExpectedRevision();
            return ObjectSchema(props, "storyteller", "difficulty", "commitmentMode", "expectedRevision");
        }

        private static Dictionary<string, object> WorldSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["seed"] = Str("World seed.");
            props["coverage"] = J(F("type", "integer"), F("enum", A(30, 50, 100)), F("description", "Percent of the planet to generate."));
            props["rainfall"] = Str("Overall rainfall, as get_setup lists the options, such as Normal.");
            props["temperature"] = Str("Overall temperature, as get_setup lists the options, such as Normal.");
            props["population"] = Str("Overall population, as get_setup lists the options, such as Normal.");
            props["landmarkDensity"] = Str("Landmark density (Odyssey), as get_setup lists the options.");
            props["pollution"] = J(F("type", "number"), F("minimum", 0), F("maximum", 100), F("description", "Percent of the world polluted (Biotech)."));
            props["expectedRevision"] = ExpectedRevision();
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props, "expectedRevision");
        }

        private static Dictionary<string, object> SiteSearchInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["biomes"] = StrArray("BiomeDef names to accept, such as TemperateForest or AridShrubland.");
            props["hilliness"] = StrArray("Hilliness to accept: Flat, SmallHills, LargeHills, or Mountainous.");
            props["river"] = Bool("true for tiles with a river, false for tiles without.");
            props["road"] = Bool("true for tiles with a road, false for tiles without.");
            props["coastal"] = Bool("true for coastal tiles, false for inland ones.");
            props["minTemperature"] = J(F("type", "number"), F("description", "Lowest yearly average temperature, in C."));
            props["maxTemperature"] = J(F("type", "number"), F("description", "Highest yearly average temperature, in C."));
            props["minRainfall"] = J(F("type", "number"), F("minimum", 0), F("description", "Least rainfall, in mm a year."));
            props["maxRainfall"] = J(F("type", "number"), F("minimum", 0), F("description", "Most rainfall, in mm a year."));
            props["minGrowingDays"] = Int("Shortest growing period, in days of the 60-day year (60 is year-round).", 0, 60);
            props["minSettlementDistance"] = J(F("type", "number"), F("minimum", 0), F("description", "Least distance, in world tiles, to the nearest counted settlement."));
            props["maxSettlementDistance"] = J(F("type", "number"), F("minimum", 0), F("description", "Most distance, in world tiles, to the nearest counted settlement; a site needs one within it."));
            props["settlementRelations"] = StrArray("Which settlements count for the distances, by their faction's relation to the player: Ally, Neutral, or Hostile. All, when left out.");
            props["avoidEncroaching"] = Bool("Leave out tiles near enough to a settlement that its faction would lose goodwill, as the game warns.");
            props["limit"] = Int("Most sites to return. Defaults to 10.", 1, 50);
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props);
        }

        private static Dictionary<string, object> SiteSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["tileId"] = J(F("type", "integer"), F("minimum", 0), F("description", "Surface tile id, as find_starting_sites gives it."));
            props["mapSize"] = J(F("type", "integer"), F("enum", A(200, 225, 250, 275, 300, 325)), F("description", "Map size in cells along each side. Defaults to the screen's choice."));
            props["startingSeason"] = Str("Starting season: Spring, Summer, Fall, Winter, or Undefined for the game's choice.");
            props["expectedRevision"] = ExpectedRevision();
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props, "tileId", "expectedRevision");
        }

        private static Dictionary<string, object> IdeoligionSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["mode"] = EnumString("classic plays without ideoligion mechanics; preset starts from a preset; saved loads a saved ideoligion; customFixed and customFluid create one from structure and memes.", "classic", "preset", "saved", "customFixed", "customFluid");
            props["preset"] = Str("With mode preset: the IdeoPresetDef name, as get_setup lists them.");
            props["structure"] = Str("With mode preset: a structure MemeDef name, as get_setup lists them; defaults to the preset's own, or a random one. With a custom mode: the structure meme, required.");
            props["memes"] = StrArray("With a custom mode: the normal MemeDef names, 1 to 4 (exactly 1 for customFluid).");
            props["file"] = Str("With mode saved: the saved ideoligion's file name, as get_setup lists them.");
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            props["expectedRevision"] = ExpectedRevision();
            return ObjectSchema(props, "mode", "expectedRevision");
        }

        private static Dictionary<string, object> EditIdeoligionInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["randomize"] = EnumString("Randomize all, or only the precepts, as the screen's buttons do; applied first.", "all", "precepts");
            props["structure"] = Str("The structure MemeDef name.");
            props["memes"] = StrArray("The normal MemeDef names, replacing the current ones: 1 to 4, or exactly 1 on a new fluid ideoligion.");
            props["culture"] = Str("CultureDef name, as get_setup lists them.");
            props["styles"] = StrArray("Up to three StyleCategoryDef names, the most dominant first, as get_setup lists them.");
            props["precepts"] = J(
                F("type", "array"),
                F("maxItems", 40),
                F("description", "Precept edits, in order. Each does one thing."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("add", J(
                            F("type", "object"),
                            F("description", "Add an option an Add button offers, as get_setup with include preceptOptions lists it."),
                            F("properties", J(
                                F("precept", Str("PreceptDef name.")),
                                F("pattern", Str("RitualPatternDef name, for a ritual listed with one.")),
                                F("thing", Str("ThingDef name, for a building, apparel, or other thing choice.")),
                                F("weapons", Str("WeaponClassPairDef name, for noble and despised weapons.")),
                                F("xenotype", Str("XenotypeDef name, for a preferred xenotype.")))),
                            F("required", A("precept")),
                            F("additionalProperties", false))),
                        F("id", J(F("type", "integer"), F("description", "An existing precept's id, from get_setup."))),
                        F("replaceWith", Str("With id: another PreceptDef for the precept's issue, from its replaceWith.")),
                        F("regenerate", Bool("With id: regenerate it, where its box offers that.")),
                        F("rename", Str("With id: a new name, up to 32 letters, digits, spaces, apostrophes, and hyphens.")),
                        F("remove", Bool("With id: remove it, where its box offers that.")))),
                    F("additionalProperties", false))));
            props["name"] = Str("The ideoligion's name, up to 40 letters, digits, spaces, apostrophes, and hyphens.");
            props["adjective"] = Str("Its adjective, likewise.");
            props["memberName"] = Str("What a member is called, likewise.");
            props["done"] = Bool("After the edits, go on to the next screen, as Next does.");
            props["expectedRevision"] = ExpectedRevision();
            return ObjectSchema(props, "expectedRevision");
        }

        private static Dictionary<string, object> PawnsSetupInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["order"] = J(F("type", "array"), F("items", J(F("type", "integer"), F("minimum", 0))), F("maxItems", 50), F("description", "Every slot, once, in the new order, as get_setup's roster numbers them."));
            props["preferences"] = J(
                F("type", "array"),
                F("maxItems", 20),
                F("description", "Generation preferences per slot (Biotech). Changing one rerolls the colonist, except xenotype anyNonArchite."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("slot", Int("Colonist slot, in the order after order.", 0, 50)),
                        F("stage", EnumString("Age stage.", "Adult", "Child", "Baby")),
                        F("xenotype", Str("XenotypeDef name, or anyNonArchite.")))),
                    F("required", A("slot")),
                    F("additionalProperties", false))));
            props["rerolls"] = J(
                F("type", "array"),
                F("maxItems", 20),
                F("description", "Colonists to reroll until they meet the criteria, in order."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("slot", Int("Colonist slot, 0 first, as get_setup's roster shows it.", 0, 50)),
                        F("skills", J(
                            F("type", "array"),
                            F("maxItems", 12),
                            F("description", "Minimum skills."),
                            F("items", J(
                                F("type", "object"),
                                F("properties", J(
                                    F("skill", Str("SkillDef name, such as Shooting, Melee, Construction, Mining, Cooking, Plants, Animals, Crafting, Artistic, Medicine, Social, or Intellectual.")),
                                    F("min", Int("Lowest level.", 0, 20)),
                                    F("passion", EnumString("Least passion. Defaults to none.", "None", "Minor", "Major")))),
                                F("required", A("skill", "min")),
                                F("additionalProperties", false))))),
                        F("traits", StrArray("TraitDef names the colonist must have, such as Industriousness or Tough.")),
                        F("excludeTraits", StrArray("TraitDef names the colonist must not have, such as Pyromaniac.")),
                        F("canDo", StrArray("WorkTypeDef names the colonist must be able to do, such as Doctor, Hunting, or Firefighter.")),
                        F("xenotypes", StrArray("XenotypeDef names the colonist may be (Biotech), such as Baseliner or Hussar.")),
                        F("minAge", Int("Youngest biological age.", 0, 200)),
                        F("maxAge", Int("Oldest biological age.", 0, 200)),
                        F("maxAttempts", Int("Most rerolls for this slot. Defaults to 100.", 1, 500)))),
                    F("required", A("slot")),
                    F("additionalProperties", false))));
            props["names"] = J(
                F("type", "array"),
                F("maxItems", 20),
                F("description", "Names to give colonists, after any rerolls."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("slot", Int("Colonist slot, 0 first.", 0, 50)),
                        F("first", Str("First name.")),
                        F("nick", Str("Nickname, shown in game. Defaults to the first name.")),
                        F("last", Str("Last name.")))),
                    F("required", A("slot", "first", "last")),
                    F("additionalProperties", false))));
            props["expectedRevision"] = ExpectedRevision();
            props["requestId"] = RequestIdProperty();
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props, "expectedRevision");
        }

        private static Dictionary<string, object> AnswerInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["operationId"] = Str("The operation waiting for an answer.");
            props["confirmationId"] = Str("The confirmationId get_operation shows for the question.");
            props["accept"] = Bool("true to go ahead, as the game's confirm button; false to go back.");
            return ObjectSchema(props, "operationId", "confirmationId", "accept");
        }

        private static Dictionary<string, object> SafeRetry()
        {
            return J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the first result without acting again." + RetryWindow));
        }

        private static Dictionary<string, object> AnswerLetterInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["letterId"] = J(F("type", "integer"), F("minimum", 0), F("description", "The letter's id from get_events."));
            props["option"] = Str("The option's id from the letter's options in get_events.");
            props["revision"] = Str("The letter's revision from get_events, with option.");
            props["dismiss"] = Bool("Dismiss the letter instead of answering it, as right-clicking it does.");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "letterId");
        }

        private static Dictionary<string, object> RespondToQuestInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["questId"] = J(F("type", "integer"), F("minimum", 0), F("description", "The quest's id from list_quests."));
            props["action"] = EnumString("accept an offer; dismiss a quest to the Historical tab, or restore it.", "accept", "dismiss", "restore");
            props["reward"] = J(F("type", "integer"), F("minimum", 0), F("description", "For accept: the index of one of the quest's rewardChoices."));
            props["accepter"] = Str("For accept: a colonist's id from the quest's accepters.");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "questId", "action");
        }

        private static Dictionary<string, object> AnswerDialogInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["interactionId"] = Str("The dialog's interactionId.");
            props["page"] = J(F("type", "integer"), F("minimum", 1), F("description", "The page the options were read from."));
            props["option"] = Str("The option's id on that page.");
            props["value"] = J(F("type", "integer"), F("description", "For a count dialog: the count, within its valueRange."));
            props["cancel"] = Bool("Close the dialog as Escape does, instead of choosing an option.");
            props["aimId"] = Str("For an answer that asks for a target: a thing's ThingID or load id.");
            props["aimX"] = Int("For an answer that asks for a target: cell x.", 0, 1000);
            props["aimZ"] = Int("For an answer that asks for a target: cell z.", 0, 1000);
            props["factionName"] = J(F("type", "string"), F("maxLength", 64), F("description", "For a naming dialog that asks for it: the faction's name."));
            props["settlementName"] = J(F("type", "string"), F("maxLength", 64), F("description", "For a naming dialog that asks for it: the settlement's name."));
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "interactionId", "page");
        }

        private static Dictionary<string, object> DismissDialogInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["windowId"] = Str("The window's windowId from list_dialogs' unsupported.");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "windowId");
        }

        private static Dictionary<string, object> AddSurgeryBillInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["pawnId"] = Str("Pawn ThingID or load id.");
            props["recipeDefName"] = Str("The operation's recipeDefName from list_surgeries.");
            props["partIndex"] = J(F("type", "integer"), F("minimum", 0), F("description", "The body part's index from the option's part in list_surgeries; only for operations done on a body part."));
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the bill it added instead of adding another." + RetryWindow));
            return ObjectSchema(props, "pawnId", "recipeDefName");
        }

        private static Dictionary<string, object> SetMechControlInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["pawnId"] = Str("The mechanitor's ThingID or load id.");
            props["controlGroup"] = J(F("type", "string"), F("pattern", "^[1-9][0-9]*$"), F("description", "The control group's number, from 1, as get_mechanitor lists it, such as \"1\"."));
            props["workMode"] = J(F("type", "string"), F("description", "A MechWorkModeDef from get_mechanitor's workModes."), F("examples", A("Work", "Escort", "Recharge", "SelfShutdown")));
            props["assign"] = StrArray("Ids of mechs the mechanitor oversees to move into this group, from get_mechanitor.");
            return ObjectSchema(props, "pawnId", "controlGroup");
        }

        private static Dictionary<string, object> AssignOwnerInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["buildingId"] = Str("The bed's or building's ThingID or load id.");
            props["pawnId"] = Str("The pawn's ThingID or load id.");
            props["action"] = EnumString("Defaults to assign.", "assign", "unassign");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "buildingId", "pawnId");
        }

        private static Dictionary<string, object> ChoosePawnActionInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["pawnId"] = Str("Pawn ThingID or load id.");
            props["targetId"] = Str("The thing the menu was read on, as in list_pawn_actions.");
            props["x"] = Int("The cell the menu was read on: x.", 0, 1000);
            props["z"] = Int("The cell the menu was read on: z.", 0, 1000);
            props["revision"] = Str("The menu's revision from list_pawn_actions.");
            props["option"] = Str("The option's id.");
            props["aimId"] = Str("For a mod's option that asks for a target: a thing's ThingID or load id.");
            props["aimX"] = Int("For a mod's option that asks for a target: cell x.", 0, 1000);
            props["aimZ"] = Int("For a mod's option that asks for a target: cell z.", 0, 1000);
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "pawnId", "revision", "option");
        }

        private static Dictionary<string, object> SetBuildingToggleInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["buildingId"] = Str("The building's ThingID or load id.");
            props["gizmo"] = Str("The toggle's id from list_gizmos.");
            props["revision"] = Str("The buttons' revision from list_gizmos.");
            props["on"] = Bool("Whether the toggle should be on.");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "buildingId", "gizmo", "revision", "on");
        }

        private static Dictionary<string, object> UseGizmoInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["thingId"] = Str("The building's or pawn's ThingID or load id.");
            props["gizmo"] = Str("The button's id from list_gizmos.");
            props["revision"] = Str("The buttons' revision from list_gizmos.");
            props["on"] = Bool("For a toggle: whether it should be on.");
            props["targetId"] = Str("For a target button: a thing's or pawn's ThingID or load id.");
            props["x"] = Int("For a target button: cell x.", 0, 1000);
            props["z"] = Int("For a target button: cell z.", 0, 1000);
            props["destinationX"] = Int("For a two-step ability: the destination's x.", 0, 1000);
            props["destinationZ"] = Int("For a two-step ability: the destination's z.", 0, 1000);
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "thingId", "gizmo", "revision");
        }

        private static Dictionary<string, object> PrepareGravshipLaunchInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["thingId"] = Str("The pilot console's ThingID or load id, as list_buildings gives it.");
            props["pilotId"] = Str("The pawn who flies: a ThingID or load id. Required, since the window cannot begin without a pilot.");
            props["copilotId"] = Str("The copilot, if any: a ThingID or load id.");
            props["crewIds"] = StrArray("Pawns who board as crew, by ThingID or load id. A pawn is only one of pilot, copilot, or crew (the same pawn under two id forms counts as one). Given, every other candidate is set to Not participating, and an empty list means no crew. Left out, the crew the game chose for itself is kept.");
            props["forceVisitorsToLeave"] = Bool("The window's checkbox that makes visitors leave. The game's default, on, when left out.");
            props["boardColonyAnimals"] = Bool("The window's checkbox that boards colony animals. The game's default, on, when left out.");
            props["boardColonyMechanoids"] = Bool("The window's checkbox that boards colony mechanoids (Biotech only). The game's default, on, when left out.");
            props["requestId"] = SafeRetry();
            return ObjectSchema(props, "thingId", "pilotId");
        }

        private static Dictionary<string, object> OperationWaitSeconds()
        {
            return J(F("type", "number"), F("minimum", 0), F("maximum", 30), F("description", "Seconds to wait for it to finish before replying."));
        }

        private static Dictionary<string, object> SaveGameInput()
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            props["name"] = Str("Save name: the file name without .rws, as list_saves shows it.");
            props["overwrite"] = Bool("Replace an existing save with this name.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries."));
            props["waitSeconds"] = OperationWaitSeconds();
            return ObjectSchema(props, "name");
        }

        private static Dictionary<string, object> ReplaceInput(bool load)
        {
            Dictionary<string, object> props = new Dictionary<string, object>();
            if (load)
            {
                props["name"] = Str("The save to load, as list_saves shows it.");
            }
            props["saveFirst"] = Str("Save the loaded colony under this name first. Give this or discardUnsaved when a colony is loaded.");
            props["discardUnsaved"] = Bool("Drop any unsaved changes to the loaded colony. Give this or saveFirst when a colony is loaded.");
            props["overwrite"] = Bool("Let saveFirst replace an existing save with that name.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries."));
            props["waitSeconds"] = OperationWaitSeconds();
            return load ? ObjectSchema(props, "name") : ObjectSchema(props);
        }

        private static ToolSpec RouteOnly(string handlerId, string method, string pathTemplate)
        {
            return new ToolSpec(handlerId, null, null, null, method, pathTemplate, new string[0], new string[0], null, null, false);
        }

        private static ToolSpec Get(string group, string handlerId, string name, string description, string pathTemplate, Dictionary<string, object> inputSchema, params string[] extraQueryKeys)
        {
            return new ToolSpec(handlerId, group, name, description, "GET", pathTemplate, SharedReadKeys.Concat(extraQueryKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), new string[0], inputSchema, ReadOnly(), true);
        }

        private static ToolSpec Put(string group, string handlerId, string name, string description, string pathTemplate, Dictionary<string, object> inputSchema, Dictionary<string, object> annotations, string[] bodyKeys)
        {
            return new ToolSpec(handlerId, group, name, description, "PUT", pathTemplate, new string[0], WithLoadGuard(inputSchema, bodyKeys), inputSchema, annotations, true);
        }

        private static ToolSpec Post(string group, string handlerId, string name, string description, string pathTemplate, Dictionary<string, object> inputSchema, Dictionary<string, object> annotations, string[] bodyKeys, params string[] queryKeys)
        {
            return new ToolSpec(handlerId, group, name, description, "POST", pathTemplate, queryKeys, WithLoadGuard(inputSchema, bodyKeys), inputSchema, annotations, true);
        }

        // Writes accept the loadId from an earlier response; the bridge refuses them after another load.
        private static string[] WithLoadGuard(Dictionary<string, object> inputSchema, string[] bodyKeys)
        {
            ((Dictionary<string, object>)inputSchema["properties"])["expectedLoadId"] = Str("loadId from an earlier response; refused if another save was loaded since.");
            return bodyKeys.Concat(new[] { "expectedLoadId" }).ToArray();
        }

        private static Dictionary<string, object> CellRects(string description)
        {
            return J(
                F("type", "array"),
                F("maxItems", 20),
                F("description", description + " Each starts at its south-west corner (x, z) and extends east by width, north by height."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("x", Int("West edge.", 0, 1000)),
                        F("z", Int("South edge.", 0, 1000)),
                        F("width", Int("Columns; defaults to 1.", 1, 60)),
                        F("height", Int("Rows; defaults to 1.", 1, 60)))),
                    F("required", A("x", "z")),
                    F("additionalProperties", false))));
        }

        private static Dictionary<string, object> DesignateInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["kind"] = EnumString("Order to apply.", "forbid", "unforbid", "haul", "cut", "harvest", "chopWood", "mine", "deconstruct", "cancel");
            props["thingIds"] = J(F("type", "array"), F("items", J(F("type", "string"))), F("maxItems", 300), F("description", "Ids of the things to order, such as items from find_things. Give these or rects."));
            props["rects"] = CellRects("Cells whose items or plants get the order. Give these or thingIds.");
            props["defName"] = Str("With rects, only things of this ThingDef, such as Plant_Berry or Plant_TreeOak.");
            return ObjectSchema(props, "kind");
        }

        // How long a requestId is remembered: CommandReceipts.MaxReceipts in the loaded game.
        private const string RetryWindow = " The last 64 calls given a requestId in the loaded game are remembered.";

        private static Dictionary<string, object> SetZoneInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["zoneId"] = Str("Zone id from list_zones. Omit to create a zone.");
            props["kind"] = EnumString("Zone kind. Required when creating. fishing needs Odyssey and the Fishing research; one zone covers one kind of water (freshwater or saltwater), and the game refuses cells with no water, no fish or impassable terrain.", "stockpile", "growing", "fishing");
            props["add"] = CellRects("Cells to add.");
            props["remove"] = CellRects("Cells to remove from the zone.");
            props["delete"] = Bool("Delete the whole zone given by zoneId.");
            props["label"] = Str("New name for the zone.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries when creating." + RetryWindow));
            return ObjectSchema(props);
        }

        private static Dictionary<string, object> SetStorageInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["zoneId"] = Str("Stockpile zone id from list_zones. Give this or buildingId.");
            props["buildingId"] = Str("Storage building id, such as a shelf, from list_buildings. Give this or zoneId.");
            props["priority"] = EnumString("Hauling priority.", "Low", "Normal", "Preferred", "Important", "Critical");
            props["allowAll"] = Bool("Allow everything the storage can hold, before allow and disallow.");
            props["disallowAll"] = Bool("Allow nothing, before allow and disallow.");
            props["allow"] = J(F("type", "array"), F("items", J(F("type", "string"))), F("description", "ThingCategoryDef, ThingDef, or SpecialThingFilterDef names to allow."));
            props["disallow"] = J(F("type", "array"), F("items", J(F("type", "string"))), F("description", "ThingCategoryDef, ThingDef, or SpecialThingFilterDef names to disallow."));
            return ObjectSchema(props);
        }

        private static Dictionary<string, object> SetGrowingZoneInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["zoneId"] = Str("Growing zone id from list_zones.");
            props["plant"] = Str("Plant defName to grow, such as Plant_Rice, Plant_Potato, Plant_Corn, or Plant_Cotton.");
            props["allowSow"] = Bool("Whether colonists sow the crop.");
            props["allowCut"] = Bool("Whether colonists cut other plants in the zone.");
            return ObjectSchema(props, "zoneId");
        }

        private static Dictionary<string, object> PlaceBlueprintInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["placements"] = J(
                F("type", "array"),
                F("minItems", 1),
                F("maxItems", 50),
                F("description", "Buildings to place, in order."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("def", Str("Building or floor defName, such as Campfire, FueledStove, ButcherSpot, Wall, WoodPlankFloor, or CarpetRed (carpet is a template: the game makes one floor for each colour, such as CarpetRed or CarpetBlue).")),
                        F("stuff", Str("Material defName for buildings made from one, such as WoodLog, Steel, or BlocksGranite. Defaults to the game's choice. Floors take none.")),
                        F("x", Int("Position x; for a floor rectangle, one corner.", 0, 1000)),
                        F("z", Int("Position z; for a floor rectangle, one corner.", 0, 1000)),
                        F("x2", Int("Floors only: the opposite corner's x, making a rectangle from (x, z) to (x2, z2), each side at most 60 cells. Give z2 too.", 0, 1000)),
                        F("z2", Int("Floors only: the opposite corner's z. Give x2 too.", 0, 1000)),
                        F("rotation", EnumString("Facing. Defaults to the building's usual facing.", "north", "east", "south", "west")))),
                    F("required", A("def", "x", "z")),
                    F("additionalProperties", false))));
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result." + RetryWindow));
            return ObjectSchema(props, "placements");
        }

        private static Dictionary<string, object> RemoveFloorInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["rects"] = CellRects("Cells to take the constructed floor off.");
            props["cancel"] = Bool("Take the pending removal orders off these cells instead of ordering removal.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result." + RetryWindow));
            return ObjectSchema(props, "rects");
        }

        private static Dictionary<string, object> SetAreaInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["areaId"] = Str("\"home\", \"noRoof\" (remove roofs, and keep the game from roofing), \"buildRoof\", or an area id from list_zones. Omit to create an allowed area.");
            props["label"] = Str("Name for an allowed area.");
            props["add"] = CellRects("Cells to add to the area.");
            props["remove"] = CellRects("Cells to remove from the area.");
            props["delete"] = Bool("Delete the allowed area given by areaId.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries when creating." + RetryWindow));
            return ObjectSchema(props);
        }

        private static Dictionary<string, object> SetPlanInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["color"] = Str("Plan colour: a ColorDef defName or the label the Plan tool's colour menu shows. Required to add; with remove, limits it to that colour. The valid colours come back in every response.");
            props["add"] = CellRects("Cells to paint in the colour.");
            props["remove"] = CellRects("Cells to take out of the plan overlay.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result." + RetryWindow));
            return ObjectSchema(props);
        }

        private static Dictionary<string, object> OrderPawnInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["pawnId"] = Str("Pawn ThingID or load id.");
            props["order"] = EnumString("Order to give.", "equip", "wear", "move", "attack", "rescue", "tend");
            props["targetId"] = Str("What the order acts on: an item id from find_things for equip and wear, a pawn or building id for attack, a pawn id for rescue and tend. Not used by move.");
            props["x"] = Int("Cell x for move.", 0, 1000);
            props["z"] = Int("Cell z for move.", 0, 1000);
            props["queue"] = Bool("For equip and wear: wait behind the pawn's current job and earlier orders instead of replacing them, like shift-click. An idle pawn starts at once.");
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result, whatever its outcome, without giving the order again, so it never overrides an order given in between." + RetryWindow));
            return ObjectSchema(props, "pawnId", "order");
        }

        private static Dictionary<string, object> ExecuteTradeInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["traderId"] = Str("traderId from list_traders.");
            props["negotiatorId"] = Str("A colonist from that trader's negotiators in list_traders; the prices are theirs.");
            props["buy"] = TradeLines("Items to buy from the trader.");
            props["sell"] = TradeLines("Items to sell to the trader.");
            props["maxColonyCost"] = Int("Refuse if the deal would cost the colony more silver than this.", 0, 100000000);
            props["minColonyGain"] = Int("Refuse if the deal would bring the colony less silver than this.", 0, 100000000);
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result without trading again." + RetryWindow));
            return ObjectSchema(props, "traderId", "negotiatorId");
        }

        private static Dictionary<string, object> TradeLines(string description)
        {
            return J(
                F("type", "array"),
                F("maxItems", 50),
                F("description", description + " At least one item in buy or sell; no key in both."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("key", Str("The tradeable's key from get_trade.")),
                        F("count", Int("How many, from 1.", 1, 1000000)))),
                    F("required", A("key", "count")),
                    F("additionalProperties", false))));
        }

        private static Dictionary<string, object> FireIncidentInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["incident"] = EnumString("The incident to fire.", "TraderCaravanArrival", "OrbitalTraderArrival", "RaidEnemy");
            props["points"] = Int("Raid points for RaidEnemy only; defaults to 60, a small raid.", 1, 5000);
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the original result without firing again." + RetryWindow));
            return ObjectSchema(props, "incident", "expectedLoadId");
        }

        private static Dictionary<string, object> AdvanceTimeInput()
        {
            Dictionary<string, object> schema = ObjectSchema(J(
                F("hours", J(F("type", "number"), F("minimum", 0.01), F("maximum", 24), F("description", "In-game hours to run, from 0.01 to 24. One hour is 2,500 ticks, about 42 seconds at Normal speed; 0.01 hours is 25 ticks, for following a fight closely."))),
                F("speed", EnumString("Speed while running. Defaults to Superfast. The game still drops to normal speed during danger, as it does for players. Ultrafast needs development mode.", "Normal", "Fast", "Superfast", "Ultrafast")),
                F("stopOn", J(
                    F("type", "array"),
                    F("items", EnumString("Condition.", "death", "bleedingCritical", "downed", "injured", "starving", "stuck", "mentalBreak", "fire", "hostiles", "lowFood", "threatLetter", "letter")),
                    F("description", "Conditions that end the run early and pause. Defaults to all but letter: death, bleedingCritical (blood loss would kill a colonist in under 6 in-game hours, as the Health tab computes it; reported once per bleeding, at once if it was already critical when the run started and not yet reported, and again only after they stop bleeding and bleed again), downed, injured (new injury or bleeding), starving (a colonist's hunger reaches Starving, or malnutrition starts or reaches a worse stage), stuck (an awake, undrafted colonist on a home map has been unable to reach any bed or food for an in-game hour of the run; checked only when asked for), mentalBreak, fire (a fire starts on the ground in the Home area of a home map, unfogged cells only, and once more as that fire reaches 10 and then 50 burning cells), hostiles (a visible hostile threat appears), lowFood (stored food drops below the game's Low food threshold of 4 nutrition per colonist), and threatLetter. letter stops on any letter. An empty list runs to the end. Each stops on a change during the run, not on what was already so when it started. Checked every frame; lowFood and stuck every 250 ticks."))),
                F("requestId", J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat with the same id returns the existing run."))),
                F("waitSeconds", WaitSeconds())),
                "hours");
            return schema;
        }

        private static Dictionary<string, object> WaitSeconds()
        {
            return J(F("type", "number"), F("minimum", 0), F("maximum", 30), F("description", "Seconds to wait for the run to end before replying."));
        }

        private static Dictionary<string, object> GameSettingsInput()
        {
            Dictionary<string, object> schema = ObjectSchema(J(
                F("storytellerDefName", Str("Selectable StorytellerDef defName from get_game_settings. Requires a loaded game.")),
                F("difficultyDefName", Str("Non-custom DifficultyDef defName from get_game_settings. Replaces the current difficulty with that preset; requires a loaded game.")),
                F("runInBackground", Bool("Keep RimWorld running while unfocused.")),
                F("pauseOnLoad", Bool("Pause when loading a game.")),
                F("automaticPauseMode", EnumString("Which events automatically pause the game.", "Never", "MajorThreat", "AnyThreat", "AnyLetter")),
                F("autosaveIntervalDays", J(F("type", "number"), F("enum", new[] { 0.5, 1.0, 3.0, 7.0, 14.0 }), F("description", "Autosave interval in game days, using the normal game options."))),
                F("volumeMaster", J(F("type", "number"), F("minimum", 0), F("maximum", 1), F("description", "Master volume from 0 to 1."))),
                F("volumeMusic", J(F("type", "number"), F("minimum", 0), F("maximum", 1), F("description", "Music volume from 0 to 1.")))));
            schema["minProperties"] = 1;
            return schema;
        }

        private static string[] Body(params string[] keys)
        {
            return keys;
        }

        private static Dictionary<string, object> ReadOnly()
        {
            return J(F("readOnlyHint", true), F("openWorldHint", false));
        }

        private static Dictionary<string, object> IdempotentMutation()
        {
            return Mutation(true, false);
        }

        private static Dictionary<string, object> IdempotentDestructiveMutation()
        {
            return Mutation(true, true);
        }

        private static Dictionary<string, object> AdditiveMutation()
        {
            return Mutation(false, false);
        }

        private static Dictionary<string, object> Mutation(bool idempotent, bool destructive)
        {
            return J(
                F("readOnlyHint", false),
                F("idempotentHint", idempotent),
                F("destructiveHint", destructive),
                F("openWorldHint", false));
        }

        private static Dictionary<string, object> PawnAssignmentInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["pawnId"] = Str("Pawn ThingID or load id.");
            props["assignmentKind"] = EnumString("Assign-style setting to change.", "schedule", "policy", "medicalCare", "selfTend", "hostilityResponse", "allowedArea", "carryMedicine", "prisonerInteraction");
            props["assignments"] = ScheduleAssignments();
            props["policyKind"] = EnumString("Required when assignmentKind is policy. Policy column to set.", "apparel", "food", "drug", "reading");
            props["policyId"] = Str("Required when assignmentKind is policy. Policy id returned by list_pawns include=[\"assignmentOptions\"].");
            props["care"] = EnumString("Required when assignmentKind is medicalCare. Medical care category.", "NoCare", "NoMeds", "HerbalOrWorse", "NormalOrWorse", "Best");
            props["enabled"] = Bool("Required when assignmentKind is selfTend. Whether self-tend should be enabled.");
            props["mode"] = EnumString("Required when assignmentKind is hostilityResponse. Hostility response mode.", "Ignore", "Attack", "Flee");
            props["areaId"] = Str("Required when assignmentKind is allowedArea. Area id from assignmentOptions, or unrestricted to clear it.");
            props["count"] = Int("Required when assignmentKind is carryMedicine. Medicine count to carry.", 0, 3);
            props["medicineDefName"] = Str("Optional when assignmentKind is carryMedicine. Medicine ThingDef defName from assignmentOptions; omit to keep the current medicine.");
            props["interactionModeDefName"] = Str("Required when assignmentKind is prisonerInteraction. PrisonerInteractionModeDef defName, such as AttemptRecruit, ReduceResistance, Convert, or Release.");
            return ObjectSchema(props, "pawnId", "assignmentKind");
        }

        private static Dictionary<string, object> SetBillInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["id"] = Str("Bill id returned by list_production or get_workshop.");
            props["mode"] = EnumString("Whether to update fields on the bill or delete it.", "update", "delete");
            AddBillSettingProperties(props);
            return ObjectSchema(props, "id", "mode");
        }

        private static Dictionary<string, object> AddBillToWorkshopInput()
        {
            Dictionary<string, object> props = MapProperty();
            props["workshopId"] = Str("Workshop ThingID or load id from list_workshops.");
            props["recipeDefName"] = Str("RecipeDef defName from list_workshops include=[\"recipes\"] or get_workshop.");
            AddBillSettingProperties(props);
            props["requestId"] = J(F("type", "string"), F("maxLength", 100), F("description", "Optional id for safe retries: a repeat returns the bill it added instead of adding another." + RetryWindow));
            return ObjectSchema(props, "workshopId", "recipeDefName");
        }

        private static void AddBillSettingProperties(Dictionary<string, object> props)
        {
            props["suspended"] = Bool("Whether the bill should be suspended.");
            props["repeatModeDefName"] = J(F("type", "string"), F("description", "BillRepeatModeDef defName from search_defs kind=billRepeatMode."), F("examples", A("Forever", "RepeatCount", "TargetCount")));
            props["repeatCount"] = Int("Repeat count for RepeatCount mode.", 1, 999999);
            props["targetCount"] = Int("Target count for TargetCount mode.", 1, 999999);
            props["pauseWhenSatisfied"] = Bool("Whether the bill pauses when its target is satisfied.");
            props["unpauseWhenYouHave"] = Int("Inventory count where a paused bill can unpause. Must be less than targetCount.", 0, 999998);
            props["ingredientSearchRadius"] = J(F("type", "number"), F("minimum", 3), F("maximum", 999), F("description", "Ingredient search radius in cells. 100 or more means unlimited and is stored as 999."));
            props["allowedSkillMin"] = Int("Minimum allowed pawn skill.", 0, 20);
            props["allowedSkillMax"] = Int("Maximum allowed pawn skill.", 0, 20);
            props["storeModeDefName"] = J(F("type", "string"), F("description", "BillStoreModeDef defName from search_defs kind=billStoreMode. SpecificStockpile also requires storeZoneId."), F("examples", A("DropOnFloor", "BestStockpile", "SpecificStockpile")));
            props["storeZoneId"] = Str("Stockpile zone id from list_zones. Required only when storeModeDefName is SpecificStockpile.");
        }

        private static Dictionary<string, object> Input(params ToolProperty[] properties)
        {
            return Input(null, properties);
        }

        private static Dictionary<string, object> Required(ToolProperty requiredProperty, params ToolProperty[] optionalProperties)
        {
            return Input(new[] { requiredProperty.Name }, new[] { requiredProperty }.Concat(optionalProperties).ToArray());
        }

        private static Dictionary<string, object> RequiredWithMap(params ToolProperty[] properties)
        {
            return InputWithOptionalMap(true, properties.Select(property => property.Name).ToArray(), properties);
        }

        private static Dictionary<string, object> RequiredOnly(params ToolProperty[] properties)
        {
            return InputWithOptionalMap(false, properties.Select(property => property.Name).ToArray(), properties);
        }

        private static Dictionary<string, object> InputWithOptionalMap(bool includeMapId, string[] required, params ToolProperty[] properties)
        {
            Dictionary<string, object> props = includeMapId ? MapProperty() : new Dictionary<string, object>();
            foreach (ToolProperty property in properties)
            {
                props[property.Name] = property.Schema;
            }
            return ObjectSchema(props, required);
        }

        private static Dictionary<string, object> Input(string[] required, params ToolProperty[] properties)
        {
            Dictionary<string, object> props = SharedProperties();
            foreach (ToolProperty property in properties)
            {
                props[property.Name] = property.Schema;
            }
            return ObjectSchema(props, required ?? new string[0]);
        }

        private static Dictionary<string, object> ObjectSchema(Dictionary<string, object> properties, params string[] required)
        {
            return J(
                F("type", "object"),
                F("properties", properties),
                F("required", required),
                F("additionalProperties", false));
        }

        private static ToolProperty Prop(string name, Dictionary<string, object> schema)
        {
            return new ToolProperty(name, schema);
        }

        private static Dictionary<string, object> SharedProperties()
        {
            return J(
                F("mapId", Str("Defaults to the current map.")),
                F("detail", EnumString("Defaults to summary.", "summary", "normal", "full")),
                F("include", J(F("type", "array"), F("items", J(F("type", "string"))), F("description", "Extra sections, such as skills, gear, or stackTrace."))),
                F("limit", Int("Page size; defaults to 50.", 1, 200)),
                F("cursor", J(F("type", "integer"), F("minimum", 0), F("description", "nextCursor from the previous page."))));
        }

        private static Dictionary<string, object> MapProperty()
        {
            return J(F("mapId", Str("Defaults to the current map.")));
        }

        // Only the four list tools that can answer with ids alone take idsOnly.
        private static ToolProperty IdsOnly()
        {
            return Prop("idsOnly", Bool("Return only ids."));
        }

        // Tools that page but read no map, detail, or sections.
        private static Dictionary<string, object> PagedInput()
        {
            return ObjectSchema(J(
                F("limit", Int("Page size; defaults to 50.", 1, 200)),
                F("cursor", J(F("type", "integer"), F("minimum", 0), F("description", "nextCursor from the previous page.")))));
        }

        private static Dictionary<string, object> Str(string description)
        {
            return J(F("type", "string"), F("description", description));
        }

        private static Dictionary<string, object> Bool(string description)
        {
            return J(F("type", "boolean"), F("description", description));
        }

        private static Dictionary<string, object> Int(string description, int minimum, int maximum)
        {
            return J(F("type", "integer"), F("minimum", minimum), F("maximum", maximum), F("description", description));
        }

        private static Dictionary<string, object> EnumString(string description, params string[] values)
        {
            return J(F("type", "string"), F("enum", values), F("description", description));
        }

        private static Dictionary<string, object> ScheduleAssignments()
        {
            return J(
                F("type", "array"),
                F("minItems", 1),
                F("description", "Required when assignmentKind is schedule. Ranges are half-open, non-overlapping, and use hours 0 through 24."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("startHour", Int("Inclusive start hour from 0 to 23.", 0, 23)),
                        F("endHour", Int("Exclusive end hour from 1 to 24.", 1, 24)),
                        F("assignmentDefName", Str("TimeAssignmentDef defName, such as Anything, Work, Joy, Sleep, or Meditate.")))),
                    F("required", A("startHour", "endHour", "assignmentDefName")),
                    F("additionalProperties", false))));
        }

        private static Dictionary<string, object> TrainingAssignments()
        {
            return J(
                F("type", "array"),
                F("minItems", 1),
                F("description", "Training desired-state changes for one colony animal."),
                F("items", J(
                    F("type", "object"),
                    F("properties", J(
                        F("trainableDefName", Str("TrainableDef defName, such as Tameness, Obedience, or Release.")),
                        F("wanted", Bool("Whether this trainable should be wanted.")))),
                    F("required", A("trainableDefName", "wanted")),
                    F("additionalProperties", false))));
        }

        private static Dictionary<string, object> AnimalDesignationAction()
        {
            return EnumString("Animal designation action. none clears hunt, tame, and slaughter designations.", "hunt", "tame", "slaughter", "none");
        }

        private static Dictionary<string, object> DefKind()
        {
            return J(
                F("type", "string"),
                F("description", "Def type without the Def suffix, an alias such as research, or all."),
                F("examples", A("thing", "hediff", "ability", "trainable", "billStoreMode", "billRepeatMode", "timeAssignment", "all")));
        }

        private static Dictionary<string, object> BuildingCategory()
        {
            return J(
                F("type", "string"),
                F("description", "Optional building category or defName substring. Known categories: production, power, bed, storage."),
                F("examples", A("production", "power", "bed", "storage", "Shelf")));
        }

        private static Dictionary<string, object> PawnFilter()
        {
            return EnumString("Pawn filter to list. Defaults to core. colonists: the colony's people, slaves included (role tells them apart); slaves: slaves only.", "core", "colonist", "colonists", "slave", "slaves", "prisoner", "prisoners", "guest", "guests", "colonyAnimal", "colonyAnimals", "wildAnimal", "wildAnimals", "hostile", "hostiles", "animals", "wildlife", "threats", "other", "others", "all");
        }

        private static IEnumerable<string> PathCaptures(string template)
        {
            foreach (string segment in template.Split('/'))
            {
                if (segment.Length > 2 && segment[0] == '{' && segment[segment.Length - 1] == '}')
                {
                    yield return segment.Substring(1, segment.Length - 2);
                }
            }
        }

        private static bool SchemaHasProperty(Dictionary<string, object> schema, string name)
        {
            object properties;
            if (schema == null || !schema.TryGetValue("properties", out properties))
            {
                return false;
            }
            Dictionary<string, object> typed = properties as Dictionary<string, object>;
            return typed != null && typed.ContainsKey(name);
        }

        private static object[] A(params object[] items)
        {
            return items;
        }

        private static KeyValuePair<string, object> F(string name, object value)
        {
            return new KeyValuePair<string, object>(name, value);
        }

        private static Dictionary<string, object> J(params KeyValuePair<string, object>[] fields)
        {
            Dictionary<string, object> json = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> field in fields)
            {
                json[field.Key] = field.Value;
            }
            return json;
        }
    }
}
