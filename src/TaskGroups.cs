using System;

namespace TimberbornCityHeatMap
{
    // Behaviour type name -> task group. Rules run in order and the first match wins, so a name that fits two
    // groups (for example "WorkplaceHaul...") lands in the earlier one. The game has no task-group field, so these
    // are name rules over Behavior subclasses (BehaviorManager._runningBehavior); unknown names go to "other".
    // The recorder calls Classify once per behaviour type and caches the result. Checked against the 48 Behavior
    // subclass names in game 1.1.2.9 (tests/HeatTests.cs lists the real names it relies on).
    public static class TaskGroups
    {
        public static readonly string[] Names = { "builders", "haulers", "harvest", "planting", "needs", "work", "idle", "other" };
        public static int Count => Names.Length;
        public const int Builders = 0, Haulers = 1, Harvest = 2, Planting = 3, Needs = 4, Work = 5, Idle = 6, Other = 7;

        private static readonly (int Group, string[] Words)[] Rules =
        {
            (0, new[] { "Build", "Construct", "Demolish", "Repair" }),
            (1, new[] { "Haul", "Carry", "Carrier", "Empty", "Supply", "Deliver", "Stock", "Distribut", "Obtain", "FillInput", "GoodStack", "Retriev" }),
            (2, new[] { "Harvest", "Yield", "Gather", "Lumber", "Cut", "Fish", "Scaveng", "FarmHouse" }),
            (3, new[] { "Plant", "Forest" }),
            (4, new[] { "Need", "Sleep", "Eat", "Drink", "Attraction", "Home", "Dwell", "Heal", "Contamin", "Shelter" }),
            (5, new[] { "Workplace", "Work", "Manufactory", "Produc" }),
            (6, new[] { "Wander", "Idle", "Wait", "Roam", "Unemploy" }),
        };

        public static int Classify(string behaviorTypeName)
        {
            if (string.IsNullOrEmpty(behaviorTypeName)) return Other;
            foreach (var (group, words) in Rules)
                foreach (var word in words)
                    if (behaviorTypeName.IndexOf(word, StringComparison.Ordinal) >= 0) return group;
            return Other;
        }
    }
}
