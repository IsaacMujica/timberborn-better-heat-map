using System;
using System.Collections.Generic;

namespace TimberbornCityHeatMap
{
    // One flow mark on the big map: map position of a block centre, direction, one-way or two-way, and 0..1 strength.
    public struct FlowMark
    {
        public float X, Y, Angle, Strength;
        public bool TwoWay;
    }

    // Game-free pixels and flow marks for the big map window, so they are tested without the game.
    public static class BigMapModel
    {
        // RGBA bytes (row 0 = map y 0, as a Unity texture) for the view on the cold-to-hot scale; zero heat stays
        // transparent so the base map shows through. Coverage draws the result's covered tiles and targets.
        public static void HeatPixels(HeatGrid grid, HeatView view, CoverageResult coverage, byte[] rgba, float alpha)
        {
            Array.Clear(rgba, 0, rgba.Length);
            var a = (byte)(Math.Max(0f, Math.Min(1f, alpha)) * 255f);
            if (view.Mode == HeatMode.Coverage)
            {
                if (coverage == null || coverage.Width != grid.Width || coverage.Height != grid.Height) return;
                foreach (var t in coverage.Covered) Put(grid, rgba, t.X, t.Y, 0f, a);
                if (coverage.Travel)
                    for (var k = 0; k < coverage.Targets.Count; k++)
                        Put(grid, rgba, coverage.Targets[k].X, coverage.Targets[k].Y, coverage.TargetHeat[k],
                            coverage.TargetPaused[k] ? (byte)(a * 0.4f) : a);
                else
                    foreach (var t in coverage.Uncovered) Put(grid, rgba, t.X, t.Y, 1f, a);
                return;
            }
            var max = view.Max(grid);
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var v = view.Value(grid, i);
                if (v > 0) Put(grid, rgba, i % grid.Width, i / grid.Width, HeatView.Intensity(v, max), a);
            }
        }

        private static void Put(HeatGrid grid, byte[] rgba, int x, int y, float f, byte a)
        {
            if (!grid.TryIndex(x, y, out var i)) return;
            HeatView.ColdHot(f, out var r, out var g, out var b);
            rgba[i * 4] = (byte)(r * 255f);
            rgba[i * 4 + 1] = (byte)(g * 255f);
            rgba[i * 4 + 2] = (byte)(b * 255f);
            rgba[i * 4 + 3] = a;
        }

        // Flow of all traffic summed over block x block tiles; the `count` busiest blocks (by metres) get a mark.
        public static List<FlowMark> FlowMarks(HeatGrid grid, int block, int count)
        {
            int bw = (grid.Width + block - 1) / block, bh = (grid.Height + block - 1) / block;
            var sums = new float[bw * bh * 5];   // fx, fy, axis c, axis s, metres
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var metres = grid.Get(HeatGrid.WalkMetres, i) + grid.Get(HeatGrid.ZiplineMetres, i) + grid.Get(HeatGrid.TubeMetres, i);
                if (metres <= 0) continue;
                var b = ((i / grid.Width) / block * bw + (i % grid.Width) / block) * 5;
                sums[b] += grid.FlowXAt(i);
                sums[b + 1] += grid.FlowYAt(i);
                sums[b + 2] += grid.AxisCAt(i);
                sums[b + 3] += grid.AxisSAt(i);
                sums[b + 4] += metres;
            }
            var order = new List<int>();
            for (var b = 0; b < bw * bh; b++) if (sums[b * 5 + 4] > 0) order.Add(b);
            order.Sort((p, q) => sums[q * 5 + 4] != sums[p * 5 + 4] ? sums[q * 5 + 4].CompareTo(sums[p * 5 + 4]) : p.CompareTo(q));
            var marks = new List<FlowMark>();
            if (order.Count == 0) return marks;
            var top = sums[order[0] * 5 + 4];
            foreach (var b in order)
            {
                if (marks.Count >= count) break;
                var s = b * 5;
                if (!HeatGrid.FlowArrow(sums[s], sums[s + 1], sums[s + 2], sums[s + 3], sums[s + 4], out var angle, out var twoWay)) continue;
                marks.Add(new FlowMark
                {
                    X = Math.Min(grid.Width, (b % bw) * block + block / 2f),
                    Y = Math.Min(grid.Height, (b / bw) * block + block / 2f),
                    Angle = angle,
                    TwoWay = twoWay,
                    Strength = (float)(Math.Log(1 + sums[s + 4]) / Math.Log(1 + top)),
                });
            }
            return marks;
        }

        // Map tile under a point of the map image (local pixels, y down), for a camera jump. False outside the map.
        public static bool TileAt(float localX, float localY, float scale, int width, int height, out int x, out int y)
        {
            x = (int)Math.Floor(localX / scale);
            y = height - 1 - (int)Math.Floor(localY / scale);
            return scale > 0 && x >= 0 && y >= 0 && x < width && y < height;
        }
    }
}
