using System.Collections.Generic;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using TimberbornCityHeatMap;

internal static class HeatTests
{
    private static int _failed, _passed;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (ok) _passed++; else _failed++;
    }

    private static string SourceDir([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path);

    private static int Main()
    {
        // Cell indexing and map-size bounds (non-square map).
        var g = new HeatGrid(300, 200);
        Check(g.TryIndex(0, 0, out var i0) && i0 == 0, "origin is index 0");
        Check(g.TryIndex(299, 199, out var last) && last == 300 * 200 - 1, "far corner is the last index");
        Check(g.TryIndex(5, 2, out var i52) && i52 == 5 + 300 * 2, "index = x + width * y");
        Check(!g.TryIndex(300, 0, out _) && !g.TryIndex(0, 200, out _), "x = width or y = height is outside");
        Check(!g.TryIndex(-1, 0, out _) && !g.TryIndex(0, -1, out _), "negative coordinates are outside");
        Check(!g.TryIndex(int.MinValue, int.MaxValue, out _), "extreme coordinates are outside");
        var threw = false;
        try { new HeatGrid(0, 10); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "zero-size map is rejected");
        threw = false;
        try { new HeatGrid(5000, 10); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "map wider than 4096 is rejected");

        // Moves land in walk/zip and group layers.
        g.AddMove(i52, MoveKind.Walk, 0.5f, 1.2f, 1);
        g.AddMove(i52, MoveKind.Zipline, 0.25f, 2f, 1);
        Check(g.Get(HeatGrid.WalkSeconds, i52) == 0.5f && g.Get(HeatGrid.ZiplineSeconds, i52) == 0.25f, "walk and zipline seconds split");
        Check(g.Get(HeatGrid.WalkMetres, i52) == 1.2f && g.Get(HeatGrid.ZiplineMetres, i52) == 2f, "walk and zipline metres split");
        Check(g.Get(HeatGrid.FirstGroup + 1, i52) == 0.75f, "group layer gets both moves");
        Check(Math.Abs(g.Total(HeatGrid.WalkSeconds) - 0.5) < 1e-6 && g.Max(HeatGrid.ZiplineMetres) == 2f, "total and max");

        // Tube rides have their own layers and do not affect walking speed or bottlenecks.
        var tubeGrid = new HeatGrid(2, 2);
        tubeGrid.AddMove(0, MoveKind.Tube, 100f, 1f, TaskGroups.Work);
        Check(tubeGrid.Get(HeatGrid.TubeSeconds, 0) == 100f && tubeGrid.Get(HeatGrid.TubeMetres, 0) == 1f,
            "tube: seconds and metres recorded separately");
        Check(tubeGrid.Get(HeatGrid.WalkSeconds, 0) == 0f && tubeGrid.Get(HeatGrid.WalkMetres, 0) == 0f
            && tubeGrid.Get(HeatGrid.ZiplineSeconds, 0) == 0f && tubeGrid.Get(HeatGrid.ZiplineMetres, 0) == 0f,
            "tube: no walking or zipline values");
        Check(HeatView.LostSeconds(tubeGrid, 0, 2f) == 0f, "tube: slow ride has no bottleneck lost seconds");
        Check(tubeGrid.AverageWalkSpeed() == 0f, "tube: ride does not supply a walking speed sample");
        Check(tubeGrid.MaxTotal == 100f && tubeGrid.Get(HeatGrid.FirstGroup + TaskGroups.Work, 0) == 100f,
            "tube: total maximum and task group include ride seconds");
        tubeGrid.AddFlow(0, 1f, 0f);
        Check(BigMapModel.FlowMarks(tubeGrid, 1, 1).Count == 1, "tube: flow marks include tube-only metres");
        var tubeHtml = HeatHtml.Build(tubeGrid, "tube", HeatHtml.Pages[0].Layers);
        Check(tubeHtml.Contains("\"tube_s\":[0,100]") && tubeHtml.Contains("\"tube_m\":[0,1]"),
            "tube: movement HTML includes both tube layers");
        tubeGrid.AddMove(1, MoveKind.Walk, 60f, 120f, TaskGroups.Work);
        tubeGrid.AddMove(0, MoveKind.Tube, 20f, 1000f, TaskGroups.Work);
        Check(tubeGrid.AverageWalkSpeed() == 2f, "tube: walking speed ignores tube seconds and metres");
        tubeGrid.AddMove(0, MoveKind.Walk, 2f, 4f, TaskGroups.Work);
        tubeGrid.AddMove(0, MoveKind.Zipline, 3f, 30f, TaskGroups.Work);
        Check(tubeGrid.MaxTotal == 125f && HeatView.Default.Value(tubeGrid, 0) == 125f
            && HeatView.Default.Max(tubeGrid) == 125f, "tube: mixed traffic totals all three modes");
        Check(new HeatView(HeatMode.ByTask, HeatView.AllTasks).Value(tubeGrid, 0) == 125f
            && new HeatView(HeatMode.ByTask, TaskGroups.Work).Value(tubeGrid, 0) == 125f,
            "tube: task views include all three modes");
        Check(new HeatView(HeatMode.Walking, -1).Value(tubeGrid, 0) == 2f
            && new HeatView(HeatMode.Zipline, -1).Value(tubeGrid, 0) == 3f,
            "tube: walking and zipline views keep their own seconds");
        tubeGrid.Scale(0.5f);
        Check(tubeGrid.Get(HeatGrid.TubeSeconds, 0) == 60f && tubeGrid.Get(HeatGrid.TubeMetres, 0) == 500.5f
            && tubeGrid.Max(HeatGrid.TubeSeconds) == tubeGrid.ScanMax(HeatGrid.TubeSeconds)
            && tubeGrid.MaxTotal == 62.5f, "tube: decay scales layers and maxima");
        tubeGrid.Clear();
        Check(tubeGrid.Total(HeatGrid.TubeSeconds) == 0 && tubeGrid.Total(HeatGrid.TubeMetres) == 0
            && tubeGrid.Max(HeatGrid.TubeSeconds) == 0f && tubeGrid.MaxTotal == 0f, "tube: clear zeros layers and maxima");

        // Task grouping.
        Check(TaskGroups.Count == 8 && TaskGroups.Names[TaskGroups.Other] == "other", "8 groups, last is other");
        Check(TaskGroups.Classify("BuilderJobBehavior") == 0 && TaskGroups.Classify("ConstructionSiteBehavior") == 0, "construction is builders");
        Check(TaskGroups.Classify("DemolishBehavior") == 0, "demolish is builders");
        Check(TaskGroups.Classify("CarrierBehavior") == 1 && TaskGroups.Classify("HaulBehavior") == 1, "carry and haul are haulers");
        Check(TaskGroups.Classify("WorkplaceHaulBehavior") == 1, "haul wins over work when both appear");
        Check(TaskGroups.Classify("YielderHarvestBehavior") == 2 && TaskGroups.Classify("LumberjackFlagWorkplaceBehavior") == 2, "harvest and lumberjack are harvest");
        Check(TaskGroups.Classify("PlanterBehavior") == 3 && TaskGroups.Classify("ForesterBehavior") == 3, "planting");
        Check(TaskGroups.Classify("SleepNeedBehavior") == 4 && TaskGroups.Classify("AttractionBehavior") == 4, "needs");
        Check(TaskGroups.Classify("ManufactoryWorkplaceBehavior") == 5, "manufactory is work");
        Check(TaskGroups.Classify("WanderBehavior") == 6 && TaskGroups.Classify("WaitInsideIdlyBehavior") == 6, "idle");
        // Real Behavior subclass names from game 1.1.2.9.
        Check(TaskGroups.Classify("FillInputWorkplaceBehavior") == 1 && TaskGroups.Classify("GoodStackRetrieverBehavior") == 1
            && TaskGroups.Classify("EmptyOutputWorkplaceBehavior") == 1 && TaskGroups.Classify("SupplyGoodWorkplaceBehavior") == 1, "game hauling behaviours are haulers");
        Check(TaskGroups.Classify("FarmHouseWorkplaceBehavior") == 2 && TaskGroups.Classify("GatherWorkplaceBehavior") == 2
            && TaskGroups.Classify("ScavengerWorkplaceBehavior") == 2 && TaskGroups.Classify("YieldRemoverBehavior") == 2, "game harvest behaviours are harvest");
        Check(TaskGroups.Classify("BuildBehavior") == 0 && TaskGroups.Classify("BuilderHubWorkplaceBehavior") == 0, "game builder behaviours are builders");
        Check(TaskGroups.Classify("PlanterWorkplaceBehavior") == 3 && TaskGroups.Classify("SleepNeedBehavior") == 4
            && TaskGroups.Classify("ProduceWorkplaceBehavior") == 5 && TaskGroups.Classify("WanderRootBehavior") == 6, "game planting, needs, work, idle");
        Check(TaskGroups.Classify("SomethingNew") == TaskGroups.Other && TaskGroups.Classify(null) == TaskGroups.Other, "unknown is other");

        // Decay.
        Check(HeatGrid.DecayFactor(5, 0) == 1f, "half-life 0 is off");
        Check(Math.Abs(HeatGrid.DecayFactor(10, 10) - 0.5f) < 1e-6, "one half-life halves");
        Check(Math.Abs(HeatGrid.DecayFactor(20, 10) - 0.25f) < 1e-6, "two half-lives quarter");
        Check(Math.Abs(HeatGrid.DecayFactor(3, 10) * HeatGrid.DecayFactor(7, 10) - 0.5f) < 1e-6, "steps compose to the same total");
        Check(HeatGrid.DecayFactor(-1, 10) == 1f, "negative elapsed time does nothing");
        var d = new HeatGrid(2, 2);
        d.AddMove(3, MoveKind.Walk, 8f, 4f, 0);
        d.Scale(HeatGrid.DecayFactor(1, 1));
        Check(d.Get(HeatGrid.WalkSeconds, 3) == 4f && d.Get(HeatGrid.WalkMetres, 3) == 2f && d.Get(HeatGrid.FirstGroup, 3) == 4f, "scale applies to every layer");
        d.Clear();
        Check(d.Total(HeatGrid.WalkSeconds) == 0, "clear resets");

        // Flow: net direction and two-way axis.
        var f = new HeatGrid(2, 2);
        f.AddFlow(0, 1f, 0f); f.AddFlow(0, 1f, 0f);
        Check(HeatGrid.FlowArrow(f.FlowXAt(0), f.FlowYAt(0), f.AxisCAt(0), f.AxisSAt(0), 2f, out var a1, out var two1) && !two1 && Math.Abs(a1) < 1e-5,
            "one-way east traffic is an arrow pointing east");
        f.AddFlow(1, 1f, 0f); f.AddFlow(1, -1f, 0f);
        Check(HeatGrid.FlowArrow(f.FlowXAt(1), f.FlowYAt(1), f.AxisCAt(1), f.AxisSAt(1), 2f, out var a2, out var two2) && two2 && Math.Abs(Math.Sin(a2)) < 1e-5,
            "east and west traffic is a two-way line along x");
        f.AddFlow(2, 0f, 1f); f.AddFlow(2, 0f, -1f);
        Check(HeatGrid.FlowArrow(f.FlowXAt(2), f.FlowYAt(2), f.AxisCAt(2), f.AxisSAt(2), 2f, out var a3, out var two3) && two3 && Math.Abs(Math.Abs(a3) - Math.PI / 2) < 1e-5,
            "north and south traffic is a two-way line along y");
        Check(!HeatGrid.FlowArrow(0, 0, 0, 0, 0, out _, out _), "no movement, no arrow");
        f.Scale(0.5f);
        Check(Math.Abs(f.FlowXAt(0) - 1f) < 1e-6, "scale halves flow too");
        f.Clear();
        Check(f.FlowXAt(0) == 0f && f.AxisCAt(1) == 0f, "clear resets flow");

        // Big map pixels and flow marks.
        var bmg = new HeatGrid(4, 4);
        bmg.AddMove(5, MoveKind.Walk, 10f, 10f, 0);
        bmg.AddMove(6, MoveKind.Walk, 1f, 1f, 0);
        var px = new byte[16 * 4];
        BigMapModel.HeatPixels(bmg, HeatView.Default, null, px, 1f);
        Check(px[5 * 4 + 3] == 255 && px[0 + 3] == 0 && px[5 * 4] > px[5 * 4 + 2] && px[6 * 4 + 2] > px[6 * 4],
            "big map: busiest tile red, quiet tile blue, empty tile transparent");
        var bcov = Coverage.FromTravel(4, 4, "Builders' hut", 1, new List<Tile> { new Tile(1, 1, 0) }, new List<float> { 999f }, 40f);
        BigMapModel.HeatPixels(bmg, new HeatView(HeatMode.Coverage, HeatView.AllTasks), bcov, px, 1f);
        Check(px[5 * 4] > 200 && px[6 * 4 + 3] == 0, "big map coverage: far target red, movement not drawn");
        for (var k = 0; k < 3; k++) bmg.AddFlow(5, 1f, 0f);
        bmg.AddFlow(15, 0f, 1f);
        var marks = BigMapModel.FlowMarks(bmg, 2, 10);
        Check(marks.Count == 1 && !marks[0].TwoWay && Math.Abs(marks[0].Angle) < 1e-5 && marks[0].X == 1f && marks[0].Y == 1f && marks[0].Strength == 1f,
            "flow marks: only blocks with metres, busiest first, centre of the block");
        Check(BigMapModel.TileAt(5f, 1f, 2f, 4, 4, out var tx, out var ty) && tx == 2 && ty == 3 && !BigMapModel.TileAt(9f, 1f, 2f, 4, 4, out _, out _),
            "big map click: image y down maps to map y up");

        var flowHtml = HeatHtml.Build(bmg, "flow", HeatHtml.Pages[0].Layers);
        Check(flowHtml.Contains("F=[[3,3,0,1,1]]") && flowHtml.Contains("Flow arrows") && HeatHtml.Build(bmg, "t", HeatHtml.Pages[1].Layers).Contains("F=[]"),
            "movement page carries the flow arrows; the tasks page has none");

        // Per-character trips, movement, debuffs, and registry (no game types).
        var characterWork = TaskGroups.Classify("ProduceWorkplaceBehavior");
        var characterIdle = TaskGroups.Classify("WanderRootBehavior");
        var character = new CharacterLog(12, "Maple");
        Check(character.Id == 12 && character.Name == "Maple" && character.TaskSeconds.Length == TaskGroups.Count,
            "character identity and task groups");
        Check(character.IdleShare == 0 && character.Trips().Count == 0 && !character.OnTheWay
            && character.Average(TripKind.HomeToWork) == (0, 0f, 0f), "new character has no activity");
        Check(character.DebuffsAtWork.Count == 0 && character.DebuffsOnTheWay.Count == 0, "debuff dictionaries start empty");
        character.Enter(Place.Work, 1, 0, 0);
        character.Exit(Place.None, 1, 0, 0);
        Check(!character.OnTheWay && character.Trips().Count == 0, "enter without exit and exit from none do nothing");
        character.AddMove(characterIdle, 2, 100, false, 0);
        character.Exit(Place.Home, 7, 1, 2);
        Check(character.OnTheWay, "exit starts a pending trip");
        character.Debuff("Hungry", false);
        character.Debuff("Hungry", false);
        character.Debuff("Thirsty", true);
        character.AddMove(characterWork, 6, 10, false, 1);
        character.AddMove(characterWork, 2, 20, true, 1);
        character.Enter(Place.Work, 8.5f, 3, 4);
        var characterTrip = character.Trips()[0];
        Check(!character.OnTheWay && characterTrip.Kind == TripKind.HomeToWork && characterTrip.StartHour == 7
            && characterTrip.Hours == 1.5f && characterTrip.Metres == 30, "home to work measures only movement during the trip");
        Check(characterTrip.FromX == 1 && characterTrip.FromY == 2 && characterTrip.ToX == 3 && characterTrip.ToY == 4,
            "trip retains start and end coordinates");
        Check(character.WalkMetres == 110 && character.ZiplineMetres == 20 && character.TotalMetres == 130,
            "character walk and zipline totals");
        character.Debuff("Ignored", false);
        character.Debuff("Thirsty", true);
        character.Debuff(null, true);
        character.Debuff("", true);
        Check(character.DebuffsAtWork.Count == 1 && character.DebuffsAtWork["Thirsty"] == 2
            && character.DebuffsOnTheWay.Count == 1 && character.DebuffsOnTheWay["Hungry"] == 2,
            "debuffs count work first, travel second, and ignore other times and empty names");
        character.Exit(Place.Work, 17, 3, 4);
        character.AddMove(characterIdle, 2, 15, false, 1);
        character.Enter(Place.Home, 18, 1, 2);
        Check(character.Trips()[0].Kind == TripKind.WorkToHome && character.Trips()[0].Hours == 1
            && character.Trips()[0].Metres == 15, "work to home trip");
        character.Exit(Place.Home, 19, 1, 2);
        character.Enter(Place.Other, 18, 5, 6);
        Check(character.Trips()[0].Kind == TripKind.Need && character.Trips()[0].Hours == 0, "home to other is a need; hours never negative");
        character.Exit(Place.Other, 20, 5, 6);
        character.Enter(Place.Home, 21, 1, 2);
        Check(character.Trips().Count == 3 && !character.OnTheWay, "other to home records no trip and clears pending travel");
        character.Exit(Place.Work, 21, 3, 4);
        character.Enter(Place.Other, 22, 5, 6);
        Check(character.Trips()[0].Kind == TripKind.Need, "work to other is also a need");
        character.Exit(Place.Home, 23, 1, 2);
        character.Enter(Place.Home, 24, 1, 2);
        Check(character.Trips().Count == 4 && !character.OnTheWay, "same-place arrival records no trip");
        character.Exit(Place.Home, 25, 1, 2);
        character.AddMove(characterIdle, 0, 10, false, 2);
        character.Enter(Place.Work, 27.5f, 3, 4);
        Check(character.Average(TripKind.HomeToWork) == (2, 2f, 20f), "trip average filters kinds and averages hours and metres");
        Check(character.Workdays == 1, "repeated work moves on one day count once");
        character.AddMove(characterWork, 0, 0, false, 2);
        character.AddMove(characterWork, 0, 0, true, 2);
        Check(character.Workdays == 2, "work moves on a new day count once even with zero duration");
        Check(Math.Abs(character.IdleShare - 1f / 3) < 1e-6, "idle share divides idle seconds by all task seconds");
        var characterMetres = character.TotalMetres;
        character.AddMove(characterIdle, float.NaN, float.NaN, false, 2);
        character.AddMove(characterIdle, -3, -4, true, 2);
        character.AddMove(-1, 99, 0, false, 2);
        character.AddMove(TaskGroups.Count, 99, 0, false, 2);
        Check(character.TotalMetres == characterMetres && character.TaskSeconds[characterIdle] == 4
            && Math.Abs(character.IdleShare - 1f / 3) < 1e-6, "NaN and negative inputs clamp to zero; invalid groups are ignored");

        var characterRing = new CharacterLog(13, "Birch");
        for (var tripIndex = 0; tripIndex < CharacterLog.TripCapacity + 4; tripIndex++)
        {
            characterRing.Exit(Place.Home, tripIndex, tripIndex, 0);
            characterRing.AddMove(characterIdle, 1, tripIndex, false, 0);
            characterRing.Enter(Place.Work, tripIndex + tripIndex / 2f, 0, 0);
        }
        var characterTrips = characterRing.Trips();
        Check(characterTrips.Count == 16 && characterTrips.Select(t => t.StartHour).SequenceEqual(
            Enumerable.Range(4, 16).Reverse().Select(i => (float)i)), "trip ring keeps only the newest 16 in newest-first order");
        Check(characterRing.Average(TripKind.HomeToWork) == (16, 5.75f, 11.5f), "trip averages use only retained ring entries");
        Check(characterRing.Average(TripKind.Need) == (0, 0f, 0f), "absent trip kind has a zero average");

        var characterLogs = new CharacterLogs();
        var characterSlow = characterLogs.GetOrAdd(9, "Slow");
        var characterTie = characterLogs.GetOrAdd(3, "Tie");
        var characterFast = characterLogs.GetOrAdd(1, "Fast");
        characterLogs.GetOrAdd(2, "No commute");
        foreach (var commuter in new[] { characterSlow, characterTie, characterFast })
        {
            commuter.Exit(Place.Home, 0, 0, 0);
            commuter.Enter(Place.Work, commuter.Id == 1 ? 1 : 3, 0, 0);
        }
        Check(characterLogs.Count == 4 && characterLogs.All.Count() == 4
            && ReferenceEquals(characterSlow, characterLogs.GetOrAdd(9, "Slow"))
            && characterLogs.TryGet(9, out var characterFound) && ReferenceEquals(characterFound, characterSlow)
            && !characterLogs.TryGet(99, out _), "registry gets, reuses, enumerates, and looks up characters");
        Check(characterLogs.WorstCommutes(20).Select(c => c.Id).SequenceEqual(new[] { 3, 9, 1 })
            && characterLogs.WorstCommutes(2).Select(c => c.Id).SequenceEqual(new[] { 3, 9 })
            && characterLogs.WorstCommutes(0).Count == 0 && characterLogs.WorstCommutes(-1).Count == 0,
            "worst commutes sorts average hours descending then id ascending, excludes missing trips, and limits count");
        characterSlow.AddMove(characterIdle, 3, 0, false, 1);
        characterSlow.AddMove(characterWork, 1, 0, false, 1);
        characterTie.AddMove(characterIdle, 1, 0, false, 1);
        characterTie.AddMove(characterWork, 1, 0, false, 1);
        Check(characterLogs.IdleOver(0.5f) == 1 && characterLogs.IdleOver(-1) == 2,
            "idle over uses strict threshold and excludes characters with no task seconds");
        characterLogs.Remove(9);
        characterLogs.Remove(99);
        Check(characterLogs.Count == 3 && !characterLogs.TryGet(9, out _), "registry removes characters and ignores missing ids");
        characterLogs.Clear();
        Check(characterLogs.Count == 0 && !characterLogs.All.Any(), "registry clear removes all characters");

        // Time budgets and estimates from recorded trips.
        var hungerInfo = new NeedInfo { Id = "hunger", Name = "Hunger", DailyDelta = -24, Maximum = 1, HoursWarningThreshold = 0.1f };
        Check(hungerInfo.PointsPerHour == 1 && Math.Abs(hungerInfo.WarningPoints - 0.1f) < 1e-5
            && Math.Abs(hungerInfo.HoursFullToWarning - 0.9f) < 1e-5
            && Math.Abs(hungerInfo.RefillsPerDay - 24f / 0.9f) < 1e-5, "need warning and refill formulas use absolute hourly decay");
        var positiveNeed = hungerInfo;
        positiveNeed.DailyDelta = 24;
        Check(positiveNeed.PointsPerHour == hungerInfo.PointsPerHour, "positive and negative daily deltas use the same decay magnitude");
        var noDecay = hungerInfo;
        noDecay.DailyDelta = 0;
        var alreadyWarning = hungerInfo;
        alreadyWarning.Maximum = 0.05f;
        Check(noDecay.HoursFullToWarning == 0 && noDecay.RefillsPerDay == 0
            && alreadyWarning.HoursFullToWarning == 0 && alreadyWarning.RefillsPerDay == 0, "zero decay and warning above maximum have no refill estimate");

        var budget = new TimeBudget();
        Check(budget.PartHours.Length == 5 && budget.BelowWarningHours.Length == TimeBudget.MaxNeeds
            && budget.PerDay(BudgetPart.Working) == 0 && budget.BelowWarningPerDay(0) == 0, "empty budget has five parts and eight needs");
        budget.Sample(BudgetPart.Working, 0.5f, new[] { true });
        Check(budget.PerDay(BudgetPart.Working) == 0 && budget.BelowWarningPerDay(0) == 0, "less than one sampled hour has no per-day estimate");
        budget.Sample(BudgetPart.Travelling, 0.5f, new[] { false, true });
        Check(budget.PerDay(BudgetPart.Working) == 12 && budget.BelowWarningPerDay(0) == 12, "one sampled hour enables per-day estimates");
        budget.Sample(BudgetPart.Sleeping, 1, null);
        budget.Sample(BudgetPart.Idle, 1, new bool[0]);
        var lastNeed = new bool[TimeBudget.MaxNeeds];
        lastNeed[TimeBudget.MaxNeeds - 1] = true;
        budget.Sample(BudgetPart.Other, 1, lastNeed);
        budget.Sample(BudgetPart.Working, 0, new[] { true });
        budget.Sample(BudgetPart.Working, -1, new[] { true });
        budget.Sample(BudgetPart.Working, float.NaN, new[] { true });
        Check(budget.SampledHours == 4 && budget.PartHours[(int)BudgetPart.Working] == 0.5f
            && budget.PerDay(BudgetPart.Sleeping) == 6 && budget.PerDay(BudgetPart.Idle) == 6
            && budget.PerDay(BudgetPart.Other) == 6, "budget samples parts and ignores zero, negative and NaN hours");
        Check(budget.BelowWarningPerDay(0) == 3 && budget.BelowWarningPerDay(1) == 3
            && budget.BelowWarningPerDay(TimeBudget.MaxNeeds - 1) == 6, "warning flags accumulate independently including the last need");

        var commuteLog = new CharacterLog(101, "Commuter");
        Check(Suggestions.MetresPerHour(commuteLog) == 0 && !Suggestions.Commute(commuteLog, 60, 0).HasValue,
            "no trips means no speed or commute estimate");
        commuteLog.Exit(Place.Home, 0, 0, 0);
        commuteLog.AddMove(characterWork, 1, 210, false, 1);
        commuteLog.Enter(Place.Work, 0.7f, 1, 0);
        var commuteEstimate = Suggestions.Commute(commuteLog, 60, 1).Value;
        Check(Math.Abs(Suggestions.MetresPerHour(commuteLog) - 300) < 1e-4
            && commuteEstimate.Kind == "commute" && commuteEstimate.CharacterId == 101
            && Math.Abs(commuteEstimate.NowHours - 1.4f) < 1e-5 && commuteEstimate.NowMetres == 210
            && commuteEstimate.TargetMetres == 60 && commuteEstimate.CloserMetres == 150
            && Math.Abs(commuteEstimate.SavedHoursPerDay - 1) < 1e-5, "commute doubles a missing return direction and estimates hours saved");
        Check(!Suggestions.Commute(commuteLog, 210, 0).HasValue && !Suggestions.Commute(commuteLog, 60, 1.1f).HasValue,
            "already close and savings below the minimum have no commute suggestion");
        commuteLog.Exit(Place.Work, 1, 1, 0);
        commuteLog.AddMove(characterWork, 1, 90, false, 1);
        commuteLog.Enter(Place.Home, 1.3f, 0, 0);
        var bothDirections = Suggestions.Commute(commuteLog, 60, 0).Value;
        Check(Math.Abs(bothDirections.NowHours - 1) < 1e-5 && bothDirections.NowMetres == 210
            && Math.Abs(bothDirections.SavedHoursPerDay - 0.6f) < 1e-5, "commute uses both direction averages and outward metres");
        var returnOnly = new CharacterLog(102, "Return only");
        returnOnly.Exit(Place.Work, 0, 0, 0);
        returnOnly.AddMove(characterWork, 1, 100, false, 1);
        returnOnly.Enter(Place.Home, 1, 0, 0);
        Check(Suggestions.Commute(returnOnly, 50, 1).Value.NowHours == 2, "a missing outward direction uses the return trip");
        returnOnly.Exit(Place.Home, 2, 0, 0);
        returnOnly.AddMove(characterWork, 1, 1000, false, 1);
        returnOnly.Enter(Place.Work, 2, 0, 0);
        Check(Suggestions.MetresPerHour(returnOnly) == 100, "zero-hour trips contribute neither metres nor hours to speed");

        var needLog = new CharacterLog(103, "Hungry");
        needLog.Exit(Place.Home, 0, 0, 0);
        needLog.AddMove(characterWork, 1, 210, false, 1);
        needLog.Enter(Place.Other, 0.5f, 1, 0);
        needLog.TagLastNeedTrip(NeedCategory.Food); // 0.3.0.3: need hints use only trips tagged with that need
        var refillNeed = new NeedInfo { Id = "hunger", Name = "Hunger", DailyDelta = -24, Maximum = 11.5f, HoursWarningThreshold = 1 };
        needLog.Budget.Sample(BudgetPart.Travelling, 0.8f, new[] { true });
        needLog.Budget.Sample(BudgetPart.Other, 23.2f, null);
        var needEstimate = Suggestions.Need(needLog, 0, refillNeed, 0.5f).Value;
        Check(needEstimate.Kind == "need:hunger" && needEstimate.Need == "Hunger" && needEstimate.CharacterId == 103
            && Math.Abs(needEstimate.SavedHoursPerDay - 0.8f) < 1e-5 && needEstimate.NowHours == 0.5f
            && needEstimate.NowMetres == 210 && Math.Abs(needEstimate.CloserMetres - 147) < 1e-4
            && Math.Abs(needEstimate.TargetMetres - 63) < 1e-4, "need suggestion converts lateness per refill into a shorter one-way trip");
        Check(!Suggestions.Need(needLog, 0, refillNeed, 1).HasValue && !Suggestions.Need(needLog, 0, noDecay, 0).HasValue
            && !Suggestions.Need(commuteLog, 0, refillNeed, 0).HasValue, "need suggestions require enough warning time, refill rate and need trips");
        var slowNeedLog = new CharacterLog(104, "No movement");
        slowNeedLog.Exit(Place.Home, 0, 0, 0);
        slowNeedLog.Enter(Place.Other, 1, 0, 0);
        slowNeedLog.Budget.Sample(BudgetPart.Other, 24, new[] { true });
        Check(!Suggestions.Need(slowNeedLog, 0, refillNeed, 0).HasValue
            && !Suggestions.Commute(slowNeedLog, 0, 0).HasValue, "zero recorded speed cannot produce a suggestion");
        needLog.Budget.Sample(BudgetPart.Other, 24, new[] { true });
        var cappedNeed = Suggestions.Need(needLog, 0, refillNeed, 0).Value;
        Check(cappedNeed.CloserMetres == 210 && cappedNeed.TargetMetres == 0, "need distance improvement is capped at the whole trip");

        var cityEstimates = new[]
        {
            new Suggestion { Kind = "need:thirst", Need = "Thirst", SavedHoursPerDay = 2, CharacterId = 1 },
            new Suggestion { Kind = "need:hunger", Need = "Hunger", SavedHoursPerDay = 1, CharacterId = 2 },
            new Suggestion { Kind = "commute", SavedHoursPerDay = 3, CharacterId = 3 },
            new Suggestion { Kind = "need:hunger", Need = "Hunger", SavedHoursPerDay = 1, CharacterId = 4 }
        };
        var cityTop = Suggestions.CityTop(cityEstimates, 10);
        Check(cityTop.Count == 3 && cityTop[0].Kind == "commute" && cityTop[0].SavedHoursPerDay == 3
            && cityTop[1].Kind == "need:hunger" && cityTop[1].Need == "Hunger" && cityTop[1].Characters == 2
            && cityTop[1].SavedHoursPerDay == 2 && cityTop[2].Kind == "need:thirst", "city groups sum and count, sorting by savings then kind");
        Check(Suggestions.CityTop(cityEstimates, 1).Count == 1 && Suggestions.CityTop(cityEstimates, 0).Count == 0
            && Suggestions.CityTop(cityEstimates, -1).Count == 0 && Suggestions.CityTop(new Suggestion[0], 5).Count == 0,
            "city top respects limits and empty input");
        var textCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            Check(Suggestions.Text(commuteEstimate) == "Estimate from recorded trips: commute takes 1.4 h a day (210 m each way). A home within 60 m of work would free 1.0 h a day.",
                "commute text uses recorded-trip wording and invariant rounded numbers");
            Check(Suggestions.Text(needEstimate) == "Estimate from recorded trips: below the Hunger warning 0.8 h a day. Need trips take 0.5 h (210 m); 147 m closer (63 m) would meet it before the warning.",
                "need text uses recorded-trip wording and invariant rounded numbers");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = textCulture; }

        // Running maxima and version: exact after add, decay and clear, without a scan.
        var rmg = new HeatGrid(8, 8);
        var v0 = rmg.Version;
        rmg.AddMove(3, MoveKind.Walk, 2f, 5f, TaskGroups.Work);
        rmg.AddMove(3, MoveKind.Zipline, 1f, 4f, TaskGroups.Work);
        rmg.AddMove(10, MoveKind.Walk, 2.5f, 1f, TaskGroups.Idle);
        Check(rmg.Version != v0, "version: add changes it");
        Check(rmg.Max(HeatGrid.WalkSeconds) == rmg.ScanMax(HeatGrid.WalkSeconds) && rmg.Max(HeatGrid.WalkSeconds) == 2.5f, "running max: walk seconds = scan");
        Check(rmg.Max(HeatGrid.ZiplineMetres) == 4f && rmg.Max(HeatGrid.FirstGroup + TaskGroups.Work) == 3f, "running max: zipline metres, work group");
        Check(rmg.MaxTotal == 3f, "running max: walk + zipline seconds of one cell");
        Check(new HeatView(HeatMode.Traffic, HeatView.AllTasks).Max(rmg) == 3f && new HeatView(HeatMode.Walking, 0).Max(rmg) == 2.5f, "view max uses the running maxima");
        var v1 = rmg.Version;
        rmg.Scale(0.5f);
        Check(rmg.Version != v1, "version: decay changes it");
        Check(Math.Abs(rmg.Max(HeatGrid.WalkSeconds) - rmg.ScanMax(HeatGrid.WalkSeconds)) < 1e-6f && Math.Abs(rmg.MaxTotal - 1.5f) < 1e-6f, "running max: scaled with decay");
        rmg.AddMove(20, MoveKind.Walk, 1.6f, 0f, TaskGroups.Other);
        Check(Math.Abs(rmg.Max(HeatGrid.WalkSeconds) - 1.6f) < 1e-6f && rmg.Max(HeatGrid.WalkSeconds) == rmg.ScanMax(HeatGrid.WalkSeconds), "running max: new add after decay");
        var v2 = rmg.Version;
        rmg.Scale(1f);
        Check(rmg.Version == v2, "version: no-op decay leaves it");
        rmg.Clear();
        Check(rmg.Version != v2 && rmg.MaxTotal == 0 && rmg.Max(HeatGrid.WalkSeconds) == 0 && rmg.ScanMax(HeatGrid.WalkSeconds) == 0, "running max: reset to 0");
        rmg.AddMove(5, MoveKind.Walk, 0.7f, 1f, TaskGroups.Other);
        Check(rmg.Max(HeatGrid.WalkSeconds) == 0.7f, "running max: add after reset");

        // Bottlenecks compare walking time with the normal speed.
        var bnGrid = new HeatGrid(4, 1);
        bnGrid.AddMove(0, MoveKind.Walk, 10, 8, TaskGroups.Other);
        bnGrid.AddMove(1, MoveKind.Walk, 4, 8, TaskGroups.Other);
        bnGrid.AddMove(2, MoveKind.Walk, 2, 8, TaskGroups.Other);
        bnGrid.AddMove(3, MoveKind.Walk, 20, 40, TaskGroups.Other);
        Check(HeatView.LostSeconds(bnGrid, 0, 2) == 6 && HeatView.LostSeconds(bnGrid, 1, 2) == 0,
            "bottlenecks: slow tile loses time, normal tile does not");
        Check(HeatView.LostSeconds(bnGrid, 0, 0) == 0 && HeatView.LostSeconds(bnGrid, 0, -1) == 0,
            "bottlenecks: nonpositive speed returns zero");
        Check(HeatView.LostSeconds(bnGrid, 2, 2) == 0, "bottlenecks: lost seconds are never negative");
        var bnOldSpeed = HeatView.WalkSpeed;
        HeatView.WalkSpeed = 2;
        var bnView = new HeatView(HeatMode.Bottlenecks, HeatView.AllTasks);
        Check(bnView.Value(bnGrid, 0) == 6 && bnView.Value(bnGrid, 3) == 0 && bnView.Max(bnGrid) == 6,
            "bottlenecks: view values and scanned maximum use lost seconds");
        HeatView.WalkSpeed = 0;
        Check(bnView.Max(bnGrid) == 0, "bottlenecks: view maximum follows walking speed");
        HeatView.WalkSpeed = bnOldSpeed;

        // Need categories and tagging the newest recorded trip.
        Check(NeedCategories.Of(null) == NeedCategory.Unknown && NeedCategories.Of("") == NeedCategory.Unknown,
            "need categories: missing ids are unknown");
        Check(NeedCategories.Of("HighHUNGERNeed") == NeedCategory.Food && NeedCategories.Of("rawfood") == NeedCategory.Food,
            "need categories: hunger and food match substrings ignoring case");
        Check(NeedCategories.Of("THIRSTNeed") == NeedCategory.Water && NeedCategories.Of("Cleanwater") == NeedCategory.Water,
            "need categories: thirst and water match substrings ignoring case");
        foreach (var npId in new[] { "sleeping", "SHELTER", "Injured", "Contamination", "BadwaterEffect" })
            Check(NeedCategories.Of(npId) == (npId == "BadwaterEffect" ? NeedCategory.Water : NeedCategory.Unknown),
                "need categories: exclusion or earlier water match for " + npId);
        Check(NeedCategories.Of("badEffect") == NeedCategory.Unknown && NeedCategories.Of("SocialLife") == NeedCategory.Leisure,
            "need categories: bad is unknown and other needs are leisure");
        Action<CharacterLog, float, float, NeedCategory> npAdd = (npLog, npMetres, npHours, npCategory) =>
        {
            npLog.Exit(Place.Home, 0, 0, 0);
            npLog.AddMove(TaskGroups.Other, 1, npMetres, false, 1);
            npLog.Enter(Place.Other, npHours, 0, 0);
            npLog.TagLastNeedTrip(npCategory);
        };
        var npFirst = new CharacterLog(201, "First");
        npFirst.TagLastNeedTrip(NeedCategory.Food);
        Check(npFirst.Trips().Count == 0, "need tagging: empty ring is ignored");
        npAdd(npFirst, 10, 1, NeedCategory.Unknown);
        npAdd(npFirst, 30, 3, NeedCategory.Food);
        Check(npFirst.Trips()[0].Category == NeedCategory.Food && npFirst.Trips()[1].Category == NeedCategory.Unknown,
            "need tagging: only the newest need trip is tagged");
        npFirst.TagLastNeedTrip(NeedCategory.Water);
        Check(npFirst.Trips()[0].Category == NeedCategory.Food, "need tagging: existing category is not overwritten");
        npFirst.Exit(Place.Home, 0, 0, 0);
        npFirst.AddMove(TaskGroups.Work, 1, 1000, false, 1);
        npFirst.Enter(Place.Work, 1, 0, 0);
        npFirst.TagLastNeedTrip(NeedCategory.Leisure);
        Check(npFirst.Trips()[0].Category == NeedCategory.Unknown && npFirst.Trips()[1].Category == NeedCategory.Food
            && npFirst.Trips()[2].Category == NeedCategory.Unknown, "need tagging: non-need newest trip prevents tagging older trips");
        npAdd(npFirst, 90, 5, NeedCategory.Food);
        npAdd(npFirst, 0, 2, NeedCategory.Water);
        var npAverage = npFirst.Average(TripKind.Need, NeedCategory.Food);
        Check(npAverage.Count == 2 && npAverage.Hours == 4 && npAverage.Metres == 60,
            "category averages: only matching kind and category contribute");
        Check(npFirst.Average(TripKind.Need, NeedCategory.Leisure) == (0, 0f, 0f)
            && npFirst.Average(TripKind.HomeToWork, NeedCategory.Food).Count == 0,
            "category averages: absent category and mismatched kind return zero");
        var npWrapped = new CharacterLog(202, "Wrapped");
        for (var npIndex = 0; npIndex < CharacterLog.TripCapacity + 1; npIndex++)
            npAdd(npWrapped, npIndex, 1, NeedCategory.Food);
        Check(npWrapped.Trips()[0].Category == NeedCategory.Food && npWrapped.Trips().Count == CharacterLog.TripCapacity
            && npWrapped.Average(TripKind.Need, NeedCategory.Food).Metres == 8.5f,
            "need tagging and category averages work after ring wrap");

        // Nearby places pool trips, including residents without a recorded category.
        var npSecond = new CharacterLog(203, "Second");
        npAdd(npSecond, 180, 1, NeedCategory.Food);
        npAdd(npSecond, 12, 1, NeedCategory.Leisure);
        var npEmpty = new CharacterLog(204, "Empty");
        var npHomes = NearbyPlaces.PerHome(new[] { (20, npEmpty), (10, npFirst), (10, npSecond), (10, npEmpty) });
        Check(npHomes.Count == 2 && npHomes[0].Home == 10 && npHomes[1].Home == 20
            && npHomes[0].Residents == 3 && npHomes[1].Residents == 1, "nearby homes: grouped residents sorted by home");
        Check(npHomes[0].Food == 100 && npHomes[0].Water == 0 && npHomes[0].Leisure == 12,
            "nearby homes: distances pool trips rather than resident averages, retaining zero metres");
        Check(npHomes[1].Food == -1 && npHomes[1].Water == -1 && npHomes[1].Leisure == -1,
            "nearby homes: missing categories have distance minus one");
        Check(NearbyPlaces.PerHome(new (int Home, CharacterLog Log)[0]).Count == 0, "nearby homes: empty residents");
        var npRanks = new[]
        {
            new HomeNeedDistance { Home = 30, Food = 100, Water = 5, Leisure = -1 },
            new HomeNeedDistance { Home = 20, Food = 200, Water = -1, Leisure = 30 },
            new HomeNeedDistance { Home = 10, Food = 100, Water = 10, Leisure = 20 },
            new HomeNeedDistance { Home = 40, Food = -1, Water = 0, Leisure = 0 }
        };
        var npFar = NearbyPlaces.Far(npRanks, NeedCategory.Food, 10);
        Check(npFar.Select(npHome => npHome.Home).SequenceEqual(new[] { 20, 10, 30 }),
            "far homes: descending category metres, ties by home, missing categories excluded");
        Check(NearbyPlaces.Far(npRanks, NeedCategory.Water, 2).Select(npHome => npHome.Home).SequenceEqual(new[] { 10, 30 })
            && NearbyPlaces.Far(npRanks, NeedCategory.Leisure, 1)[0].Home == 20, "far homes: selected category and result limit");
        Check(NearbyPlaces.Far(npRanks, NeedCategory.Unknown, 10).Count == 0
            && NearbyPlaces.Far(npRanks, NeedCategory.Food, 0).Count == 0
            && NearbyPlaces.Far(npRanks, NeedCategory.Food, -1).Count == 0, "far homes: unknown category and nonpositive limits are empty");
        var npCandidates = new (float X, float Y)[] { (6, 8), (3, 4), (-3, -4) };
        Check(NearbyPlaces.Nearest(0, 0, npCandidates, 5) == 1, "nearest: inclusive maximum and equal-distance tie use lower index");
        Check(NearbyPlaces.Nearest(0, 0, npCandidates, 4) == -1, "nearest: all candidates beyond maximum");
        Check(NearbyPlaces.Nearest(6, 8, npCandidates, 0) == 0, "nearest: coincident candidate within zero maximum");
        Check(NearbyPlaces.Nearest(0, 0, new (float X, float Y)[0], 10) == -1
            && NearbyPlaces.Nearest(0, 0, null, 10) == -1
            && NearbyPlaces.Nearest(0, 0, npCandidates, -1) == -1, "nearest: empty, null and negative maximum return minus one");

        // CSV export.
        var csv = new StringWriter();
        var e = new HeatGrid(3, 2);
        e.AddMove(4, MoveKind.Walk, 1.23456f, 2f, 7);
        e.WriteCsv(csv);
        var lines = csv.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(lines[0] == "x,y,walk_s,zip_s,walk_m,zip_m,tube_s,tube_m,builders_s,haulers_s,harvest_s,planting_s,needs_s,work_s,idle_s,other_s", "CSV header: " + lines[0]);
        Check(lines.Length == 2, "only non-empty cells are written");
        Check(lines[1] == "1,1,1.235,0,2,0,0,0,0,0,0,0,0,0,0,1.235", "CSV row x,y and invariant 3-decimal values: " + lines[1]);
        Check(lines.All(l => l.Split(',').Length == 2 + HeatGrid.LayerCount), "every row has x, y and one column per layer");

        // HTML export.
        var html = HeatHtml.Build(e, "t<1>", HeatHtml.Pages[0].Layers);
        Check(html.Contains("\"walk_s\":[4,1.235]") && html.Contains("t&lt;1&gt;") && !html.Contains("/*DATA*/"), "HTML embeds the layer data and escapes the title");
        Check(HeatHtml.Pages.Sum(p => p.Layers.Length) == HeatGrid.LayerCount, "the pages cover every layer once");

        // Settings clamp.
        HeatSettings.Set(true, 9999, 5);
        Check(HeatSettings.DecayHalfLifeHours == 240 && HeatSettings.TileOpacity == 10, "settings are clamped");

        int changed = 0, toggled = 0;
        Action onChanged = () => changed++, onToggled = () => toggled++;
        HeatSettings.Changed += onChanged;
        HeatSettings.PanelToggled += onToggled;
        HeatSettings.SetRecordMovement(false);
        Check(!HeatSettings.RecordMovement && changed == 1 && toggled == 1, "panel Record toggle changes only recording and tells listeners");
        HeatSettings.SetRecordMovement(false);
        Check(changed == 1 && toggled == 1, "panel toggle to the same value raises nothing (no write-back loop)");
        HeatSettings.Set(true, 0, 60);
        Check(changed == 2 && toggled == 1, "Mod Settings writes do not raise PanelToggled");
        HeatSettings.Changed -= onChanged;
        HeatSettings.PanelToggled -= onToggled;

        // Views: what each panel layer counts.
        var v = new HeatGrid(4, 4);
        v.AddMove(5, MoveKind.Walk, 2f, 1f, 0);   // builders walking
        v.AddMove(5, MoveKind.Zipline, 3f, 6f, 1);    // haulers on a zipline
        v.AddMove(6, MoveKind.Walk, 4f, 2f, 1);   // haulers walking
        Check(new HeatView(HeatMode.Traffic, -1).Value(v, 5) == 5f, "traffic = walk + zipline");
        Check(new HeatView(HeatMode.Walking, -1).Value(v, 5) == 2f && new HeatView(HeatMode.Zipline, -1).Value(v, 5) == 3f, "walking and zipline layers");
        Check(new HeatView(HeatMode.ByTask, HeatView.AllTasks).Value(v, 5) == 5f, "by task, all tasks = traffic");
        Check(new HeatView(HeatMode.ByTask, 1).Value(v, 5) == 3f && new HeatView(HeatMode.ByTask, 0).Value(v, 6) == 0f, "by task filters one group");
        Check(new HeatView(HeatMode.ByTask, 99).Task == HeatView.AllTasks && new HeatView(HeatMode.ByTask, -5).Task == HeatView.AllTasks, "out-of-range task means all tasks");
        Check(new HeatView(HeatMode.Traffic, -1).Max(v) == 5f && new HeatView(HeatMode.Walking, -1).Max(v) == 4f, "max per view");
        HeatView.ColdHot(0f, out var r0, out var g0, out var b0);
        HeatView.ColdHot(1f, out var r1, out var g1, out var b1);
        HeatView.ColdHot(0.5f, out var rm, out var gm, out var bm);
        Check(b0 > 0.9f && r0 < 0.2f && r1 > 0.85f && b1 < 0.1f, "one scale: blue at the low end, red at the high end");
        HeatView.ColdHot(0.6f, out var ry, out var gy, out var by);
        Check(ry > 0.99f && gy > 0.8f && by < 0.01f, "yellow sits at 0.6 of the scale");
        var greenFree = true;
        for (var q = 0; q <= 100; q++)
        {
            HeatView.ColdHot(q / 100f, out var rq, out var gq, out var bq);
            if (gq > rq + 0.05f && gq > bq + 0.05f) greenFree = false;
        }
        Check(greenFree && rm > 0.95f, "no green or cyan anywhere on the scale");
        HeatView.ColdHot(2f, out var rc, out _, out _);
        HeatView.ColdHot(-1f, out _, out _, out var bc);
        Check(Math.Abs(rc - r1) < 1e-6 && Math.Abs(bc - b0) < 1e-6, "the scale clamps outside 0..1");
        Check(HeatView.Intensity(0, 10) == 0f && HeatView.Intensity(10, 10) == 1f && HeatView.Intensity(5, 0) == 0f, "intensity bounds");
        Check(HeatView.Intensity(3, 10) > 0.5f && HeatView.Intensity(3, 10) < 1f, "intensity is log scaled");
        Check(new HeatView(HeatMode.ByTask, 2).Equals(new HeatView(HeatMode.ByTask, 2)) && !new HeatView(HeatMode.ByTask, 2).Equals(new HeatView(HeatMode.ByTask, 3)), "view equality");
        Check(HeatView.Default.Mode == HeatMode.Traffic && HeatView.Current.Equals(HeatView.Default), "default view is all traffic");

        // Export names.
        var at = new DateTime(2026, 12, 21, 4, 5, 6);
        Check(ExportNames.Stem("My Town", "My Town (57)", at) == "My Town (57)-20261221-040506", "save named after the settlement: save name only");
        Check(ExportNames.Stem("My Town", "Autosave 3", at) == "My Town-Autosave 3-20261221-040506", "other save names keep the settlement");
        Check(ExportNames.Stem(null, null, at) == "heatmap-20261221-040506" && ExportNames.Stem(" ", "", at) == "heatmap-20261221-040506", "no names: heatmap fallback");
        Check(ExportNames.Stem("A/B:C*", "x?.", at) == "A_B_C_-x_-20261221-040506", "unsafe file characters replaced: " + ExportNames.Stem("A/B:C*", "x?.", at));
        Check(ExportNames.Stem(new string('a', 100), null, at).Length == 60 + 16, "long names are cut to 60");

        // Phase 2: road spots, zipline impact, heights.
        var p2 = new HeatGrid(20, 20);
        p2.TryIndex(2, 2, out var a);
        p2.TryIndex(3, 2, out var b);
        p2.TryIndex(15, 15, out var c);
        p2.AddMove(a, MoveKind.Walk, 100, 300, 0);
        p2.AddMove(b, MoveKind.Walk, 90, 270, 0);
        p2.AddMove(c, MoveKind.Walk, 50, 150, 0);
        Check(p2.HeightAt(a) == -1, "height unknown until a walker is seen");
        p2.SetHeight(a, 7);
        Check(p2.HeightAt(a) == 7, "height is kept per column");
        var road = new HeatView(HeatMode.RoadSpots, HeatView.AllTasks);
        Check(road.Value(p2, a) == 100, "road layer counts walking on a tile without a road");
        p2.SetRoad(a, true);
        Check(road.Value(p2, a) == 0, "road layer ignores road tiles");
        p2.SetRoad(a, false);
        var spots = road.TopSpots(p2, 20, 4);
        Check(spots.Count == 2 && spots[0].X == 2 && spots[0].Y == 2 && spots[0].Height == 7 && spots[1].X == 15,
            "top spots: busiest first, a neighbour within the spacing is skipped");
        Check(road.TopSpots(p2, 1, 4).Count == 1, "top spots stop at the count");
        Check(Math.Abs(p2.AverageWalkSpeed() - 3f) < 1e-4, "city walk speed = walked metres / walked seconds");
        Check(new HeatGrid(5, 5).AverageWalkSpeed() == 0, "no walk speed under a minute of walking");

        var z = new HeatGrid(4, 1);
        z.AddMove(0, MoveKind.Zipline, 10, 60, 0);   // 60 m in 10 s; walking 60 m at 3 m/s takes 20 s: saves 10 s
        z.AddMove(1, MoveKind.Zipline, 30, 30, 0);   // slower than walking: counts as 0, not a loss
        Check(Math.Abs(HeatView.SavedSeconds(z, 0, 3f) - 10f) < 1e-4, "zipline saving = metres / walk speed - riding seconds");
        Check(HeatView.SavedSeconds(z, 1, 3f) == 0, "a slow zipline stretch saves nothing (never negative)");
        Check(HeatView.SavedSeconds(z, 0, 0f) == 0, "no saving without a walk speed");
        Check(Math.Abs(HeatView.SavedHours(z, 3f) - 10.0 / 3600) < 1e-9, "city total in hours");
        HeatView.WalkSpeed = 3f;
        var impact = new HeatView(HeatMode.ZiplineImpact, HeatView.AllTasks);
        Check(Math.Abs(impact.Value(z, 0) - 10f) < 1e-4, "zipline impact layer uses the saving");
        HeatView.WalkSpeed = 0f;

        // Phase 3: coverage.
        var rangeA = new List<Tile> { new Tile(1, 1, 2), new Tile(2, 1, 2), new Tile(1, 1, 3) };
        var rangeB = new List<Tile> { new Tile(2, 1, 2), new Tile(8, 8, 1), new Tile(-1, 0, 0), new Tile(50, 0, 0) };
        var coverTargets = new List<Tile> { new Tile(1, 1, 2), new Tile(8, 8, 1), new Tile(5, 5, 0), new Tile(5, 6, 0), new Tile(19, 19, 0) };
        var cov = Coverage.FromRanges(20, 20, "Lumberjack", new List<IEnumerable<Tile>> { rangeA, rangeB }, coverTargets);
        Check(cov.Covered.Count == 3, "coverage: overlapping ranges count each tile once, tiles off the map are skipped");
        Check(cov.CoverLevel[1 * 20 + 1] == 2, "coverage keeps the first level seen for a tile");
        Check(cov.Buildings == 2 && cov.Targets.Count == 5 && cov.Uncovered.Count == 3, "coverage: 2 of 5 targets in range");
        Check(cov.Clusters.Count == 2 && cov.Clusters[0].Value == 2 && cov.Clusters[0].X == 5, "clusters: biggest group first, placed on a real target");
        Check(!cov.WhatIf && !cov.Capped, "real ranges are not what-if and not capped");

        var whatIf = Coverage.FromRadius(20, 20, "Lumberjack", new List<Tile> { new Tile(5, 5, 4) }, 2, coverTargets, (x, y) => x == 5 && y == 7 ? 9 : -1);
        Check(whatIf.WhatIf && whatIf.Radius == 2 && whatIf.Covered.Count == 13, "what-if: a radius-2 circle covers 13 tiles");
        Check(whatIf.IsCovered(5, 7) && !whatIf.IsCovered(7, 7) && whatIf.CoverLevel[7 * 20 + 5] == 9 && whatIf.CoverLevel[5 * 20 + 5] == 4,
            "what-if uses the recorded level where known, else the building's");
        Check(whatIf.Uncovered.Count == 3, "what-if: the targets at 5,5 and 5,6 are covered");
        var edge = Coverage.FromRadius(4, 4, "x", new List<Tile> { new Tile(0, 0, 0) }, 10, new List<Tile>());
        Check(edge.Covered.Count == 16, "what-if circles are clipped to the map");

        var many = new List<Tile>();
        for (var k = 0; k < 30; k++) many.Add(new Tile(k * 9, 0, 0));
        Check(Coverage.Clusters(many, 8, 10).Count == 10, "at most 10 clusters");
        Check(Coverage.Clusters(new List<Tile>(), 8, 10).Count == 0, "no uncovered targets, no clusters");

        var coverHtml = HeatHtml.BuildCoverage(cov, "City Heat Map: coverage");
        Check(coverHtml.Contains("\"targets_outside_range\":[105,1,125,1,399,1]") && coverHtml.Contains("\"coverage\":[21,1,22,1,105,101,125,101,168,1,399,101]") && coverHtml.Contains("Lumberjack: 2 buildings"),
            "coverage page holds both layers and the summary");
        Check(coverHtml.Contains("name=\"viewport\""), "exported pages fit a phone screen");
        Check(coverHtml.Contains("P=[[26,64,242],[153,191,255],[255,242,204],[255,217,0],[255,128,0],[230,13,13]]") && coverHtml.Contains("linear-gradient(90deg,rgb(26,64,242)") && coverHtml.Contains("<span>low</span>"),
            "pages use the game's cold-to-hot scale and show the legend");

        // Travel distance (builders, haulers, district centres).
        var travelTargets = new List<Tile> { new Tile(1, 1, 0), new Tile(2, 2, 0), new Tile(10, 10, 0), new Tile(11, 10, 0), new Tile(30, 30, 0) };
        var travelMetres = new List<float> { 10f, 40f, 55f, 90f, float.NaN };
        var travel = Coverage.FromTravel(40, 40, "Builders' hut", 2, travelTargets, travelMetres, 40f);
        Check(travel.Travel && travel.Targets.Count == 5 && travel.Uncovered.Count == 3 && travel.Unreachable == 1, "travel: 2 within 40 m, 2 beyond, 1 without a path");
        Check(Math.Abs(travel.TargetHeat[0] - 0.15f) < 1e-5 && Math.Abs(travel.TargetHeat[1] - 0.6f) < 1e-5 && travel.TargetHeat[2] == 1f && travel.TargetHeat[4] == 1f,
            "travel heat: near blue, 0.6 at the comfortable distance, red beyond or without a path");
        Check(travel.Clusters.Count == 2 && travel.Clusters[0].X == 30 && travel.Clusters[0].Value == Coverage.UnreachableValue && travel.Clusters[1].X == 11 && travel.Clusters[1].Value == 90f,
            "travel clusters: no path first, then the farthest target of each group");
        var relaxed = Coverage.FromTravel(40, 40, "Builders' hut", 2, travelTargets, travelMetres, 100f);
        Check(relaxed.Uncovered.Count == 1, "a longer comfortable distance only reclassifies");
        var withPaused = Coverage.FromTravel(40, 40, "Builders' hut", 2, travelTargets, travelMetres, 40f, new[] { false, true, false, true, false }, 7);
        Check(withPaused.PausedTargets == 2 && withPaused.ActiveTargets == 3 && withPaused.OtherDistrict == 7 && withPaused.TargetPaused[1] && !withPaused.TargetPaused[0],
            "paused sites are measured and flagged; other-district sites only counted");
        Check(withPaused.Uncovered.Count == travel.Uncovered.Count && withPaused.Unreachable == 1 && travel.PausedTargets == 0 && travel.TargetPaused.Count == 5,
            "the paused flag changes no distance or colour; without flags every target is active");
        var withUnknown = Coverage.FromTravel(40, 40, "Builders' hut", 2, travelTargets, travelMetres, 40f, new[] { false, true, false, false, false }, 0, new[] { false, false, false, false, true });
        Check(withUnknown.Unknown == 1 && withUnknown.Unreachable == 0 && withUnknown.Targets.Count == 4 && withUnknown.Uncovered.Count == 2 && withUnknown.PausedTargets == 1
            && withUnknown.Clusters.TrueForAll(c => c.Value != Coverage.UnreachableValue) && travel.Unknown == 0,
            "sites with no access points are unknown: not drawn, not counted as no path or beyond, not in the far list");
        // Nearest workplace by path: straight lines 10, 30, 50; paths 60, 35, 55.
        var tried = new List<int>();
        var paths = new[] { 60f, 35f, 55f };
        var shortest = Coverage.ShortestPath(new[] { 30f, 10f, 50f }, k => { tried.Add(k); return paths[k]; });
        Check(shortest == 35f, "the shortest path wins, not the nearest straight line");
        Check(tried.Count == 2 && tried[0] == 1 && tried[1] == 0, "nearest straight line first; the 50 one is skipped (50 >= 35)");
        var early = new List<int>();
        Check(Coverage.ShortestPath(new[] { 5f, 40f, 90f }, k => { early.Add(k); return 20f; }) == 20f && early.Count == 1,
            "a candidate whose straight line is longer than the best path is not pathed");
        Check(float.IsNaN(Coverage.ShortestPath(new[] { 5f, 9f }, k => float.NaN)), "no path to any candidate is NaN");
        Check(Coverage.ShortestPath(new[] { 5f, 9f }, k => k == 0 ? float.NaN : 12f) == 12f, "a failed nearer candidate does not stop the search");
        var travelHtml = HeatHtml.BuildCoverage(travel, "City Heat Map: coverage");
        Check(travelHtml.Contains("\"walk_m\":[41,10,82,40,410,55,411,90,1230,9999]") && travelHtml.Contains("\"beyond_comfortable\":[410,1,411,1,1230,1]")
              && travelHtml.Contains("3 beyond 40 m, 1 without a path"), "travel page holds metres, the far count and the summary");

        // Phase 4: distance walked.
        var ws = new WalkerStats();
        ws.Add(3, "Ann", 1, 50f);
        ws.Add(1, "Bo", 0, 80f);
        ws.Add(2, "Cy", 2, 80f);
        ws.Add(3, "Anna", 1, 40f);
        var top = ws.Top(10);
        Check(top.Count == 3 && top[0].Id == 3 && top[0].Metres == 90f && top[0].Name == "Anna", "walkers: most metres first, name from the latest call");
        Check(top[1].Id == 1 && top[2].Id == 2, "walkers: ties go to the smaller id");
        Check(ws.Top(2).Count == 2 && ws.Top(0).Count == 0, "top stops at n");
        Check(ws.GroupMetres(1) == 90f && ws.GroupMetres(0) == 80f && Math.Abs(ws.TotalMetres - 250) < 1e-6, "group and city totals");
        ws.Add(4, "Di", 99, 5f);
        ws.Add(5, "Ed", -1, 5f);
        Check(ws.GroupMetres(TaskGroups.Other) == 10f, "out-of-range group goes to other");
        ws.Add(6, "Fi", 0, 0f);
        ws.Add(6, "Fi", 0, -3f);
        ws.Add(6, "Fi", 0, float.NaN);
        Check(ws.Top(10).Count == 5 && ws.GroupMetres(0) == 80f && Math.Abs(ws.TotalMetres - 260) < 1e-6, "zero, negative and NaN metres are ignored");
        ws.Scale(0.5f);
        Check(ws.Top(1)[0].Metres == 45f && ws.GroupMetres(1) == 45f && Math.Abs(ws.TotalMetres - 130) < 1e-6, "scale halves walkers, groups and total");
        ws.Scale(1.5f);
        Check(ws.Top(1)[0].Metres == 45f, "scale factor >= 1 does nothing");
        ws.Clear();
        Check(ws.Top(10).Count == 0 && ws.GroupMetres(1) == 0 && ws.TotalMetres == 0, "walkers clear");

        HeatSettings.SetDecayHalfLife(-5);
        Check(HeatSettings.DecayHalfLifeHours == 0, "panel half-life clamps to 0");
        HeatSettings.SetDecayHalfLife(999);
        Check(HeatSettings.DecayHalfLifeHours == 240, "panel half-life clamps to 240");
        Check(HeatGrid.DecayFactor(12, 12) == 0.5f && HeatGrid.DecayFactor(0, 12) == 1f && HeatGrid.DecayFactor(5, 0) == 1f, "decay: one half-life, no time, off");

        // Live grid: fixed one-hour memory, independent of the totals fade setting.
        Check(Math.Abs(LiveGrid.DecayFactor(1f) - 0.5f) < 1e-6, "live: one-hour half-life");
        Check(Math.Abs(Math.Pow(LiveGrid.DecayFactor(0.25f), 4) - 0.5) < 1e-5, "live: quarter-hour factors compose");
        Check(LiveGrid.DecayFactor(0f) == 1f && LiveGrid.DecayFactor(-1f) == 1f, "live: no decay for zero or negative time");

        var live = new LiveGrid(3, 2);
        ILiveHeat liveHeat = live;
        Check(liveHeat.Width == 3 && liveHeat.Height == 2 && liveHeat.LayerCount == 4 && liveHeat.Version == 0,
            "live: read-only interface dimensions and version");
        Check(live.TryIndex(1, 1, out var liveIndex) && liveIndex == 4, "live: row-major cell index");
        Check(!live.TryIndex(-1, 0, out var liveOutside) && liveOutside == -1
            && !live.TryIndex(3, 0, out _) && !live.TryIndex(0, 2, out _), "live: index bounds");
        var liveBoundsThrew = false;
        try { new LiveGrid(0, 2); } catch (ArgumentOutOfRangeException) { liveBoundsThrew = true; }
        Check(liveBoundsThrew, "live: zero-size map rejected");
        liveBoundsThrew = false;
        try { new LiveGrid(2, 4097); } catch (ArgumentOutOfRangeException) { liveBoundsThrew = true; }
        Check(liveBoundsThrew, "live: oversized map rejected");

        var liveVersion = live.Version;
        live.AddMove(liveIndex, MoveKind.Walk, 10f, 8f);
        Check(live.Version == liveVersion + 1, "live: walking add increments version");
        liveVersion = live.Version;
        live.AddMove(liveIndex, MoveKind.Zipline, 3f, 100f);
        Check(live.Version == liveVersion + 1, "live: zipline add increments version");
        liveVersion = live.Version;
        live.SetWalkSpeed(2f);
        Check(live.WalkSpeed == 2f && live.Version == liveVersion + 1, "live: speed change increments version");
        Check(liveHeat.Value(LiveGrid.Traffic, 1, 1) == 13f && liveHeat.Value(LiveGrid.Zipline, 1, 1) == 3f
            && liveHeat.Value(LiveGrid.Slow, 1, 1) == 6f, "live: traffic, zipline and lost walking seconds through interface");
        Check(live.Value(LiveGrid.Traffic, -1, 0) == 0f && live.Value(LiveGrid.Zipline, 3, 0) == 0f
            && live.Value(LiveGrid.Slow, 0, 2) == 0f && live.Value(-1, 1, 1) == 0f
            && live.Value(liveHeat.LayerCount, 1, 1) == 0f, "live: outside map and unknown layers are zero");
        Check(liveHeat.LayerIndex("unknown") == -1 && liveHeat.LayerIndex("Traffic") == -1
            && liveHeat.LayerIndex(null) == -1, "live: layer ids use ordinal comparison");
        var liveIds = new[] { "traffic", "zipline", "slow", "tube" };
        for (var liveLayer = 0; liveLayer < liveHeat.LayerCount; liveLayer++)
            Check(liveHeat.LayerId(liveLayer) == liveIds[liveLayer]
                && liveHeat.LayerIndex(liveHeat.LayerId(liveLayer)) == liveLayer, "live: layer id round trip " + liveLayer);
        liveVersion = live.Version;
        live.SetWalkSpeed(2f);
        live.Decay(0f);
        Check(live.Version == liveVersion, "live: same speed and zero decay keep version");
        Check(live.Max(LiveGrid.Slow) == 6f, "live: slow maximum cached");
        live.SetWalkSpeed(0f);
        Check(live.Value(LiveGrid.Slow, 1, 1) == 0f && live.Max(LiveGrid.Slow) == 0f, "live: no lost time without walk speed");
        live.SetWalkSpeed(2f);

        live.AddMove(0, MoveKind.Walk, 20f, 30f);
        live.AddMove(0, MoveKind.Zipline, 1f, 5f);
        live.AddMove(2, MoveKind.Zipline, 9f, 18f);
        Check(live.Max(LiveGrid.Traffic) == 21f && live.Max(LiveGrid.Zipline) == 9f
            && live.Max(LiveGrid.Traffic) == live.ScanMax(LiveGrid.Traffic)
            && live.Max(LiveGrid.Zipline) == live.ScanMax(LiveGrid.Zipline), "live: running maxima match scans");
        Check(live.Max(LiveGrid.Slow) == 6f && live.Max(LiveGrid.Slow) == live.ScanMax(LiveGrid.Slow), "live: slow maximum matches scan");
        // Extra metres lower the previous slowest tile; the maximum must move to tile 0.
        live.AddMove(liveIndex, MoveKind.Walk, 1f, 20f);
        Check(live.Max(LiveGrid.Slow) == 5f && live.Max(LiveGrid.Slow) == live.ScanMax(LiveGrid.Slow),
            "live: slow maximum updates when an add lowers the slowest tile");
        live.AddMove(2, MoveKind.Walk, 30f, 2f);
        Check(live.Max(LiveGrid.Slow) == 29f && live.Max(LiveGrid.Slow) == live.ScanMax(LiveGrid.Slow),
            "live: slow maximum moves to a newly slower tile");
        var liveTrafficMax = live.Max(LiveGrid.Traffic);
        var liveZiplineMax = live.Max(LiveGrid.Zipline);
        liveVersion = live.Version;
        live.Decay(1f);
        Check(live.Version == liveVersion + 1, "live: positive decay increments version");
        Check(Math.Abs(live.Max(LiveGrid.Traffic) - liveTrafficMax * 0.5f) < 1e-5
            && Math.Abs(live.Max(LiveGrid.Zipline) - liveZiplineMax * 0.5f) < 1e-5
            && Math.Abs(live.Max(LiveGrid.Traffic) - live.ScanMax(LiveGrid.Traffic)) < 1e-5
            && Math.Abs(live.Max(LiveGrid.Zipline) - live.ScanMax(LiveGrid.Zipline)) < 1e-5,
            "live: decayed running maxima halve and match scans");
        Check(live.Max(LiveGrid.Slow) == 14.5f && live.Max(LiveGrid.Slow) == live.ScanMax(LiveGrid.Slow),
            "live: slow maximum refreshes after decay");
        liveVersion = live.Version;
        live.Clear();
        Check(live.Version == liveVersion + 1, "live: clear increments version");
        var liveCleared = true;
        for (var liveLayer = 0; liveLayer < live.LayerCount; liveLayer++)
        {
            liveCleared &= live.Max(liveLayer) == 0f;
            for (var liveY = 0; liveY < live.Height; liveY++)
                for (var liveX = 0; liveX < live.Width; liveX++)
                    liveCleared &= live.Value(liveLayer, liveX, liveY) == 0f;
        }
        Check(liveCleared, "live: clear zeros every cell and maximum");

        var liveTubes = new LiveGrid(2, 1);
        liveTubes.SetWalkSpeed(2f);
        var tubeVersion = liveTubes.Version;
        liveTubes.AddMove(0, MoveKind.Tube, 8f, 0.1f);
        Check(liveTubes.Version == tubeVersion + 1, "live tube: add increments version");
        Check(liveTubes.Value(LiveGrid.Tube, 0, 0) == 8f && liveTubes.Value(LiveGrid.Traffic, 0, 0) == 8f
            && liveTubes.Value(LiveGrid.Zipline, 0, 0) == 0f && liveTubes.Value(LiveGrid.Slow, 0, 0) == 0f,
            "live tube: tube and traffic include ride, zipline and slow exclude it");
        Check(liveTubes.Max(LiveGrid.Tube) == 8f && liveTubes.Max(LiveGrid.Tube) == liveTubes.ScanMax(LiveGrid.Tube),
            "live tube: first running maximum matches scan");
        liveTubes.AddMove(1, MoveKind.Tube, 12f, 1f);
        Check(liveTubes.Max(LiveGrid.Tube) == 12f && liveTubes.Max(LiveGrid.Tube) == liveTubes.ScanMax(LiveGrid.Tube),
            "live tube: running maximum moves to another tile");
        liveTubes.AddMove(0, MoveKind.Tube, 6f, 1f);
        Check(liveTubes.Max(LiveGrid.Tube) == 14f && liveTubes.Max(LiveGrid.Tube) == liveTubes.ScanMax(LiveGrid.Tube)
            && liveTubes.Max(LiveGrid.Traffic) == liveTubes.ScanMax(LiveGrid.Traffic),
            "live tube: repeated adds update tube and traffic maxima");
        liveTubes.AddMove(0, MoveKind.Walk, 2f, 4f);
        liveTubes.AddMove(0, MoveKind.Zipline, 3f, 30f);
        Check(liveTubes.Value(LiveGrid.Traffic, 0, 0) == 19f && liveTubes.Max(LiveGrid.Traffic) == 19f
            && liveTubes.Max(LiveGrid.Traffic) == liveTubes.ScanMax(LiveGrid.Traffic)
            && liveTubes.Value(LiveGrid.Tube, 0, 0) == 14f && liveTubes.Value(LiveGrid.Slow, 0, 0) == 0f,
            "live tube: mixed traffic totals all three modes without slow tube time");
        liveTubes.Decay(1f);
        Check(liveTubes.Value(LiveGrid.Tube, 0, 0) == 7f && liveTubes.Max(LiveGrid.Tube) == 7f
            && liveTubes.Max(LiveGrid.Tube) == liveTubes.ScanMax(LiveGrid.Tube)
            && liveTubes.Value(LiveGrid.Traffic, 0, 0) == 9.5f
            && liveTubes.Max(LiveGrid.Traffic) == liveTubes.ScanMax(LiveGrid.Traffic),
            "live tube: one-hour decay halves values and exact running maxima");
        liveTubes.Clear();
        Check(liveTubes.Value(LiveGrid.Tube, 0, 0) == 0f && liveTubes.Value(LiveGrid.Tube, 1, 0) == 0f
            && liveTubes.Max(LiveGrid.Tube) == 0f && liveTubes.ScanMax(LiveGrid.Tube) == 0f
            && liveTubes.Max(LiveGrid.Traffic) == 0f, "live tube: clear zeros tube cells and maxima");

        var liveSteps = new LiveGrid(1, 1);
        var liveHour = new LiveGrid(1, 1);
        foreach (var liveSample in new[] { liveSteps, liveHour })
        {
            liveSample.SetWalkSpeed(2f);
            liveSample.AddMove(0, MoveKind.Walk, 10f, 8f);
            liveSample.AddMove(0, MoveKind.Zipline, 3f, 100f);
        }
        HeatSettings.SetDecayHalfLife(0);
        for (var liveStep = 0; liveStep < 4; liveStep++) liveSteps.Decay(0.25f);
        liveHour.Decay(1f);
        for (var liveLayer = 0; liveLayer < liveSteps.LayerCount; liveLayer++)
            Check(Math.Abs(liveSteps.Value(liveLayer, 0, 0) - liveHour.Value(liveLayer, 0, 0)) < 1e-4,
                "live: four quarter-hours equal one hour, fade off, layer " + liveLayer);
        Check(liveHour.Value(LiveGrid.Traffic, 0, 0) == 6.5f, "live: decay stays on when totals fade is off");
        Check(new LiveGrid(256, 256).Bytes == 4L * 4 * 256 * 256, "live: array memory of a 256x256 map");

        // Better Maps reads this frozen, row-major copy while drawing over several frames.
        var mapValues = new MapValues();
        var mapInput = new[] { 0f, 1f, 3f, 9f, 30f, 99f };
        mapValues.Copy(3, 2, i => mapInput[i]);
        Check(mapValues.At(0, 0) == -1f && mapValues.At(2, 1) == 1f && mapValues.Max == 99f,
            "map values: zero is absent and the maximum is one");
        Check(mapValues.At(1, 0) < mapValues.At(2, 0) && mapValues.At(2, 0) < mapValues.At(0, 1)
            && mapValues.At(0, 1) < mapValues.At(1, 1) && mapValues.At(1, 1) < mapValues.At(2, 1),
            "map values: logarithmic scale is monotonic across rows");
        foreach (var sampleIndex in new[] { 1, 2, 3, 4, 5 })
        {
            var oldScale = (float)Math.Min(1.0, Math.Log(1 + mapInput[sampleIndex]) / Math.Log(100));
            Check(Math.Abs(mapValues.Buffer[sampleIndex] - oldScale) < 1e-6
                && mapValues.Buffer[sampleIndex] == HeatView.Intensity(mapInput[sampleIndex], 99f),
                "map values: matches the old scale at sample " + sampleIndex);
        }
        Check(mapValues.At(-1, 0) == -1f && mapValues.At(0, -1) == -1f
            && mapValues.At(3, 0) == -1f && mapValues.At(0, 2) == -1f
            && mapValues.At(int.MaxValue, int.MinValue) == -1f,
            "map values: every outside coordinate is absent");
        var mapBuffer = mapValues.Buffer;
        var mapSnapshot = mapValues.Snapshot;
        var frozenMapValue = mapValues.At(1, 0);
        mapInput[1] = 99f;
        Check(mapValues.At(1, 0) == frozenMapValue, "map values: lookup never reads the changing source");
        Check(mapValues.Snapshot == mapSnapshot, "map values: unchanged snapshot keeps ring cache valid");
        mapValues.Copy(3, 2, i => mapInput[i]);
        Check(mapValues.Snapshot != mapSnapshot, "map values: copied snapshot invalidates ring cache");
        Check(ReferenceEquals(mapBuffer, mapValues.Buffer) && mapValues.At(1, 0) == 1f,
            "map values: refresh reuses the buffer and copies new values");
        mapValues.Copy(2, 3, _ => 0f);
        Check(ReferenceEquals(mapBuffer, mapValues.Buffer) && mapValues.Width == 2 && mapValues.Height == 3
            && mapValues.At(1, 2) == -1f && mapValues.At(2, 0) == -1f && mapValues.Max == 0f,
            "map values: same-size reshape reuses storage and clears old heat");
        mapValues.Copy(1, 1, _ => 2f);
        Check(!ReferenceEquals(mapBuffer, mapValues.Buffer) && mapValues.Buffer.Length == 1
            && mapValues.At(0, 0) == 1f, "map values: map size change replaces the buffer");
        mapValues.Copy(0, 0, _ => throw new Exception("empty snapshot must not read"));
        Check(mapValues.At(0, 0) == -1f && mapValues.Max == 0f, "map values: unloaded map is absent");

        // Ring candidates use a bounded heap, followed by greedy Chebyshev spacing.
        Check(MapValues.TopSpaced(new[] { 2f, 9f, 1f, 7f, 5f }, 5, 3, 0, 3)
            .SequenceEqual(new[] { 1, 3, 4 }), "ring picker: bounded heap returns highest first");
        var ringTiles = new float[25];
        ringTiles[0] = 9f; ringTiles[6] = 8f; ringTiles[2] = 7f; ringTiles[24] = 6f;
        Check(MapValues.TopSpaced(ringTiles, 5, 4, 2, 64).SequenceEqual(new[] { 0, 2, 24 }),
            "ring picker: diagonal neighbours excluded, exact spacing allowed");
        Check(MapValues.TopSpaced(new[] { -3f, 0f, 2f, -1f, 4f }, 5, 10, 0, 64)
            .SequenceEqual(new[] { 4, 2 }), "ring picker: ignores nonpositive tiles and returns fewer than requested");
        Check(MapValues.TopSpaced(new[] { 0f, -1f }, 2, 5, 1, 64).Length == 0,
            "ring picker: no positive tiles gives no rings");
        Check(MapValues.TopSpaced(new[] { 3f, 3f, 3f, 3f }, 4, 2, 0, 2)
            .SequenceEqual(new[] { 0, 1 }), "ring picker: ties retain row-major order at heap cutoff");
        var ringRandom = new Random(124);
        var ringRandomValues = Enumerable.Range(0, 64 * 64).Select(_ => (float)ringRandom.NextDouble()).ToArray();
        var ringBrute = new List<int>();
        foreach (var i in Enumerable.Range(0, ringRandomValues.Length).Where(i => ringRandomValues[i] > 0)
            .OrderByDescending(i => ringRandomValues[i]))
        {
            if (ringBrute.Any(p => Math.Max(Math.Abs(p % 64 - i % 64), Math.Abs(p / 64 - i / 64)) < 4)) continue;
            ringBrute.Add(i);
            if (ringBrute.Count == 20) break;
        }
        Check(MapValues.TopSpaced(ringRandomValues, 64, 20, 4, 160).SequenceEqual(ringBrute),
            "ring picker: fixed-seed 64x64 grid matches full sort and spacing");

        var mapSource = new LiveGrid(1, 1);
        var mapVersion = mapValues.Version(mapSource.Version);
        Action mapOptionClick = mapValues.OptionChanged; // The callback used by every adapter option.
        mapOptionClick();
        Check(mapValues.Version(mapSource.Version) != mapVersion, "map version: option click changes stamp");
        mapVersion = mapValues.Version(mapSource.Version);
        mapOptionClick();
        Check(mapValues.Version(mapSource.Version) != mapVersion, "map version: each option click changes stamp");
        mapVersion = mapValues.Version(mapSource.Version);
        mapSource.AddMove(0, MoveKind.Walk, 1f, 1f);
        Check(mapValues.Version(mapSource.Version) != mapVersion, "map version: live source change invalidates copy");
        var mapTotals = new HeatGrid(1, 1);
        mapVersion = mapValues.Version(mapTotals.Version);
        mapTotals.AddMove(0, MoveKind.Tube, 2f, 1f, TaskGroups.Work);
        Check(mapValues.Version(mapTotals.Version) != mapVersion
            && mapValues.Version(mapTotals.Version) == mapValues.Version(mapTotals.Version),
            "map version: totals source changes invalidate; unchanged source stays stable");

        // Better Maps shows a map's first two letters when it has no icon: they must differ within the group.
        var locDir = Path.Combine(Path.GetDirectoryName(SourceDir()), "mod", "Localizations");
        foreach (var lang in new[] { "enUS", "esES" })
        {
            var names = File.ReadAllLines(Path.Combine(locDir, lang + ".csv"))
                .Where(l => l.StartsWith("CityHeatMap.Maps.Name.")).Select(l => l.Split(',')[1].Trim()).ToList();
            var firsts = names.Select(n => n.Substring(0, Math.Min(2, n.Length)).ToLowerInvariant()).ToList();
            Check(names.Count == 16, $"{lang}: 16 Better Maps map names");
            Check(firsts.Distinct().Count() == firsts.Count, $"{lang}: map names differ in their first two letters ({string.Join(" ", firsts)})");
            foreach (var key in new[] { "Maps.LiveDescription", "Maps.TotalDescription", "Maps.SourceTooltip", "Maps.FlowTooltip", "Maps.HomesTooltip", "Maps.WorstTooltip" })
            {
                var text = File.ReadAllLines(Path.Combine(locDir, lang + ".csv")).First(l => l.StartsWith("CityHeatMap." + key + ",")).Split(',')[1];
                var parts = text.Split(new[] { "\\n" }, StringSplitOptions.None);
                Check(parts.Length <= 3 && parts.All(l => l.Length <= 50), $"{lang}: {key} is at most 3 lines of 50 characters");
            }
        }

        // Every Better Maps map has its toolbar picture (and the meta file the game reads with it).
        var spriteDir = Path.Combine(Path.GetDirectoryName(SourceDir()), "mod", "Sprites", "CityHeatMap");
        var mapIds = File.ReadAllLines(Path.Combine(locDir, "enUS.csv")).Where(l => l.StartsWith("CityHeatMap.Maps.Name."))
            .Select(l => l.Split(',')[0].Substring("CityHeatMap.Maps.Name.".Length).Replace('.', '-')).ToList();
        var missing = mapIds.Where(i => !File.Exists(Path.Combine(spriteDir, i + ".png")) || !File.Exists(Path.Combine(spriteDir, i + ".png.meta.json"))).ToList();
        Check(mapIds.Count == 16 && missing.Count == 0, "every map has an icon png and meta" + (missing.Count > 0 ? ": missing " + string.Join(" ", missing) : ""));

        // 0.3.3.2: the Tracking bar's two lines stay short next to its button, even for a long commute.
        foreach (var lang in new[] { "enUS", "esES" })
        {
            string Loc(string key)
            {
                var rest = File.ReadAllLines(Path.Combine(locDir, lang + ".csv")).First(l => l.StartsWith("CityHeatMap.Tracking." + key + ",")).Substring(("CityHeatMap.Tracking." + key + ",").Length);
                return rest.StartsWith("\"") ? rest.Substring(1, rest.IndexOf('"', 1) - 1) : rest.Split(',')[0];
            }
            var line1 = string.Format(CultureInfo.InvariantCulture, Loc("Short"), 12.72f, 1370f);
            var line2 = string.Format(CultureInfo.InvariantCulture, Loc("ShortTrips"), 99, 99);
            Check(line1.Length <= 40 && Loc("ShortNoTrips").Length <= 40, $"{lang}: Tracking bar line 1 '{line1}' is at most 40 characters");
            Check(TrackingColours.Contrast(TrackingColours.HoverText, TrackingColours.HoverBackground) >= 4.5 && TrackingColours.Contrast("#CCCCCC", TrackingColours.HoverBackground) < 4.5, $"{lang}: hovered Tracking text reaches contrast 4.5 (and the stock #CCCCCC does not)");
            Check(string.Format(CultureInfo.InvariantCulture, Loc("ShortTrip"), 1, 0).StartsWith("1 ") && !Loc("ShortTrip").Contains("trips") && !Loc("ShortTrip").Contains("viajes"), $"{lang}: one trip reads in the singular");
            Check(line2.Length <= 48 && string.Format(CultureInfo.InvariantCulture, Loc("ShortDebuffs"), 99).Length <= 48, $"{lang}: Tracking bar line 2 '{line2}' is at most 48 characters");
        }

        // 0.3.0.3: option labels fit the small map's frame.
        foreach (var lang in new[] { "enUS", "esES" })
            foreach (var key in new[] { "Maps.Source", "Maps.Flow", "Maps.Homes", "Maps.Worst" })
            {
                var label = File.ReadAllLines(Path.Combine(locDir, lang + ".csv")).First(l => l.StartsWith("CityHeatMap." + key + ",")).Split(',')[1];
                Check(label.Length <= 8, $"{lang}: option {key} label '{label}' is at most 8 characters");
            }

        // 0.3.0.3: the tracked character survives the previous map's OnScreen(false) after Show.
        var screens = new MapScreens<string>();
        screens.OnScreen("cityheatmap.walking", true);
        screens.Tracked = "beaver";
        screens.OnScreen("cityheatmap.traffic", true);
        screens.OnScreen("cityheatmap.walking", false);
        screens.OnScreen("cityheatmap.traffic", false);
        Check(screens.Tracked == "beaver" && !screens.Any, "tracked character kept when maps switch or close");
        screens.Clear();
        Check(screens.Tracked == null, "unload clears the tracked character");

        // 0.3.0.3: a need visit where hunger rises only after leaving the building is tagged on the way back.
        var atEnter = new[] { 10f, 20f };
        var atExit = new[] { 10f, 20f };          // effects not applied yet when ExitedEnterable fires
        var atHome = new[] { 40f, 19f };          // hunger (index 0) rose, thirst fell a little
        Check(NeedRise.MostRisen(atEnter, atExit) == -1, "no rise inside the building: the old exit-only tag finds nothing");
        Check(NeedRise.MostRisen(new[] { 10f, 20f }, atHome) == 0, "rise since the trip start picks hunger");
        var tripLog = new CharacterLog(900, "Needy");
        tripLog.Exit(Place.Home, 8f, 0, 0);
        tripLog.Enter(Place.Other, 8.5f, 5, 5);
        tripLog.Exit(Place.Other, 9f, 5, 5);
        Check(tripLog.LastNeedTripUntagged, "need trip untagged after an exit with no rise");
        tripLog.Enter(Place.Home, 9.5f, 0, 0);
        tripLog.TagLastNeedTrip(NeedCategories.Of("Hunger"));
        Check(!tripLog.LastNeedTripUntagged && tripLog.Trips()[0].Category == NeedCategory.Food, "need trip tagged Food on return home");

        // 0.3.0.3: a need hint never claims more than the measured travel, and needs untagged trips of its category.
        var nb = new CharacterLog(901, "Carder");
        for (var day = 0; day < 3; day++)
        {
            nb.Exit(Place.Home, day * 24 + 8f, 0, 0);
            nb.AddMove(TaskGroups.Other, 1800f, 300f, false, day);
            nb.Enter(Place.Other, day * 24 + 8.5f, 5, 5);
            nb.Exit(Place.Other, day * 24 + 9f, 5, 5);
            nb.Enter(Place.Home, day * 24 + 9.5f, 0, 0);
        }
        nb.Budget.Sample(BudgetPart.Other, 72f, new bool[TimeBudget.MaxNeeds].Select((_, i) => i == 0).ToArray());
        var card = new NeedInfo { Id = "PunchCards", Name = "Punch Cards", DailyDelta = -1f, Maximum = 1f, HoursWarningThreshold = 6f };
        Check(Suggestions.Need(nb, 0, card, 0.1f) == null, "need hint skipped when no trip is tagged with that need");
        nb.TagLastNeedTrip(NeedCategory.Leisure);
        var cardHint = Suggestions.Need(nb, 0, card, 0.1f);
        Check(cardHint.HasValue && cardHint.Value.SavedHoursPerDay <= 0.5f * card.RefillsPerDay + 1e-4f && cardHint.Value.SavedHoursPerDay < 24f,
            $"need hint saves at most the measured trip hours x refills a day, not 24 h (got {(cardHint.HasValue ? cardHint.Value.SavedHoursPerDay : -1):0.##})");

        // 0.3.0.4: need-trip tags use every need that runs down, even with no warning threshold (stock-like hunger at 0).
        var specs = new (string, float)[] { ("Hunger", -0.03f), ("Thirst", -0.05f), ("Shelter", 0f), ("HH_HeartyMeals", -0.03f), ("Sleep", 0.1f) };
        var tagIds = NeedRise.Decaying(specs);
        Check(tagIds.Length == 3 && tagIds[0] == "Hunger" && tagIds[1] == "Thirst" && tagIds[2] == "HH_HeartyMeals", "tag ids keep all decaying needs, no warning filter, no 8 cap");
        var manyNeeds = Enumerable.Range(0, 20).Select(i => ("N" + i, -0.1f)).Concat(new[] { ("Hunger", -0.1f) }).ToArray();
        Check(NeedRise.Decaying(manyNeeds).Length == 21 && NeedRise.Decaying(manyNeeds)[20] == "Hunger", "a 21st need such as hunger is still tracked");
        // Fake trip with hunger at a 0 warning threshold: rise picks hunger and tags Food.
        var tripRise = NeedRise.MostRisen(new[] { 0.2f, 0.5f, 0.3f }, new[] { 0.9f, 0.48f, 0.3f });
        Check(tripRise == 0 && NeedCategories.Of(tagIds[tripRise]) == NeedCategory.Food, "fake need trip where hunger rises is tagged Food");

        // 0.3.0.5: stock needs have a 0 warning threshold; critical ones (hunger) still count, from 0 points down.
        var hunger0 = new NeedInfo { Id = "Hunger", Name = "Hunger", DailyDelta = -1.2f, Maximum = 1f, HoursWarningThreshold = 0f };
        var leisure0 = new NeedInfo { Id = "Fun", Name = "Fun", DailyDelta = -0.5f, Maximum = 1f, HoursWarningThreshold = 0f };
        var modNeed = new NeedInfo { Id = "HH_Tea", Name = "Tea", DailyDelta = -0.3f, Maximum = 1f, HoursWarningThreshold = 4f };
        var warn = NeedInfo.WarningNeeds(new[] { (leisure0, false), (modNeed, false), (hunger0, true) }, TimeBudget.MaxNeeds);
        Check(warn.Length == 2 && warn[0].Id == "Hunger" && warn[1].Id == "HH_Tea", "warning list keeps critical 0-threshold hunger first and mod thresholds; drops non-critical 0-threshold needs");
        var capped = NeedInfo.WarningNeeds(Enumerable.Range(0, 10).Select(i => (new NeedInfo { Id = "M" + i, DailyDelta = -1f, HoursWarningThreshold = 2f }, false)).Concat(new[] { (hunger0, true) }), 8);
        Check(capped.Length == 8 && capped[0].Id == "Hunger", "the cap of 8 never drops a critical need");
        Check(!hunger0.IsBelowWarning(0.01f) && hunger0.IsBelowWarning(0f) && hunger0.IsBelowWarning(-0.3f), "0-threshold hunger is below warning at 0 points and under");
        Check(hunger0.RefillsPerDay > 0, "0-threshold hunger still has a refill rate for hints");
        // Hunger drops by 0.05 an hour from 0.22: above 0 for 4 h, then 6 h at or below 0.
        var starve = new TimeBudget();
        for (var h = 1; h <= 10; h++) starve.Sample(BudgetPart.Other, 1f, new[] { hunger0.IsBelowWarning(0.22f - 0.05f * h) });
        Check(Math.Abs(starve.BelowWarningHours[0] - 6f) < 1e-4, $"hours at or below the hurt point are counted (got {starve.BelowWarningHours[0]:0.##})");

        // 0.3.0.6: the hooks are patched only while recording; a switch patches and unpatches once per real change.
        int patched = 0, unpatched = 0;
        var hooks = new PatchSwitch(() => patched++, () => unpatched++);
        hooks.Set(true); hooks.Set(true); hooks.Set(false); hooks.Set(false); hooks.Set(true);
        Check(hooks.On && patched == 2 && unpatched == 1, "patch switch: patch, unpatch, repatch, each once per change");
        var failing = new PatchSwitch(() => throw new InvalidOperationException("x"), () => { });
        try { failing.Set(true); } catch (InvalidOperationException) { }
        Check(!failing.On, "a failed patch leaves the switch off");

        // 0.3.0.6: batched moves on one tile give the same seconds and metres totals as one add per move.
        {
            var direct = new HeatGrid(8, 8); var batched = new HeatGrid(8, 8);
            var slot = new MoveSlot();
            Action<MoveSlot> flush = sl => { batched.AddMove(sl.Index, sl.Kind, sl.Seconds, sl.Metres, sl.Group); batched.AddFlow(sl.Index, sl.Dx, sl.Dz); };
            var x = 0.0f; var flushes = 0;
            for (var i = 0; i < 400; i++)
            {
                x += 0.125f;                                   // exact binary steps: sums are exact either way
                var tile = (int)x % 8;
                var kind = i % 97 < 10 ? MoveKind.Zipline : MoveKind.Walk;
                var group = i % 53 < 5 ? 2 : 1;
                direct.AddMove(tile, kind, 0.25f, 0.125f, group); direct.AddFlow(tile, 0.125f, 0f);
                if (MoveBatch.Add(slot, tile, kind, group, 0.25f, 0.125f, 0.125f, 0f, 0, flush)) flushes++;
            }
            MoveBatch.Flush(slot, flush);
            var same = true;
            foreach (var layer in new[] { HeatGrid.WalkSeconds, HeatGrid.WalkMetres, HeatGrid.ZiplineSeconds, HeatGrid.ZiplineMetres, HeatGrid.FirstGroup + 1, HeatGrid.FirstGroup + 2 })
                for (var cell = 0; cell < 8; cell++) same &= direct.Get(layer, cell) == batched.Get(layer, cell);
            for (var cell = 0; cell < 8; cell++) same &= direct.FlowXAt(cell) == batched.FlowXAt(cell);
            Check(same, "tile batching keeps every seconds, metres, group and straight-flow total exact");
            Check(flushes > 0 && flushes < 400 && !slot.Pending, $"tile batching flushes on change and at the end ({flushes} flushes for 400 moves)");
            var capSlot = new MoveSlot(); var capFlushes = 0;
            for (var i = 0; i < 10; i++) if (MoveBatch.Add(capSlot, 3, MoveKind.Walk, 0, 0.25f, 0f, 0f, 0f, 0, _ => { })) capFlushes++;
            Check(capFlushes == 2, $"a character standing on one tile is recorded at least every {MoveBatch.MaxSeconds} s (got {capFlushes} flushes in 2.5 s)");
        }

        // 0.3.0.7: the 0.3.0.6 crash. A held-back move whose character was destroyed (death, or a kit growing up into
        // a new adult entity) must be dropped by the sweep, never flushed, and its slot forgotten.
        {
            var alive = new HashSet<MoveSlot>();
            var flushed = new List<MoveSlot>();
            Action<MoveSlot> flushOrThrow = sl => { if (!alive.Contains(sl)) throw new NullReferenceException("destroyed"); flushed.Add(sl); };
            var walker = new MoveSlot(); var dying = new MoveSlot(); var kit = new MoveSlot(); var adult = new MoveSlot();
            foreach (var sl in new[] { walker, dying, kit }) { alive.Add(sl); MoveBatch.Add(sl, 5, MoveKind.Walk, 1, 0.25f, 0.5f, 0.5f, 0f, 0, flushOrThrow); sl.LastFrame = 10; }
            var slots = new List<MoveSlot> { walker, dying, kit };
            alive.Remove(dying);                       // died while its move was held back
            alive.Remove(kit);                         // kit grew up: old entity destroyed...
            alive.Add(adult); slots.Add(adult);        // ...and the adult is a new character with its own slot
            MoveBatch.Add(adult, 6, MoveKind.Walk, 1, 0.25f, 0.5f, 0.5f, 0f, 0, flushOrThrow); adult.LastFrame = 10;
            var removedSlots = new List<MoveSlot>(); var errors = 0;
            var sweepThrew = false;
            try { MoveBatch.Sweep(slots, 100, alive.Contains, flushOrThrow, removedSlots, (_, __) => errors++); } catch { sweepThrew = true; }
            Check(!sweepThrew && removedSlots.Count == 2 && removedSlots.Contains(dying) && removedSlots.Contains(kit) && errors == 0,
                "sweep drops a dead beaver's and a grown-up kit's held-back moves without throwing");
            Check(flushed.Count == 2 && flushed.Contains(walker) && flushed.Contains(adult) && !dying.Pending && !kit.Pending,
                "sweep still records the living walker and the new adult; the dropped moves are not recorded");
            Check(slots.Count == 2 && !slots.Contains(dying) && !slots.Contains(kit), "removed slots leave the sweep list");
            flushed.Clear();
            MoveBatch.Add(walker, 7, MoveKind.Walk, 1, 0.25f, 0.5f, 0.5f, 0f, 0, flushOrThrow); walker.LastFrame = 20;
            MoveBatch.Sweep(slots, 100, alive.Contains, flushOrThrow, removedSlots, (_, __) => errors++);
            Check(flushed.Count == 1 && flushed[0] == walker && removedSlots.Count == 0, "a removed slot is not swept again");
            // A flush that throws for a slot that still looks alive is dropped and reported once per error, not rethrown.
            var odd = new MoveSlot(); MoveBatch.Add(odd, 1, MoveKind.Walk, 0, 0.25f, 0f, 0f, 0f, 0, _ => { }); odd.LastFrame = 1;
            var oddList = new List<MoveSlot> { odd };
            sweepThrew = false;
            try { MoveBatch.Sweep(oddList, 100, _ => true, _ => throw new InvalidOperationException("bad"), removedSlots, (_, __) => errors++); } catch { sweepThrew = true; }
            Check(!sweepThrew && errors == 1 && oddList.Count == 0 && !odd.Pending, "a slot whose flush throws is dropped and reported, never rethrown");
            // 0.3.0.7 run: the entity was flagged deleted while its Unity object still lived, and GetComponent threw.
            // Such a slot must be dropped by the alive check itself: no flush, no error.
            var deleting = new MoveSlot(); MoveBatch.Add(deleting, 2, MoveKind.Walk, 0, 0.25f, 0f, 0f, 0f, 0, _ => { }); deleting.LastFrame = 1;
            var deletingList = new List<MoveSlot> { deleting };
            var deletedFlag = new HashSet<MoveSlot> { deleting };
            var deletingFlushes = 0; var errorsBefore = errors; sweepThrew = false;
            try { MoveBatch.Sweep(deletingList, 100, sl => MoveBatch.Alive(true, deletedFlag.Contains(sl)), _ => { deletingFlushes++; throw new NullReferenceException("GetComponent on a deleted entity"); }, removedSlots, (_, __) => errors++); }
            catch { sweepThrew = true; }
            Check(!sweepThrew && deletingFlushes == 0 && errors == errorsBefore && removedSlots.Count == 1 && removedSlots[0] == deleting && deletingList.Count == 0 && !deleting.Pending,
                "a slot whose entity is flagged deleted (Unity object still alive) is dropped without a flush or an error");
            Check(MoveBatch.Alive(true, false) && !MoveBatch.Alive(false, false) && !MoveBatch.Alive(true, true), "alive: Unity object exists and entity not deleted");
            var trackerSrc = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourceDir()), "src", "CharacterTracker.cs"));
            var moveAt = trackerSrc.IndexOf("internal void OnMove(", StringComparison.Ordinal);
            Check(moveAt >= 0 && trackerSrc.IndexOf("entity.Deleted", moveAt, StringComparison.Ordinal) < trackerSrc.IndexOf("GetComponent<Character>", moveAt, StringComparison.Ordinal),
                "OnMove checks the deleted flag before GetComponent");
        }

        // 0.3.0.6 micro-benchmark: managed part of the MoveAlongPath postfix, 1,000 fake walkers, 1,000 ticks each
        // (0.05 s at 2.5 m/s: a new tile every 8 ticks). Old: 5 dictionary lookups and grid adds per call. New: 1
        // lookup and tile batching. Unity's transform reads are not in it (they cannot run outside the game).
        {
            const int walkers = 1000, ticks = 1000;
            var keys = Enumerable.Range(0, walkers).Select(_ => new object()).ToArray();
            void Run(string label, bool batch)
            {
                var g = new HeatGrid(256, 256); var live = new LiveGrid(256, 256);
                var d1 = new Dictionary<object, int>(); var d2 = new Dictionary<object, int>(); var d3 = new Dictionary<object, int>();
                var d4 = new Dictionary<object, int>(); var d5 = new Dictionary<object, MoveSlot>();
                foreach (var k in keys) { d1[k] = 1; d2[k] = 1; d3[k] = 1; d4[k] = 1; d5[k] = new MoveSlot(); }
                Action<MoveSlot> fl = sl => { g.AddMove(sl.Index, sl.Kind, sl.Seconds, sl.Metres, sl.Group); live.AddMove(sl.Index, sl.Kind, sl.Seconds, sl.Metres); g.AddFlow(sl.Index, sl.Dx, sl.Dz); };
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var sink = 0;
                for (var tick = 0; tick < ticks; tick++)
                    for (var w = 0; w < walkers; w++)
                    {
                        var k = keys[w];
                        var px = (w % 200) + tick * 0.125f; var index = (w / 200) * 256 + ((int)px & 255);
                        if (batch)
                        {
                            MoveBatch.Add(d5[k], index, MoveKind.Walk, 1, 0.05f, 0.125f, 0.125f, 0f, 0, fl);
                        }
                        else
                        {
                            sink += d1[k] + d2[k] + d3[k] + d4[k] + d5[k].Group;
                            g.AddMove(index, MoveKind.Walk, 0.05f, 0.125f, 1); live.AddMove(index, MoveKind.Walk, 0.05f, 0.125f); g.AddFlow(index, 0.125f, 0f);
                            g.SetHeight(index, 0);
                        }
                    }
                sw.Stop();
                Console.WriteLine($"bench {label}: {sw.Elapsed.TotalMilliseconds * 1e6 / (walkers * ticks):0.0} ns per call ({walkers} walkers x {ticks} ticks){(sink < 0 ? "!" : "")}");
            }
            Run("warm-up", false); Run("warm-up", true);
            Run("old per-call adds", false); Run("new tile batching", true);
            Run("old per-call adds", false); Run("new tile batching", true);
        }

        // 0.3.1.0: one switch per measure; a measure works only while it and every measure it needs are on.
        {
            var all = Enum.GetValues(typeof(Measure)).Cast<Measure>().ToList();
            HeatSettings.Set(true, 0, 60, measures: all.Select(_ => true).ToArray());
            Check(all.Count == HeatSettings.MeasureCount && all.All(HeatSettings.On), "switches: every measure, all on by default");
            var needsRecord = new[] { Measure.Live, Measure.Rides, Measure.Slow, Measure.Roads, Measure.Tasks, Measure.Tracking, Measure.NeedTrips, Measure.CityTips };
            HeatSettings.SetMeasure(Measure.Record, false);
            Check(needsRecord.All(m => !HeatSettings.On(m) && HeatSettings.IsSet(m)), "switches: Record off turns every recording measure off but keeps their own switch");
            Check(HeatSettings.On(Measure.Coverage) && HeatSettings.On(Measure.Walking), "switches: coverage and walking distance do not need recording");
            Check(!HeatSettings.CanChange(Measure.Live) && !HeatSettings.CanChange(Measure.Tracking) && HeatSettings.CanChange(Measure.Record) && HeatSettings.CanChange(Measure.Coverage),
                "switches: children of an off measure are greyed out");
            HeatSettings.SetMeasure(Measure.Record, true);
            Check(all.All(HeatSettings.On), "switches: Record back on restores every child as set");
            HeatSettings.SetMeasure(Measure.Tracking, false);
            Check(!HeatSettings.On(Measure.NeedTrips) && !HeatSettings.On(Measure.CityTips) && HeatSettings.On(Measure.Tasks)
                && !HeatSettings.CanChange(Measure.NeedTrips) && !HeatSettings.CanChange(Measure.CityTips), "switches: Tracking off turns need trips and city tips off");
            HeatSettings.SetMeasure(Measure.Tracking, true);
            HeatSettings.SetMeasure(Measure.NeedTrips, false);
            Check(HeatSettings.On(Measure.Tracking) && !HeatSettings.On(Measure.CityTips) && HeatSettings.CanChange(Measure.NeedTrips) && !HeatSettings.CanChange(Measure.CityTips),
                "switches: Need trips off turns only city tips off");
            HeatSettings.SetMeasure(Measure.NeedTrips, true);
            Check(HeatSettings.ParentOf(Measure.CityTips) == Measure.NeedTrips && HeatSettings.ParentOf(Measure.NeedTrips) == Measure.Tracking
                && HeatSettings.ParentOf(Measure.Live) == Measure.Record && HeatSettings.ParentOf(Measure.Walking) == null, "switches: parents as designed");
            var copy = HeatSettings.Measures(); copy[1] = false;
            Check(HeatSettings.On(Measure.Live), "switches: Measures() is a copy");
            HeatSettings.Set(true, 0, 60, measures: copy);
            Check(!HeatSettings.On(Measure.Live) && HeatSettings.On(Measure.Rides), "switches: Set applies the Mod Settings values");
            int switchChanged = 0, switchToggled = 0;
            Action onSwitch = () => switchChanged++, onSwitchToggle = () => switchToggled++;
            HeatSettings.Changed += onSwitch; HeatSettings.PanelToggled += onSwitchToggle;
            HeatSettings.SetMeasure(Measure.Live, false);
            HeatSettings.SetMeasure(Measure.Live, true);
            HeatSettings.Changed -= onSwitch; HeatSettings.PanelToggled -= onSwitchToggle;
            Check(switchChanged == 1 && switchToggled == 1, "switches: a panel switch tells listeners once per real change");

            // Modes and maps follow their measure.
            Check(all.All(HeatSettings.On) && Enum.GetValues(typeof(HeatMode)).Cast<HeatMode>().All(HeatView.ModeOn), "modes: all on with every switch on");
            HeatSettings.SetMeasure(Measure.Rides, false); HeatSettings.SetMeasure(Measure.Tasks, false);
            HeatSettings.SetMeasure(Measure.Roads, false); HeatSettings.SetMeasure(Measure.Slow, false);
            Check(!HeatView.ModeOn(HeatMode.Zipline) && !HeatView.ModeOn(HeatMode.ZiplineImpact) && !HeatView.ModeOn(HeatMode.ByTask)
                && !HeatView.ModeOn(HeatMode.RoadSpots) && !HeatView.ModeOn(HeatMode.Bottlenecks)
                && HeatView.ModeOn(HeatMode.Traffic) && HeatView.ModeOn(HeatMode.Walking) && HeatView.ModeOn(HeatMode.Coverage), "modes: each off switch removes only its own modes");
            HeatSettings.SetMeasure(Measure.Coverage, false);
            Check(HeatView.ModeOn(HeatMode.Coverage), "modes: coverage box stays while walking distance is on");
            HeatSettings.SetMeasure(Measure.Walking, false);
            Check(!HeatView.ModeOn(HeatMode.Coverage), "modes: coverage box goes with both coverage and walking distance off");
            HeatSettings.SetMeasure(Measure.Record, false);
            Check(!HeatView.ModeOn(HeatMode.Traffic) && !HeatView.ModeOn(HeatMode.Walking), "modes: Record off removes the traffic and walking maps");
            HeatSettings.Set(true, 0, 60, measures: all.Select(_ => true).ToArray());

            // Hook state matches the switches: ride hooks with Rides, the walk hook with Record.
            int walkOn = 0, walkOff = 0, rideOn = 0, rideOff = 0;
            var walk = new PatchSwitch(() => walkOn++, () => walkOff++);
            var rides = new PatchSwitch(() => rideOn++, () => rideOff++);
            HookPlan.Apply(walk, rides);
            Check(walk.On && rides.On && walkOn == 1 && rideOn == 1, "hooks: both patched with every switch on");
            HeatSettings.SetMeasure(Measure.Rides, false); HookPlan.Apply(walk, rides);
            Check(walk.On && !rides.On && rideOff == 1 && walkOff == 0, "hooks: Rides off unpatches only the ride hooks");
            HeatSettings.SetMeasure(Measure.Rides, true); HookPlan.Apply(walk, rides);
            HeatSettings.SetMeasure(Measure.Record, false); HookPlan.Apply(walk, rides);
            Check(!walk.On && !rides.On && walkOff == 1 && rideOff == 2, "hooks: Record off unpatches every hook");
            HeatSettings.SetMeasure(Measure.Rides, false); HookPlan.Apply(walk, rides);
            HeatSettings.SetMeasure(Measure.Record, true); HookPlan.Apply(walk, rides);
            Check(walk.On && !rides.On && walkOn == 2 && rideOn == 2, "hooks: Record back on with Rides off patches only the walk hook");
            HeatSettings.SetMeasure(Measure.Rides, true); HookPlan.Apply(walk, rides); HookPlan.Apply(walk, rides);
            Check(walk.On && rides.On && walkOn == 2 && rideOn == 3, "hooks: each hook set patches once per real change");

            // Tasks off and on: kind totals stay whole, the task layers miss only the off time.
            var tasksGrid = new HeatGrid(4, 4);
            void Flush(int tile, float s) => tasksGrid.AddMove(tile, MoveKind.Walk, s, s, HeatSettings.On(Measure.Tasks) ? TaskGroups.Work : -1);
            Flush(1, 2f);
            HeatSettings.SetMeasure(Measure.Tasks, false); Flush(1, 3f);
            HeatSettings.SetMeasure(Measure.Tasks, true); Flush(1, 5f);
            Check(Math.Abs(tasksGrid.Get(HeatGrid.WalkSeconds, 1) - 10f) < 1e-4 && Math.Abs(tasksGrid.Get(HeatGrid.WalkMetres, 1) - 10f) < 1e-4
                && Math.Abs(tasksGrid.Get(HeatGrid.FirstGroup + TaskGroups.Work, 1) - 7f) < 1e-4, "tasks off and on: walk totals whole, task layer misses only the off time");
            Check(Enumerable.Range(0, TaskGroups.Count).All(g => g == TaskGroups.Work || tasksGrid.Get(HeatGrid.FirstGroup + g, 1) == 0f), "tasks off: no other group layer is touched");

            // Every measure has its words in both languages, and each switch is wired into the mod's code.
            var mLocDir = Path.Combine(Path.GetDirectoryName(SourceDir()), "mod", "Localizations");
            foreach (var lang in new[] { "enUS", "esES" })
            {
                var keys = new HashSet<string>(File.ReadAllLines(Path.Combine(mLocDir, lang + ".csv")).Select(l => l.Split(',')[0]));
                var lost = all.SelectMany(m => new[] { "CityHeatMap.Measure." + m, "CityHeatMap.Measure." + m + "Tooltip" })
                    .Concat(new[] { "CityHeatMap.Tracking.Off", "CityHeatMap.City.Off" }).Where(k => !keys.Contains(k)).ToList();
                Check(lost.Count == 0, $"{lang}: every measure switch has a label and tooltip" + (lost.Count > 0 ? ": missing " + string.Join(" ", lost) : ""));
            }
            var code = string.Join("\n", Directory.GetFiles(Path.Combine(Path.GetDirectoryName(SourceDir()), "src"), "*.cs").Where(f => !f.EndsWith("HeatSettings.cs")).Select(File.ReadAllText));
            var unwired = all.Where(m => m != Measure.Record && !code.Contains("Measure." + m + ")")).ToList();
            Check(unwired.Count == 0, "every measure switch gates code outside the settings" + (unwired.Count > 0 ? ": " + string.Join(" ", unwired) : ""));
            var page = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourceDir()), "optional", "ModSettingsIntegration.cs"));
            var order = "{ RecordMovement, " + string.Join(", ", all.Skip(1)) + " }";
            Check(page.Contains("Switches => new[] " + order), "Mod Settings switches are in Measure order");
            HeatSettings.Set(true, 0, 60, measures: all.Select(_ => true).ToArray());
        }

        // 0.3.2.0: the "Use background thread" switch. Every job gives exactly the main-thread result.
        {
            var allOn = Enum.GetValues(typeof(Measure)).Cast<Measure>().Select(_ => true).ToArray();
            HeatSettings.Set(true, 0, 60, measures: allOn);
            Check(HeatSettings.MeasureCount == 14 && HeatSettings.Switches.Length == 14 && HeatSettings.Switches[11] == Measure.Background
                && HeatSettings.On(Measure.Background) && HeatSettings.ParentOf(Measure.Background) == null, "background: 12th switch, on by default, needs nothing");

            HeatGrid Seeded(int seed, int w, int h)
            {
                var g = new HeatGrid(w, h);
                var rnd = new Random(seed);
                for (var k = 0; k < 4000; k++)
                {
                    var i = rnd.Next(w * h);
                    g.AddMove(i, (MoveKind)rnd.Next(3), (float)rnd.NextDouble() * 5f, (float)rnd.NextDouble() * 9f, rnd.Next(-1, TaskGroups.Count));
                    g.AddFlow(i, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f);
                    g.SetHeight(i, rnd.Next(1, 20));
                }
                return g;
            }
            bool SameGrid(HeatGrid a, HeatGrid b)
            {
                for (var i = 0; i < a.Width * a.Height; i++)
                {
                    for (var l = 0; l < HeatGrid.LayerCount; l++) if (a.Get(l, i) != b.Get(l, i)) return false;
                    if (a.FlowXAt(i) != b.FlowXAt(i) || a.FlowYAt(i) != b.FlowYAt(i) || a.AxisCAt(i) != b.AxisCAt(i) || a.AxisSAt(i) != b.AxisSAt(i)) return false;
                }
                for (var l = 0; l < HeatGrid.LayerCount; l++) if (a.Max(l) != b.Max(l)) return false;
                return a.MaxTotal == b.MaxTotal;
            }
            void AddSame(HeatGrid a, HeatGrid b, int seed, int count)
            {
                var rnd = new Random(seed);
                for (var k = 0; k < count; k++)
                {
                    int i = rnd.Next(a.Width * a.Height), kind = rnd.Next(3), group = rnd.Next(-1, TaskGroups.Count);
                    float s = (float)rnd.NextDouble() * 3f, m = (float)rnd.NextDouble() * 7f, dx = (float)rnd.NextDouble(), dy = -(float)rnd.NextDouble();
                    a.AddMove(i, (MoveKind)kind, s, m, group); b.AddMove(i, (MoveKind)kind, s, m, group);
                    a.AddFlow(i, dx, dy); b.AddFlow(i, dx, dy);
                }
            }
            foreach (var (adds, label) in new[] { (0, "no adds"), (500, "adds during the pass"), (BackgroundDecay.JournalCapacity + 10, "journal overflow") })
            {
                var main = Seeded(7, 64, 48);
                var worker = Seeded(7, 64, 48);
                main.Scale(0.8f);
                Check(worker.StartDecay(0.8f), "decay " + label + ": started");
                var busy = worker.Decaying;
                AddSame(main, worker, 11, adds);
                worker.WaitDecay(); worker.PollDecay();
                Check(!worker.Decaying && SameGrid(main, worker), $"decay {label}: worker result equals the main-thread pass bit for bit" + (busy ? "" : " (ran inline)"));
            }
            {
                var main = Seeded(9, 32, 32); var worker = Seeded(9, 32, 32);
                worker.StartDecay(0.5f);
                Check(!worker.StartDecay(0.5f), "decay: a second pass is refused while one runs (skip, never queue)");
                worker.WaitDecay(); worker.PollDecay();
                main.Scale(0.5f);
                Check(SameGrid(main, worker), "decay: the refused pass changed nothing");
                var cancel = Seeded(9, 32, 32);
                cancel.StartDecay(0.5f); cancel.Clear(); cancel.WaitDecay(); cancel.PollDecay();
                Check(Enumerable.Range(0, 32 * 32).All(i => cancel.Get(HeatGrid.WalkSeconds, i) == 0f), "decay: a pass running at Clear is dropped");
                var bounded = Seeded(9, 32, 32); var boundedMain = Seeded(9, 32, 32);
                bounded.StartDecay(0.5f); bounded.CompleteDecay(100); boundedMain.Scale(0.5f);
                Check(!bounded.Decaying && SameGrid(boundedMain, bounded), "decay: unload completes the pass (waits at most 100 ms, else finishes on main)");
            }
            {
                var lm = new LiveGrid(40, 30); var lw = new LiveGrid(40, 30);
                var rnd = new Random(3);
                for (var k = 0; k < 3000; k++) { int i = rnd.Next(1200), kind = rnd.Next(3); float s = (float)rnd.NextDouble() * 4, m = (float)rnd.NextDouble() * 6; lm.AddMove(i, (MoveKind)kind, s, m); lw.AddMove(i, (MoveKind)kind, s, m); }
                lm.SetWalkSpeed(1.3f); lw.SetWalkSpeed(1.3f);
                lm.Decay(0.7f);
                lw.StartDecay(0.7f);
                for (var k = 0; k < 800; k++) { int i = rnd.Next(1200); lm.AddMove(i, MoveKind.Walk, 1.5f, 2f); lw.AddMove(i, MoveKind.Walk, 1.5f, 2f); }
                lw.WaitDecay(); lw.PollDecay();
                var same = true;
                for (var l = 0; l < 4; l++) { if (lm.Max(l) != lw.Max(l)) same = false; for (var i = 0; i < 1200; i++) if (lm.Value(l, i % 40, i / 40) != lw.Value(l, i % 40, i / 40)) same = false; }
                Check(same, "live decay: worker result with adds during the pass equals the main-thread pass");
            }

            // Map values, rings and arrows from a copy on the worker equal the main-thread scan of the real grid.
            {
                var bgGrid = Seeded(21, 80, 60);
                var views = new[] { HeatView.Default, new HeatView(HeatMode.Bottlenecks, HeatView.AllTasks), new HeatView(HeatMode.ZiplineImpact, HeatView.AllTasks), new HeatView(HeatMode.ByTask, HeatView.AllTasks), new HeatView(HeatMode.ByTask, 1), new HeatView(HeatMode.RoadSpots, HeatView.AllTasks) };
                foreach (var bgView in views)
                {
                    const float bgSpeed = 1.7f;
                    var layers = new List<int>(bgView.Layers()); layers.AddRange(new[] { HeatGrid.WalkMetres, HeatGrid.ZiplineMetres, HeatGrid.TubeMetres });
                    var copy = bgGrid.CopyTo(null, layers, true, true);
                    var expected = new MapValues(); expected.Copy(80, 60, i => bgView.Value(bgGrid, i, bgSpeed));
                    var job = new BackgroundJob<(float[] B, float Max, int[] Rings, List<FlowMark> Flows)>("test map");
                    var buffer = new float[80 * 60];
                    job.Start(() =>
                    {
                        var max = MapValues.Fill(buffer, i => bgView.Value(copy, i, bgSpeed));
                        return (buffer, max, MapValues.TopSpaced(buffer, 80, 8, 4, 64), BigMapModel.FlowMarks(copy, HeatHtml.FlowBlock, HeatHtml.FlowCount));
                    }, 1);
                    job.Wait();
                    Check(job.TryTake(out var r, out var stamp) && stamp == 1, $"map job {bgView.Mode}: result taken with its stamp");
                    var flowsMain = BigMapModel.FlowMarks(bgGrid, HeatHtml.FlowBlock, HeatHtml.FlowCount);
                    Check(r.Max == expected.Max && r.B.SequenceEqual(expected.Buffer), $"map job {bgView.Mode}: values and max equal the main-thread copy");
                    Check(r.Rings.SequenceEqual(MapValues.TopSpaced(expected.Buffer, 80, 8, 4, 64)), $"map job {bgView.Mode}: rings equal");
                    Check(r.Flows.Count == flowsMain.Count && r.Flows.Zip(flowsMain, (a, b) => a.X == b.X && a.Y == b.Y && a.Angle == b.Angle && a.Strength == b.Strength && a.TwoWay == b.TwoWay).All(x => x),
                        $"map job {bgView.Mode}: arrows equal");
                    Check(bgView.Max(copy, bgSpeed) == bgView.Max(bgGrid, bgSpeed) && bgView.TopSpots(copy, 8, 4, bgSpeed).Select(s => (s.X, s.Y, s.Value)).SequenceEqual(bgView.TopSpots(bgGrid, 8, 4, bgSpeed).Select(s => (s.X, s.Y, s.Value))),
                        $"overlay {bgView.Mode}: max and spots from the copy equal the grid's");
                }
                // The painter reads only the installed buffer: the grid changing after Prepare changes nothing it reads.
                var mv = new MapValues();
                var spare = mv.Spare(80 * 60);
                var mx = MapValues.Fill(spare, i => bgGrid.Get(HeatGrid.WalkSeconds, i));
                mv.Install(80, 60, spare, mx);
                var before = Enumerable.Range(0, 80 * 60).Select(i => mv.At(i % 80, i / 80)).ToArray();
                for (var i = 0; i < 80 * 60; i++) bgGrid.AddMove(i, MoveKind.Walk, 100f, 1f, -1);
                Check(Enumerable.Range(0, 80 * 60).All(i => mv.At(i % 80, i / 80) == before[i]) && !ReferenceEquals(mv.Spare(80 * 60), mv.Buffer),
                    "map values: Value reads only the snapshot buffer, never the live grid; the spare is another array");
                var link = File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourceDir()), "src", "BetterMapsLink.cs"));
                Check(link.Contains("AnyThread = true") && link.Contains("at => values.At(at.x, at.y)"), "Better Maps maps run on any thread and their Value reads only the snapshot");
                Check(link.Contains("foreach (var m in HeatSettings.Switches)") && link.Contains("Maps.AddSetting(MapGroup, T(\"Gear.\" + measure)")
                    && link.Contains("() => HeatSettings.CanChange(measure))") && link.Contains("internal const string MapGroup = \"Better Heat Map\";"),
                    "Better Maps gear part: one setting per switch, group Better Heat Map, enabled follows the parent switch");
            }

            // Gear texts: one per switch, both languages, at most 18 characters.
            var gLocDir = Path.Combine(Path.GetDirectoryName(SourceDir()), "mod", "Localizations");
            foreach (var lang in new[] { "enUS", "esES" })
            {
                // Quote-aware: exactly ID,Text,Comment; a text with a comma must be quoted.
                var csvRow = new System.Text.RegularExpressions.Regex("^([^,\"]+),(\"(?:[^\"]|\"\")*\"|[^,\"]*),([^,\"]*|\"(?:[^\"]|\"\")*\")$");
                var allLines = File.ReadAllLines(Path.Combine(gLocDir, lang + ".csv"));
                var badRows = allLines.Skip(1).Where(l => l.Length > 0 && !csvRow.IsMatch(l)).ToList();
                Check(badRows.Count == 0, $"{lang}: every row has exactly 3 columns (commas quoted)" + (badRows.Count > 0 ? ": " + badRows[0] : ""));
                var rows = allLines.Select(l => csvRow.Match(l)).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('"').Replace("\"\"", "\""));
                var bad = HeatSettings.Switches.Where(m => !rows.TryGetValue("CityHeatMap.Gear." + m, out var t) || t.Length == 0 || t.Length > 18).ToList();
                Check(bad.Count == 0, $"{lang}: every gear switch text exists and fits 18 characters" + (bad.Count > 0 ? ": " + string.Join(" ", bad) : ""));
            }

            // City aggregates from cloned logs on the worker equal those from the live logs on the main thread.
            {
                var rows = new List<CityRow>();
                var rnd = new Random(5);
                for (var ci = 0; ci < 40; ci++)
                {
                    var log = new CharacterLog(200 + ci, "B" + ci);
                    for (var t = 0; t < 6; t++)
                    {
                        float hour = t * 3f;
                        log.Exit(t % 2 == 0 ? Place.Home : Place.Work, hour, ci, 0);
                        log.AddMove(TaskGroups.Work, (float)rnd.NextDouble() * 2 + 0.1f, (float)rnd.NextDouble() * 300 + 5, false, 1 + t / 2);
                        log.Enter(t % 3 == 2 ? Place.Other : t % 2 == 0 ? Place.Work : Place.Home, hour + (float)rnd.NextDouble(), ci + 1, 2);
                        if (t % 3 == 2) log.TagLastNeedTrip((NeedCategory)rnd.Next(1, 4));
                    }
                    log.Budget.Sample(BudgetPart.Idle, (float)rnd.NextDouble() * 10, new bool[TimeBudget.MaxNeeds]);
                    log.Budget.Sample(BudgetPart.Travelling, (float)rnd.NextDouble() * 5, new bool[TimeBudget.MaxNeeds]);
                    var needs = new[] { new NeedInfo { Id = "Hunger", Name = "Hunger", DailyDelta = -1.5f, Maximum = 1, HoursWarningThreshold = 6 } };
                    rows.Add(new CityRow { District = "D" + ci % 3, Home = ci / 4, HasHomeTile = true, HomeX = ci / 4, HomeY = 1, HasWorkTile = true, WorkX = 5, WorkY = 5, Log = log, Needs = needs });
                }
                var mainResult = CityModel.Compute(rows, 10, 0.3f, 60f, 0.25f);
                var cloned = rows.Select(r => { r.Log = r.Log.Clone(); return r; }).ToList();
                var cityJob = new BackgroundJob<CityResult>("test city");
                cityJob.Start(() => CityModel.Compute(cloned, 10, 0.3f, 60f, 0.25f), 3);
                cityJob.Wait();
                Check(cityJob.TryTake(out var w, out _), "city job: result taken");
                string Dump(CityResult r) => string.Join("|", new[]
                {
                    r.Rows + "," + r.Idle,
                    string.Join(";", r.Worst.Select(x => $"{x.Row}:{x.Hours}:{x.Metres}")),
                    string.Join(";", r.Districts.Select(d => $"{d.Name}:{d.Count}:{d.IdleCount}:{d.CommuteHours}:{d.CommuteMetres}:{d.TravelPerDay}:{d.IdlePerDay}:{string.Join(",", d.Top)}")),
                    string.Join(";", r.Homes.Select(h => $"{h.Home}:{h.Residents}:{h.Food}:{h.Water}:{h.Leisure}")),
                    string.Join(";", r.FarFood.Concat(r.FarWater).Select(h => h.Home)),
                    string.Join(";", r.Top), string.Join(";", r.Commutes),
                });
                Check(Dump(mainResult) == Dump(w), "city job: worst commutes, districts, far homes, tips and home dots equal the main-thread result");
                Check(mainResult.Worst.Count == CityModel.WorstCount && mainResult.Districts.Count == 3 && mainResult.Commutes.Count > 0, "city job: the fixed seed fills every list");
                var original = rows[0].Log; var copyLog = original.Clone();
                original.Exit(Place.Home, 30, 0, 0); original.AddMove(TaskGroups.Work, 1, 10, false, 9); original.Enter(Place.Work, 31, 1, 1);
                Check(copyLog.Trips().Count != original.Trips().Count || copyLog.TotalMetres != original.TotalMetres, "CharacterLog.Clone: the copy does not see later trips");
            }

            // Stale results, errors and unload.
            {
                var job = new BackgroundJob<int>("test stale");
                job.Start(() => { System.Threading.Thread.Sleep(30); return 5; }, 1);
                Background.NewGeneration();
                job.Wait();
                Check(!job.TryTake(out _, out _), "jobs: a result started before a reset or unload is dropped");
                var failJob = new BackgroundJob<int>("test failJob");
                var logged = new List<string>(); var oldSink = Log.Sink; Log.Sink = logged.Add;
                failJob.Start(() => throw new InvalidOperationException("boom"), 1);
                failJob.Wait();
                Check(!failJob.TryTake(out _, out _) && failJob.Failed && logged.Count == 1, "jobs: a worker exception is logged once and drops the result");
                var ranOn = -1;
                failJob.Start(() => { ranOn = System.Threading.Thread.CurrentThread.ManagedThreadId; return 9; }, 2);
                Check(ranOn == System.Threading.Thread.CurrentThread.ManagedThreadId && failJob.TryTake(out var nine, out _) && nine == 9 && logged.Count == 1,
                    "jobs: after an error that kind runs on the main thread");
                Log.Sink = oldSink;
                HeatSettings.SetMeasure(Measure.Background, false);
                var inline = new BackgroundJob<int>("test off"); var inlineThread = -1;
                inline.Start(() => { inlineThread = System.Threading.Thread.CurrentThread.ManagedThreadId; return 1; }, 1);
                Check(inlineThread == System.Threading.Thread.CurrentThread.ManagedThreadId && inline.TryTake(out _, out _), "jobs: switch off runs the job on the main thread");
                HeatSettings.SetMeasure(Measure.Background, true);
                var gate = new System.Threading.ManualResetEventSlim(false);
                var slow = new BackgroundJob<int>("test unload");
                slow.Start(() => { gate.Wait(); return 1; }, 1);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var still = Background.Shutdown(100);
                watch.Stop();
                gate.Set(); slow.Wait();
                Check(still == 1 && watch.ElapsedMilliseconds < 400 && !slow.TryTake(out _, out _), $"jobs: unload waits at most 100 ms ({watch.ElapsedMilliseconds} ms) and drops the late result");
                Check(Background.TimingReport().Contains("test unload"), "timing report lists each job");
            }

            // The hook path allocates nothing while a decay pass runs (adds go to the preallocated journal).
            {
                var hookGrid = Seeded(4, 64, 64);
                hookGrid.AddMove(1, MoveKind.Walk, 1f, 1f, 0);
                var gate = new System.Threading.ManualResetEventSlim(false);
                hookGrid.StartDecay(0.9f);
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var k = 0; k < 1000; k++) { hookGrid.AddMove(k % 4096, MoveKind.Walk, 0.5f, 0.5f, k % TaskGroups.Count); hookGrid.AddFlow(k % 4096, 0.1f, 0.2f); }
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                hookGrid.WaitDecay(); hookGrid.PollDecay();
                Check(allocated == 0, $"hook path: no allocation while the decay pass runs ({allocated} bytes)");
            }
            // 0.3.3.0: "Check background thread": every 30th worker run is also computed on the main thread and compared.
            {
                Check(HeatSettings.Switches[12] == Measure.BackgroundCheck && HeatSettings.ParentOf(Measure.BackgroundCheck) == Measure.Background
                    && HeatSettings.On(Measure.BackgroundCheck), "shadow: 13th switch, on by default, needs the background thread");
                Check(HeatSettings.Switches[13] == Measure.ReuseCopy && HeatSettings.ParentOf(Measure.ReuseCopy) == null && HeatSettings.On(Measure.ReuseCopy),
                    "reuse copy: 14th switch, on by default, needs nothing");
                Background.ResetShadow();
                var job = new BackgroundJob<int>("test shadow");
                var due = new List<int>();
                for (var run = 1; run <= 60; run++)
                {
                    job.Start(() => 1, run); job.Wait();
                    if (job.TryTake(out _, out _) && job.ShadowDue) due.Add(run);
                }
                Check(due.SequenceEqual(new[] { 30, 60 }), "shadow: runs 30 and 60 of 60 are checked (" + string.Join(",", due) + ")");
                HeatSettings.SetMeasure(Measure.BackgroundCheck, false);
                var offDue = 0;
                for (var run = 1; run <= 30; run++) { job.Start(() => 1, run); job.Wait(); if (job.TryTake(out _, out _) && job.ShadowDue) offDue++; }
                Check(offDue == 0, "shadow: switch off checks nothing");
                HeatSettings.SetMeasure(Measure.BackgroundCheck, true);
                int predicted = 0, matched = 0;
                for (var run = 0; run < 30; run++)
                {
                    var next = job.ShadowNext;
                    job.Start(() => 1, run); job.Wait(); job.TryTake(out _, out _);
                    if (next) predicted++;
                    if (next == job.ShadowDue) matched++;
                }
                Check(predicted == 1 && matched == 30, $"shadow: ShadowNext says which Start is checked ({predicted} predicted, {matched} of 30 matched)");

                var logged = new List<string>(); var oldSink = Log.Sink; Log.Sink = logged.Add;
                Check(Background.Shadow("test shadow", null) && Background.ShadowChecks == 1 && Background.ShadowMismatches == 0, "shadow: a match is counted");
                Check(!Background.Shadow("test shadow", "cell 3: 1 vs 2") && Background.ShadowMismatches == 1 && !Background.Enabled && HeatSettings.On(Measure.Background),
                    "shadow: a mismatch turns the background thread off for the session; the switch stays as set");
                Log.Sink = oldSink;
                Check(logged.Count == 1 && logged[0] == "[CityHeatMap] WARNING background shadow mismatch in test shadow: cell 3: 1 vs 2",
                    "shadow: the mismatch line: " + (logged.Count > 0 ? logged[0] : "none"));
                var ranOn = -1;
                job.Start(() => { ranOn = System.Threading.Thread.CurrentThread.ManagedThreadId; return 2; }, 1);
                Check(ranOn == System.Threading.Thread.CurrentThread.ManagedThreadId && job.TryTake(out var two, out _) && two == 2 && !job.ShadowDue && !job.ShadowNext,
                    "shadow: after a mismatch every job runs on the main thread");
                Check(Background.ShadowReport() == "Background shadow checks: 2, mismatches 1", "shadow: unload line: " + Background.ShadowReport());
                Background.ClearShadowCounts();
                Check(Background.ShadowChecks == 0 && Background.ShadowMismatches == 0 && !Background.Enabled, "shadow: unload clears the counts, not the session's mismatch");
                Background.ResetShadow();
                Check(Background.Enabled, "shadow: test reset");

                var front = new[] { new[] { 1f, 2f, 3f }, new[] { 4f } };
                var back = new[] { new[] { 0.5f, 1f, 1.5f }, new[] { 2f } };
                Check(BackgroundDecay.ScaledDiff(front, back, 0.5f) == null, "decay shadow: equal arrays match");
                back[0][2] = 1.25f;
                var diff = BackgroundDecay.ScaledDiff(front, back, 0.5f);
                Check(diff != null && diff.Contains("array 0 cell 2"), "decay shadow: a changed cell is named: " + diff);

                var main = Seeded(21, 48, 40); var worker = Seeded(21, 48, 40);
                for (var pass = 0; pass < Background.ShadowEvery; pass++)
                {
                    main.Scale(0.97f);
                    Check(worker.StartDecay(0.97f), "decay shadow: pass started");
                    AddSame(main, worker, 100 + pass, 50);
                    worker.WaitDecay(); worker.PollDecay();
                }
                Check(SameGrid(main, worker) && Background.ShadowChecks == 1 && Background.ShadowMismatches == 0 && Background.Enabled,
                    $"decay shadow: 30 passes with adds, one checked, no mismatch, same result ({Background.ShadowChecks} checks, {Background.ShadowMismatches} mismatches)");

                var fa = new[] { 1f, 2f, 3f }; var fb = (float[])fa.Clone();
                var flowsA = new List<FlowMark> { new FlowMark { X = 1, Y = 2, Angle = 0.5f, Strength = 3, TwoWay = true } };
                var flowsB = new List<FlowMark>(flowsA);
                Check(MapValues.FrameDiff(fa, 3f, new[] { 2 }, flowsA, fb, 3f, new[] { 2 }, flowsB) == null, "map shadow: equal frames match");
                fb[1] = 2.5f;
                Check((MapValues.FrameDiff(fa, 3f, new[] { 2 }, flowsA, fb, 3f, new[] { 2 }, flowsB) ?? "").Contains("cell 1"), "map shadow: a changed value is named");
                fb[1] = 2f;
                Check(MapValues.FrameDiff(fa, 3f, new[] { 2 }, flowsA, fb, 4f, new[] { 2 }, flowsB) != null, "map shadow: a changed maximum is a mismatch");
                Check(MapValues.FrameDiff(fa, 3f, new[] { 2 }, flowsA, fb, 3f, new[] { 1 }, flowsB) != null, "map shadow: changed rings are a mismatch");
                flowsB[0] = new FlowMark { X = 1, Y = 2, Angle = 0.5f, Strength = 3, TwoWay = false };
                Check(MapValues.FrameDiff(fa, 3f, new[] { 2 }, flowsA, fb, 3f, new[] { 2 }, flowsB) != null, "map shadow: changed flow marks are a mismatch");

                var shMapSource = Seeded(5, 40, 30);
                var mapCopy = shMapSource.CopyTo(null, new[] { HeatGrid.WalkSeconds }, false, false);
                var mainBuf = new float[40 * 30];
                var mainMax = MapValues.Fill(mainBuf, i => mapCopy.Get(HeatGrid.WalkSeconds, i));
                var workBuf = new float[40 * 30]; var workMax = 0f;
                var mapJob = new BackgroundJob<float[]>("test map shadow");
                mapJob.Start(() => { workMax = MapValues.Fill(workBuf, i => mapCopy.Get(HeatGrid.WalkSeconds, i)); return workBuf; }, 1);
                mapJob.Wait();
                Check(mapJob.TryTake(out var gotBuf, out _) && mainMax > 0
                    && MapValues.FrameDiff(gotBuf, workMax, Array.Empty<int>(), new List<FlowMark>(), mainBuf, mainMax, Array.Empty<int>(), new List<FlowMark>()) == null,
                    "map shadow: worker and main-thread map values from one copy match");
                Background.ResetShadow();
            }

            // 0.3.3.0: "Reuse unchanged map copy": a copy kept at an unchanged version holds exactly what a full copy holds.
            {
                var vg = new HeatGrid(4, 4); var vv0 = vg.Version;
                vg.SetRoad(1, false); vg.SetHeight(1, -1);
                Check(vg.Version == vv0, "versions: setting a road or height to its current value keeps the version");
                vg.SetRoad(1, true); var vv1 = vg.Version; vg.SetHeight(1, 3); var vv2 = vg.Version; vg.AddFlow(1, 1f, 0f);
                Check(vv1 == vv0 + 1 && vv2 == vv1 + 1 && vg.Version == vv2 + 1, "versions: a changed road, height or flow moves the version");

                bool SameCopy(HeatGrid a, HeatGrid b, List<int> layers, bool roads, bool flow)
                {
                    for (var c = 0; c < a.Width * a.Height; c++)
                    {
                        foreach (var l in layers) if (a.Get(l, c) != b.Get(l, c)) return false;
                        if (a.HeightAt(c) != b.HeightAt(c)) return false;
                        if (roads && a.IsRoad(c) != b.IsRoad(c)) return false;
                        if (flow && (a.FlowXAt(c) != b.FlowXAt(c) || a.FlowYAt(c) != b.FlowYAt(c) || a.AxisCAt(c) != b.AxisCAt(c) || a.AxisSAt(c) != b.AxisSAt(c))) return false;
                    }
                    for (var l = 0; l < HeatGrid.LayerCount; l++) if (a.Max(l) != b.Max(l)) return false;
                    return a.MaxTotal == b.MaxTotal && a.Version == b.Version;
                }
                var src = Seeded(31, 36, 28);
                var configs = new[]
                {
                    (Layers: new List<int> { HeatGrid.WalkSeconds }, Roads: true, Flow: false),
                    (Layers: new List<int> { HeatGrid.WalkSeconds, HeatGrid.WalkMetres }, Roads: false, Flow: true),
                    (Layers: new List<int> { HeatGrid.TubeSeconds, HeatGrid.FirstGroup }, Roads: false, Flow: false),
                };
                HeatGrid reused = null;
                var rnd = new Random(77);
                var skippedBefore = HeatGrid.CopiesSkipped;
                var bad = -1;
                for (var step = 0; step < 600 && bad < 0; step++)
                {
                    var op = rnd.Next(12); var i = rnd.Next(36 * 28);
                    if (op == 0) src.AddMove(i, (MoveKind)rnd.Next(3), 1f, 2f, rnd.Next(-1, TaskGroups.Count));
                    else if (op == 1) src.AddFlow(i, 0.3f, -0.2f);
                    else if (op == 2) src.SetRoad(i, rnd.Next(2) == 0);
                    else if (op == 3) src.SetHeight(i, rnd.Next(1, 9));
                    else if (op == 4) src.Scale(0.9f);
                    else if (op == 5 && rnd.Next(10) == 0) src.Clear();
                    // Other ops change nothing, so the next copy may be kept.
                    var cfg = configs[rnd.Next(configs.Length)];
                    reused = src.CopyTo(reused, cfg.Layers, cfg.Roads, cfg.Flow, true);
                    var fresh = src.CopyTo(null, cfg.Layers, cfg.Roads, cfg.Flow);
                    if (!SameCopy(reused, fresh, cfg.Layers, cfg.Roads, cfg.Flow)) bad = step;
                }
                var skipped = HeatGrid.CopiesSkipped - skippedBefore;
                Check(bad < 0 && skipped > 50, $"reuse copy: 600 random steps, every kept copy equals a full copy ({skipped} copies skipped" + (bad >= 0 ? $", first difference at step {bad})" : ")"));

                var reLive = new LiveGrid(20, 16); LiveGrid liveReused = null;
                var lrnd = new Random(5);
                var liveBad = -1;
                skippedBefore = HeatGrid.CopiesSkipped;
                for (var step = 0; step < 300 && liveBad < 0; step++)
                {
                    var op = lrnd.Next(8);
                    if (op == 0) reLive.AddMove(lrnd.Next(320), (MoveKind)lrnd.Next(3), 1f, 1.5f);
                    else if (op == 1) reLive.SetWalkSpeed(1f + lrnd.Next(3) * 0.1f);
                    else if (op == 2 && lrnd.Next(10) == 0) reLive.Clear();
                    liveReused = reLive.CopyTo(liveReused, true);
                    var liveFresh = reLive.CopyTo(null);
                    for (var layer = 0; layer < 4 && liveBad < 0; layer++)
                    {
                        if (liveReused.Max(layer) != liveFresh.Max(layer)) liveBad = step;
                        for (var lc = 0; lc < 320 && liveBad < 0; lc++) if (liveReused.Value(layer, lc % 20, lc / 20) != liveFresh.Value(layer, lc % 20, lc / 20)) liveBad = step;
                    }
                }
                skipped = HeatGrid.CopiesSkipped - skippedBefore;
                Check(liveBad < 0 && skipped > 50, $"reuse copy: live grid, every kept copy equals a full copy ({skipped} skipped" + (liveBad >= 0 ? $", first difference at step {liveBad})" : ")"));
            }

            // 0.3.3.0: source checks for the parts that need the game.
            {
                string Src(string folder, string file) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourceDir()), folder, file));
                var city = Src("src", "CityWindow.cs");
                Check(city.Contains("chip.style.whiteSpace = WhiteSpace.Normal;") && city.Contains("chip.style.maxWidth = 448;") && city.Contains("chip.style.height = StyleKeyword.Auto;"),
                    "city window: worst-commute chips wrap inside a 448 px button");
                var service = Src("src", "HeatMapService.cs");
                Check(service.Contains("Log.Info(Background.ShadowReport());") && service.Contains("Background.ClearShadowCounts();"), "unload: logs the shadow checks, then clears the counts");
                var recorder = Src("src", "Recorder.cs");
                var stop = recorder.Substring(recorder.IndexOf("internal static void Stop()", StringComparison.Ordinal));
                stop = stop.Substring(0, stop.IndexOf("\n        }", StringComparison.Ordinal));
                Check(stop.Contains("ResetCounters();") && stop.Contains("HookTicks = HookCalls = 0;"), "recorder: Stop resets the counters");
                Check(Src("src", "BetterMapsLink.cs").Contains("_mapJob = null;") && Src("src", "CharacterTracker.cs").Contains("_cityJob = null;") && Src("src", "HeatOverlay.cs").Contains("_job = null;"),
                    "unload: the map, city and overlay jobs are dropped");
                var all = string.Join("\n", Directory.GetFiles(Path.Combine(Path.GetDirectoryName(SourceDir()), "src"), "*.cs").Select(File.ReadAllText));
                Check(!all.Contains("readonly BackgroundJob<MapFrame>") && !all.Contains("readonly BackgroundJob<CityResult>") && !all.Contains("readonly BackgroundJob<OverlayFrame>"), "unload: the map, city and overlay job fields are not readonly");
                Check(Src("src", "BetterMapsLink.cs").Contains("_mapJob.ShadowNext ? Make(new float[w * h]) : null") && Src("src", "BetterMapsLink.cs").Contains("MapValues.FrameDiff("),
                    "map values: a checked run makes its main-thread result from the same copies and compares it");
                var page = Src("optional", "ModSettingsIntegration.cs");
                Check(page.Contains("Switch(Measure.BackgroundCheck)") && page.Contains("Switch(Measure.ReuseCopy)") && page.Contains("Walking, Background, BackgroundCheck, ReuseCopy }"),
                    "Mod Settings: both new switches, in Measure order");
            }
            HeatSettings.Set(true, 0, 60, measures: allOn);
        }

        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }
}
