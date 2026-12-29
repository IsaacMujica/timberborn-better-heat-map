using System;
using System.Collections.Generic;

namespace TimberbornCityHeatMap
{
    // A map tile: x, y on the map and its level z.
    public struct Tile
    {
        public int X, Y, Z;
        public Tile(int x, int y, int z) { X = x; Y = y; Z = z; }
    }

    // Work coverage of one building type: the tiles inside any building's range and the work targets (trees to cut,
    // bushes to gather, planting spots) that no building reaches.
    public sealed class CoverageResult
    {
        public int Width, Height, Buildings, Radius;
        public string TypeName = string.Empty;
        public bool WhatIf, Capped;
        // Travel mode (district-wide workplaces): walking metres from each target to the nearest building of the type,
        // NaN when no path; TargetHeat 0..1 on the colour scale (near blue, comfortable ~0.6, beyond red).
        public bool Travel;
        public float Comfortable;
        public int Unreachable;
        // Builders: paused sites are measured too and drawn faded; sites outside every hut district are only counted.
        public List<bool> TargetPaused = new List<bool>();
        public int PausedTargets, OtherDistrict, Unknown;   // Unknown: sites the game lists no access points for, not measured
        public int ActiveTargets => Targets.Count - PausedTargets;
        public List<float> Distances = new List<float>();
        public List<float> TargetHeat = new List<float>();
        public int[] CoverLevel;   // per x,y: the level of a covered tile, -1 when no range covers it
        public List<Tile> Covered = new List<Tile>();
        public List<Tile> Targets = new List<Tile>();
        public List<Tile> Uncovered = new List<Tile>();
        public List<HeatSpot> Clusters = new List<HeatSpot>();

        public bool IsCovered(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height && CoverLevel[y * Width + x] >= 0;
    }

    // Game-free coverage maths; CoverageService feeds it the game's ranges and targets.
    public static class Coverage
    {
        public const int ClusterSize = 8, ClusterCount = 10, MaxCoveredTiles = 250000;

        // Real ranges: one tile set per building, as the game computed it. A target counts as covered when any range
        // holds its x, y (levels are ignored: [H] stacked work levels are rare in a range).
        public static CoverageResult FromRanges(int width, int height, string typeName, IReadOnlyList<IEnumerable<Tile>> ranges, IReadOnlyList<Tile> targets)
        {
            var r = New(width, height, typeName, ranges.Count);
            foreach (var range in ranges)
                foreach (var t in range)
                    if (!Mark(r, t)) break;
            return Finish(r, targets);
        }

        // What-if: a circle of the given radius around each building, drawn at the level from levelAt (or the building's).
        public static CoverageResult FromRadius(int width, int height, string typeName, IReadOnlyList<Tile> origins, int radius,
            IReadOnlyList<Tile> targets, Func<int, int, int> levelAt = null)
        {
            var r = New(width, height, typeName, origins.Count);
            r.WhatIf = true;
            r.Radius = radius;
            var r2 = radius * radius;
            foreach (var o in origins)
                for (var y = Math.Max(0, o.Y - radius); y <= Math.Min(height - 1, o.Y + radius); y++)
                    for (var x = Math.Max(0, o.X - radius); x <= Math.Min(width - 1, o.X + radius); x++)
                    {
                        if ((x - o.X) * (x - o.X) + (y - o.Y) * (y - o.Y) > r2) continue;
                        var z = levelAt?.Invoke(x, y) ?? -1;
                        if (!Mark(r, new Tile(x, y, z >= 0 ? z : o.Z))) return Finish(r, targets);
                    }
            return Finish(r, targets);
        }

        // Uncovered targets grouped on a grid of size x size tiles; the busiest groups first, each placed on the target
        // nearest the group's mean so a camera jump lands on real work.
        public static List<HeatSpot> Clusters(IReadOnlyList<Tile> uncovered, int size, int count)
        {
            var groups = new Dictionary<long, List<Tile>>();
            foreach (var t in uncovered)
            {
                var key = ((long)(t.X / size) << 32) | (uint)(t.Y / size);
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<Tile>();
                list.Add(t);
            }
            var ordered = new List<List<Tile>>(groups.Values);
            ordered.Sort((a, b) => b.Count != a.Count ? b.Count.CompareTo(a.Count) : Key(a[0]).CompareTo(Key(b[0])));
            var result = new List<HeatSpot>();
            foreach (var g in ordered)
            {
                if (result.Count >= count) break;
                double mx = 0, my = 0;
                foreach (var t in g) { mx += t.X; my += t.Y; }
                mx /= g.Count;
                my /= g.Count;
                var best = g[0];
                var bestD = double.MaxValue;
                foreach (var t in g)
                {
                    var d = (t.X - mx) * (t.X - mx) + (t.Y - my) * (t.Y - my);
                    if (d < bestD) { bestD = d; best = t; }
                }
                result.Add(new HeatSpot { X = best.X, Y = best.Y, Height = best.Z, Value = g.Count });
            }
            return result;
        }

