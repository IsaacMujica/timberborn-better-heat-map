using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TimberbornCityHeatMap
{
    public enum HeatMode { Traffic, Walking, Zipline, ByTask, RoadSpots, ZiplineImpact, Coverage, Bottlenecks }

    // A busy cell picked for the panel list.
    public struct HeatSpot
    {
        public int X, Y, Height;
        public float Value;
    }

    // What the map shows: a mode and, for ByTask, one task group (or all with AllTasks). Pure, so it is tested
    // without the game. The panel sets Current for the world overlay while it is open.
    public sealed class HeatView
    {
        public const int AllTasks = -1;
        public static readonly HeatView Default = new HeatView(HeatMode.Traffic, AllTasks);
        public static HeatView Current = Default;
        // City walking speed (m/s) for ZiplineImpact; set from the grid (HeatGrid.AverageWalkSpeed) by the game side.
        public static float WalkSpeed;

        // A mode works only while its measure is switched on (Coverage mode also hosts Walking distance).
        public static bool ModeOn(HeatMode mode)
        {
            switch (mode)
            {
                case HeatMode.Zipline: case HeatMode.ZiplineImpact: return HeatSettings.On(Measure.Rides);
                case HeatMode.ByTask: return HeatSettings.On(Measure.Tasks);
                case HeatMode.RoadSpots: return HeatSettings.On(Measure.Roads);
                case HeatMode.Bottlenecks: return HeatSettings.On(Measure.Slow);
                case HeatMode.Coverage: return HeatSettings.On(Measure.Coverage) || HeatSettings.On(Measure.Walking);
                default: return HeatSettings.On(Measure.Record);
            }
        }

        public HeatMode Mode { get; }
        public int Task { get; }

        public HeatView(HeatMode mode, int task)
        {
            Mode = mode;
            Task = task < AllTasks || task >= TaskGroups.Count ? AllTasks : task;
        }

        // Seconds this view counts in one cell.
        public float Value(HeatGrid grid, int index) => Value(grid, index, WalkSpeed);

        // With the walk speed given, for background jobs (they never read the static).
        public float Value(HeatGrid grid, int index, float walkSpeed)
        {
            switch (Mode)
            {
                case HeatMode.Walking: return grid.Get(HeatGrid.WalkSeconds, index);
                case HeatMode.Zipline: return grid.Get(HeatGrid.ZiplineSeconds, index);
                case HeatMode.ByTask:
                    if (Task != AllTasks) return grid.Get(HeatGrid.FirstGroup + Task, index);
                    var sum = 0f;
                    for (var g = 0; g < TaskGroups.Count; g++) sum += grid.Get(HeatGrid.FirstGroup + g, index);
                    return sum;
                // Walking on tiles that are not roads: where a road would help most.
                case HeatMode.RoadSpots: return grid.IsRoad(index) ? 0f : grid.Get(HeatGrid.WalkSeconds, index);
                case HeatMode.ZiplineImpact: return SavedSeconds(grid, index, walkSpeed);
                case HeatMode.Bottlenecks: return LostSeconds(grid, index, walkSpeed);
                // Work ranges are not movement: CoverageService draws them, the grid layer is empty.
                case HeatMode.Coverage: return 0f;
                default: return grid.Get(HeatGrid.WalkSeconds, index) + grid.Get(HeatGrid.ZiplineSeconds, index) + grid.Get(HeatGrid.TubeSeconds, index);
            }
        }

        // One cold-to-hot scale for every layer, in game and in the exported pages: blue (low), yellow (middle), red
        // (high), no green or cyan. Blue blends to yellow through light blue and pale cream (a straight blend
        // would pass through grey-green), yellow to red through orange. Yellow sits at 0.6. f is 0..1 (Intensity, log
        // scale); zero heat is never painted.
        public static readonly float[][] Stops =
        {
            new[] { 0.10f, 0.25f, 0.95f }, new[] { 0.60f, 0.75f, 1.00f }, new[] { 1.00f, 0.95f, 0.80f },
            new[] { 1.00f, 0.85f, 0.00f }, new[] { 1.00f, 0.50f, 0.00f }, new[] { 0.90f, 0.05f, 0.05f },
        };

        public static void ColdHot(float f, out float r, out float g, out float b)
        {
            f = f < 0 ? 0 : f > 1 ? 1 : f;
            var x = f * (Stops.Length - 1);
            var k = Math.Min(Stops.Length - 2, (int)x);
            var t = x - k;
            r = Stops[k][0] + (Stops[k + 1][0] - Stops[k][0]) * t;
            g = Stops[k][1] + (Stops[k + 1][1] - Stops[k][1]) * t;
            b = Stops[k][2] + (Stops[k + 1][2] - Stops[k][2]) * t;
        }

        // The grid layers Value reads, for the copy a background job works on (RoadSpots also needs the road mask).
        public IReadOnlyList<int> Layers()
        {
            switch (Mode)
            {
                case HeatMode.Walking: case HeatMode.RoadSpots: return new[] { HeatGrid.WalkSeconds };
                case HeatMode.Zipline: return new[] { HeatGrid.ZiplineSeconds };
                case HeatMode.ByTask:
                    if (Task != AllTasks) return new[] { HeatGrid.FirstGroup + Task };
                    var all = new int[TaskGroups.Count];
                    for (var g = 0; g < all.Length; g++) all[g] = HeatGrid.FirstGroup + g;
                    return all;
                case HeatMode.ZiplineImpact: return new[] { HeatGrid.ZiplineSeconds, HeatGrid.ZiplineMetres };
                case HeatMode.Bottlenecks: return new[] { HeatGrid.WalkSeconds, HeatGrid.WalkMetres };
                case HeatMode.Coverage: return Array.Empty<int>();
                default: return new[] { HeatGrid.WalkSeconds, HeatGrid.ZiplineSeconds, HeatGrid.TubeSeconds };
            }
        }

        public float Max(HeatGrid grid) => Max(grid, WalkSpeed);

        public float Max(HeatGrid grid, float walkSpeed)
        {
            // Layers with a running maximum need no scan; road spots and zipline impact still scan.
            switch (Mode)
            {
                case HeatMode.Walking: return grid.Max(HeatGrid.WalkSeconds);
                case HeatMode.Zipline: return grid.Max(HeatGrid.ZiplineSeconds);
                case HeatMode.Traffic: return grid.MaxTotal;
                case HeatMode.ByTask: return Task == AllTasks ? grid.MaxTotal : grid.Max(HeatGrid.FirstGroup + Task);
                case HeatMode.Coverage: return 0f;
            }
            var max = 0f;
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var v = Value(grid, i, walkSpeed);
                if (v > max) max = v;
            }
            return max;
        }

        // 0..1 on a log scale against the busiest cell, as in the exported pages.
        public static float Intensity(float value, float max) =>
            value <= 0 || max <= 0 ? 0f : (float)Math.Min(1.0, Math.Log(1 + value) / Math.Log(1 + max));

        // Seconds a cell's zipline riding saved: the time walking the same metres would take, minus the riding time.
        // Never negative (a slow zipline stretch counts as no saving, not as a loss). 0 without a walk speed.
        public static float SavedSeconds(HeatGrid grid, int index, float walkSpeed) =>
            walkSpeed <= 0 ? 0f : Math.Max(0f, grid.Get(HeatGrid.ZiplineMetres, index) / walkSpeed - grid.Get(HeatGrid.ZiplineSeconds, index));

        // Seconds lost walking a cell compared with the normal walking speed. Never negative.
        public static float LostSeconds(HeatGrid grid, int index, float walkSpeed) =>
            walkSpeed <= 0 ? 0f : Math.Max(0f, grid.Get(HeatGrid.WalkSeconds, index) - grid.Get(HeatGrid.WalkMetres, index) / walkSpeed);

        public static double SavedHours(HeatGrid grid, float walkSpeed)
        {
            double sum = 0;
            for (var i = 0; i < grid.Width * grid.Height; i++) sum += SavedSeconds(grid, i, walkSpeed);
            return sum / 3600.0;
        }

        // The `count` highest cells of this view, each at least `minSpacing` tiles (Chebyshev) from the ones before, so
        // one busy area gives one spot instead of twenty neighbours. Highest first.
        public List<HeatSpot> TopSpots(HeatGrid grid, int count, int minSpacing) => TopSpots(grid, count, minSpacing, WalkSpeed);

        public List<HeatSpot> TopSpots(HeatGrid grid, int count, int minSpacing, float walkSpeed)
        {
            var cells = new List<(int Index, float Value)>();
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var v = Value(grid, i, walkSpeed);
                if (v > 0) cells.Add((i, v));
            }
            cells.Sort((a, b) => b.Value.CompareTo(a.Value));
            var spots = new List<HeatSpot>();
            foreach (var (index, value) in cells)
            {
                int x = index % grid.Width, y = index / grid.Width;
                var near = false;
                foreach (var s in spots)
                    if (Math.Max(Math.Abs(s.X - x), Math.Abs(s.Y - y)) < minSpacing) { near = true; break; }
                if (near) continue;
                spots.Add(new HeatSpot { X = x, Y = y, Height = grid.HeightAt(index), Value = value });
                if (spots.Count >= count) break;
            }
            return spots;
        }

        public override bool Equals(object obj) => obj is HeatView v && v.Mode == Mode && v.Task == Task;
        public override int GetHashCode() => (int)Mode * 31 + Task;
    }

    public static class ExportNames
    {
        // <settlement>-<save>-<yyyyMMdd-HHmmss>, safe on Windows; "heatmap" when the game gives no name.
        public static string Stem(string settlement, string save, DateTime time)
        {
            string town = Clean(settlement), file = Clean(save);
            // Saves are usually named after the settlement ("My Town (57)"): then the save name alone says both.
            var name = file.Length == 0 ? town
                : town.Length == 0 || file.StartsWith(town, StringComparison.OrdinalIgnoreCase) ? file
                : town + "-" + file;
            return (name.Length == 0 ? "heatmap" : name) + "-" + time.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var b = new StringBuilder();
            foreach (var c in s.Trim())
                b.Append(char.IsLetterOrDigit(c) || c == ' ' || c == '(' || c == ')' || c == '_' || c == '.' ? c : '_');
            var r = b.ToString().Trim(' ', '.');
            return r.Length > 60 ? r.Substring(0, 60).TrimEnd(' ', '.') : r;
        }
    }
}