        public const float UnreachableValue = 9999f;

        // Shortest path over candidates tried in straight-line order: a path is never shorter than its straight line, so
        // once a candidate's straight line is at least the best path found, no later one can win. NaN = no path at all.
        public static float ShortestPath(IReadOnlyList<float> straight, Func<int, float> path)
        {
            var order = new int[straight.Count];
            for (var i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) => straight[a].CompareTo(straight[b]));
            var best = float.NaN;
            foreach (var k in order)
            {
                if (!float.IsNaN(best) && straight[k] >= best) break;
                var d = path(k);
                if (!float.IsNaN(d) && (float.IsNaN(best) || d < best)) best = d;
            }
            return best;
        }

        // Travel distance: targets beyond the comfortable distance, or with no path, are "uncovered"; the farthest
        // groups come first (a group's value is its farthest target, 9999 when one has no path).
        public static CoverageResult FromTravel(int width, int height, string typeName, int buildings, IReadOnlyList<Tile> targets,
            IReadOnlyList<float> metres, float comfortable, IReadOnlyList<bool> paused = null, int otherDistrict = 0,
            IReadOnlyList<bool> unknown = null)
        {
            var r = New(width, height, typeName, buildings);
            r.Travel = true;
            r.OtherDistrict = otherDistrict;
            r.Comfortable = comfortable;
            var far = new List<(Tile, float)>();
            for (var k = 0; k < targets.Count; k++)
            {
                var t = targets[k];
                var d = metres[k];
                // No access points: builders still work such sites, so neither drawn nor counted as "no path".
                if (unknown != null && unknown[k]) { r.Unknown++; continue; }
                r.Targets.Add(t);
                r.Distances.Add(d);
                r.TargetHeat.Add(TravelHeat(d, comfortable));
                var p = paused != null && paused[k];
                r.TargetPaused.Add(p);
                if (p) r.PausedTargets++;
                if (float.IsNaN(d)) r.Unreachable++;
                if (float.IsNaN(d) || d > comfortable)
                {
                    r.Uncovered.Add(t);
                    far.Add((t, float.IsNaN(d) ? UnreachableValue : d));
                }
            }
            r.Clusters = FarthestClusters(far, ClusterSize, ClusterCount);
            return r;
        }

        // 0 at the building, 0.6 (yellow) at the comfortable distance, 1 (red) beyond it or without a path.
        public static float TravelHeat(float metres, float comfortable) =>
            float.IsNaN(metres) || comfortable <= 0 || metres > comfortable ? 1f : 0.6f * Math.Max(0f, metres) / comfortable;

        public static List<HeatSpot> FarthestClusters(IReadOnlyList<(Tile Tile, float Metres)> far, int size, int count)
        {
            var groups = new Dictionary<long, (Tile Tile, float Metres)>();
            foreach (var f in far)
            {
                var key = ((long)(f.Tile.X / size) << 32) | (uint)(f.Tile.Y / size);
                if (!groups.TryGetValue(key, out var best) || f.Metres > best.Metres) groups[key] = f;
            }
            var list = new List<(Tile Tile, float Metres)>(groups.Values);
            list.Sort((a, b) => b.Metres != a.Metres ? b.Metres.CompareTo(a.Metres) : Key(a.Tile).CompareTo(Key(b.Tile)));
            var result = new List<HeatSpot>();
            for (var k = 0; k < list.Count && k < count; k++)
                result.Add(new HeatSpot { X = list[k].Tile.X, Y = list[k].Tile.Y, Height = list[k].Tile.Z, Value = list[k].Metres });
            return result;
        }

        private static long Key(Tile t) => ((long)t.X << 32) | (uint)t.Y;

        private static CoverageResult New(int width, int height, string typeName, int buildings)
        {
            var r = new CoverageResult { Width = width, Height = height, TypeName = typeName, Buildings = buildings, CoverLevel = new int[width * height] };
            for (var i = 0; i < r.CoverLevel.Length; i++) r.CoverLevel[i] = -1;
            return r;
        }

        // False once the tile cap is reached (the result is then marked Capped).
        private static bool Mark(CoverageResult r, Tile t)
        {
            if (t.X < 0 || t.Y < 0 || t.X >= r.Width || t.Y >= r.Height) return true;
            var i = t.Y * r.Width + t.X;
            if (r.CoverLevel[i] >= 0) return true;
            if (r.Covered.Count >= MaxCoveredTiles) { r.Capped = true; return false; }
            r.CoverLevel[i] = Math.Max(0, t.Z);
            r.Covered.Add(new Tile(t.X, t.Y, Math.Max(0, t.Z)));
            return true;
        }

        private static CoverageResult Finish(CoverageResult r, IReadOnlyList<Tile> targets)
        {
            foreach (var t in targets)
            {
                r.Targets.Add(t);
                if (!r.IsCovered(t.X, t.Y)) r.Uncovered.Add(t);
            }
            r.Clusters = Clusters(r.Uncovered, ClusterSize, ClusterCount);
            return r;
        }
    }
}
