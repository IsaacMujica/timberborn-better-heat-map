using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;

namespace TimberbornCityHeatMap
{
    public enum MoveKind { Walk, Zipline, Tube }

    // Plain data, no game types: one float per map column (x, y) per layer. Written and read on the game's main
    // thread only (the recorder checks this), so there is no locking. Background jobs read a copy (CopyTo) or, for
    // decay, arrays the main thread no longer writes until the pass is installed (BackgroundDecay).
    public sealed class HeatGrid
    {
        public const int WalkSeconds = 0, ZiplineSeconds = 1, WalkMetres = 2, ZiplineMetres = 3,
            TubeSeconds = 4, TubeMetres = 5, FirstGroup = 6;
        public static readonly int LayerCount = FirstGroup + TaskGroups.Count;

        public int Width { get; }
        public int Height { get; }
        private readonly float[][] _layers;
        // Not exported: the last height (map z) a mover was seen at in each column (-1 = never), so the world overlay
        // can draw at the right level, and whether that tile is a road (refreshed by the overlay from the game).
        private int[] _heights;
        private bool[] _road;
        // Flow, not exported to CSV: net displacement (where traffic goes) and the undirected axis as doubled-angle sums
        // (a road used both ways cancels in the net sum but keeps its axis).
        private float[] _flowX, _flowY, _axisC, _axisS;
        private readonly BackgroundDecay _decay;

        public HeatGrid(int width, int height) : this(width, height, false) { }

        // A copy target for background jobs: arrays are made by the first CopyTo that needs them.
        public static HeatGrid Shadow(int width, int height) => new HeatGrid(width, height, true);

        private HeatGrid(int width, int height, bool shadow)
        {
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096)
                throw new ArgumentOutOfRangeException(nameof(width), $"map size {width}x{height} out of range");
            Width = width;
            Height = height;
            _layers = new float[LayerCount][];
            _decay = new BackgroundDecay("decay", DecayArrays, InstallDecay, ScaleInPlace, Replay);
            if (shadow) return;
            for (var i = 0; i < LayerCount; i++) _layers[i] = new float[width * height];
            _heights = new int[width * height];
            for (var i = 0; i < _heights.Length; i++) _heights[i] = -1;
            _road = new bool[width * height];
            _flowX = new float[width * height];
            _flowY = new float[width * height];
            _axisC = new float[width * height];
            _axisS = new float[width * height];
        }

        public void AddFlow(int index, float dx, float dy)
        {
            if (dx == 0f && dy == 0f) return;
            if (_decay.Busy && _decay.Record(new BackgroundDecay.Entry { Op = 1, Index = index, A = dx, B = dy })) return;
            Version++;
            var len = (float)Math.Sqrt(dx * dx + dy * dy);
            _flowX[index] += dx;
            _flowY[index] += dy;
            _axisC[index] += (dx * dx - dy * dy) / len;
            _axisS[index] += 2f * dx * dy / len;
        }

        public float FlowXAt(int index) => _flowX[index];
        public float FlowYAt(int index) => _flowY[index];
        public float AxisCAt(int index) => _axisC[index];
        public float AxisSAt(int index) => _axisS[index];

        // Arrow for one tile: one-way when the net displacement is at least 30% of the metres moved there, else a
        // two-way line along the axis. Angle in radians from map +x towards map +y. False when nothing moved.
        public static bool FlowArrow(float fx, float fy, float ac, float axs, float metres, out float angle, out bool twoWay)
        {
            angle = 0f;
            twoWay = false;
            var net = (float)Math.Sqrt(fx * fx + fy * fy);
            if (metres <= 0f || (net < 1e-4f && Math.Abs(ac) + Math.Abs(axs) < 1e-4f)) return false;
            if (net >= 0.3f * metres) { angle = (float)Math.Atan2(fy, fx); return true; }
            twoWay = true;
            angle = 0.5f * (float)Math.Atan2(axs, ac);
            return true;
        }

        public int HeightAt(int index) => _heights[index];
        public void SetHeight(int index, int height) { if (_heights[index] == height) return; _heights[index] = height; Version++; }
        public bool IsRoad(int index) => _road[index];
        public void SetRoad(int index, bool road) { if (_road[index] == road) return; _road[index] = road; Version++; }

        // City-wide walking speed from the recording (metres per second), 0 when too little was recorded.
        public float AverageWalkSpeed()
        {
            var seconds = Total(WalkSeconds);
            return seconds < 60 ? 0f : (float)(Total(WalkMetres) / seconds);
        }

        public static string LayerName(int layer) => layer switch
        {
            WalkSeconds => "walk_s",
            ZiplineSeconds => "zip_s",
            WalkMetres => "walk_m",
            ZiplineMetres => "zip_m",
            TubeSeconds => "tube_s",
            TubeMetres => "tube_m",
            _ => TaskGroups.Names[layer - FirstGroup] + "_s",
        };

        // Cell of a world position: Unity x is map x, Unity z is map y. False outside the map.
        public bool TryIndex(int x, int y, out int index)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) { index = -1; return false; }
            index = x + Width * y;
            return true;
        }

        // Changes on every add, decay, clear and road or height change, so readers can skip a redraw or a copy when nothing changed.
        public int Version { get; private set; }

        // Running maxima, exact without a scan: values only grow on add, decay scales every cell (and so the maximum)
        // by the same factor, and clear zeroes all. MaxTotal is the largest walk + zipline + tube seconds of one cell.
        private readonly float[] _max = new float[LayerCount];
        public float MaxTotal { get; private set; }

        public void AddMove(int index, MoveKind kind, float seconds, float metres, int group)
        {
            if (_decay.Busy && _decay.Record(new BackgroundDecay.Entry { Index = index, Kind = (byte)kind, A = seconds, B = metres, Group = (short)group })) return;
            Version++;
            Bump(kind == MoveKind.Tube ? TubeSeconds : kind == MoveKind.Zipline ? ZiplineSeconds : WalkSeconds, index, seconds);
            Bump(kind == MoveKind.Tube ? TubeMetres : kind == MoveKind.Zipline ? ZiplineMetres : WalkMetres, index, metres);
            if (group >= 0) Bump(FirstGroup + group, index, seconds);   // -1: Tasks switched off
            var total = _layers[WalkSeconds][index] + _layers[ZiplineSeconds][index] + _layers[TubeSeconds][index];
            if (total > MaxTotal) MaxTotal = total;
        }

        private void Bump(int layer, int index, float add)
        {
            var v = _layers[layer][index] += add;
            if (v > _max[layer]) _max[layer] = v;
        }

        public float Get(int layer, int index) => _layers[layer][index];

        public float Max(int layer) => _max[layer];

        // Full scan, for the tests' cross-check of the running maxima.
        public float ScanMax(int layer)
        {
            var max = 0f;
            foreach (var v in _layers[layer]) if (v > max) max = v;
            return max;
        }

        public double Total(int layer)
        {
            double sum = 0;
            foreach (var v in _layers[layer]) sum += v;
            return sum;
        }

        public void Clear()
        {
            _decay.Cancel();
            foreach (var layer in _layers) Array.Clear(layer, 0, layer.Length);
            Array.Clear(_max, 0, _max.Length);
            MaxTotal = 0;
            Version++;
            Array.Clear(_flowX, 0, _flowX.Length);
            Array.Clear(_flowY, 0, _flowY.Length);
            Array.Clear(_axisC, 0, _axisC.Length);
            Array.Clear(_axisS, 0, _axisS.Length);
        }

        // Exponential decay: after `elapsedHours` every value keeps 0.5^(elapsed / halfLife). halfLife <= 0 = off.
        public static float DecayFactor(float elapsedHours, float halfLifeHours) =>
            halfLifeHours <= 0 || elapsedHours <= 0 ? 1f : (float)Math.Pow(0.5, elapsedHours / halfLifeHours);

        // The main-thread pass. With a pass under way on the worker it is finished first, so order is kept.
        public void Scale(float factor)
        {
            if (factor >= 1f) return;
            _decay.Complete(int.MaxValue);
            ScaleInPlace(factor);
        }

        private void ScaleInPlace(float factor)
        {
            Version++;
            for (var l = 0; l < LayerCount; l++) _max[l] *= factor;
            MaxTotal *= factor;
            foreach (var layer in _layers) ScaleArray(layer, factor);
            ScaleArray(_flowX, factor);
            ScaleArray(_flowY, factor);
            ScaleArray(_axisC, factor);
            ScaleArray(_axisS, factor);
        }

        private static void ScaleArray(float[] values, float factor)
        {
            for (var i = 0; i < values.Length; i++) values[i] *= factor;
        }

        // Decay with the "Use background thread" switch: false while the previous pass still runs (try again later).
        // Readers keep seeing the values from before the pass until PollDecay installs it.
        public bool StartDecay(float factor) => factor >= 1f || _decay.Start(factor);
        public void PollDecay() => _decay.Poll();
        public void CompleteDecay(int timeoutMs) => _decay.Complete(timeoutMs);
        public bool Decaying => _decay.Busy;
        internal void WaitDecay() => _decay.Wait();

        private float[][] DecayArrays()
        {
            var arrays = new float[LayerCount + 4][];
            Array.Copy(_layers, arrays, LayerCount);
            arrays[LayerCount] = _flowX;
            arrays[LayerCount + 1] = _flowY;
            arrays[LayerCount + 2] = _axisC;
            arrays[LayerCount + 3] = _axisS;
            return arrays;
        }

        private void InstallDecay(float[][] arrays, float factor)
        {
            Array.Copy(arrays, _layers, LayerCount);
            _flowX = arrays[LayerCount];
            _flowY = arrays[LayerCount + 1];
            _axisC = arrays[LayerCount + 2];
            _axisS = arrays[LayerCount + 3];
            Version++;
            for (var l = 0; l < LayerCount; l++) _max[l] *= factor;
            MaxTotal *= factor;
        }

        private void Replay(BackgroundDecay.Entry e)
        {
            if (e.Op == 1) AddFlow(e.Index, e.A, e.B);
            else AddMove(e.Index, (MoveKind)e.Kind, e.A, e.B, e.Group);
        }

        // On a copy target: what it was last copied from, so CopyTo can skip a copy nothing changed ("Reuse unchanged map copy").
        private HeatGrid _copiedFrom;
        private int _copiedVersion;
        private ulong _copiedLayers;
        private bool _copiedRoads, _copiedFlow;
        internal static int CopiesSkipped;   // tests

        // Main thread: copies what a background job reads into `target` (made with Shadow when null). Layers not
        // listed are left as they were; running maxima, totals' version and heights always come along. With skipUnchanged, a target already copied from this grid at this version (with every layer asked) is kept as is.
        public HeatGrid CopyTo(HeatGrid target, IReadOnlyList<int> layers, bool roads, bool flow, bool skipUnchanged = false)
        {
            if (target == null || target.Width != Width || target.Height != Height) target = Shadow(Width, Height);
            ulong mask = 0;
            foreach (var l in layers) mask |= 1UL << l;
            var same = target._copiedFrom == this && target._copiedVersion == Version;
            if (skipUnchanged && same && (mask & ~target._copiedLayers) == 0 && (!roads || target._copiedRoads) && (!flow || target._copiedFlow))
            {
                CopiesSkipped++;
                return target;
            }
            foreach (var l in layers) target._layers[l] = CopyArray(_layers[l], target._layers[l]);
            target._heights = CopyArray(_heights, target._heights);
            if (roads) target._road = CopyArray(_road, target._road);
            if (flow)
            {
                target._flowX = CopyArray(_flowX, target._flowX);
                target._flowY = CopyArray(_flowY, target._flowY);
                target._axisC = CopyArray(_axisC, target._axisC);
                target._axisS = CopyArray(_axisS, target._axisS);
            }
            Array.Copy(_max, target._max, LayerCount);
            target.MaxTotal = MaxTotal;
            target.Version = Version;
            target._copiedLayers = (same ? target._copiedLayers : 0) | mask;
            target._copiedRoads = (same && target._copiedRoads) || roads;
            target._copiedFlow = (same && target._copiedFlow) || flow;
            target._copiedFrom = this;
            target._copiedVersion = Version;
            return target;
        }

        private static T[] CopyArray<T>(T[] from, T[] to)
        {
            if (to == null || to.Length != from.Length) to = new T[from.Length];
            Array.Copy(from, to, from.Length);
            return to;
        }

        public static string CsvHeader()
        {
            var names = new string[LayerCount];
            for (var l = 0; l < LayerCount; l++) names[l] = LayerName(l);
            return "x,y," + string.Join(",", names);
        }

        // One row per column with any value, x then y ascending (row-major by y).
        public void WriteCsv(TextWriter writer)
        {
            writer.Write(CsvHeader());
            writer.Write('\n');
            for (var i = 0; i < Width * Height; i++)
            {
                var any = false;
                for (var l = 0; l < LayerCount && !any; l++) any = _layers[l][i] != 0f;
                if (!any) continue;
                writer.Write((i % Width).ToString(CultureInfo.InvariantCulture));
                writer.Write(',');
                writer.Write((i / Width).ToString(CultureInfo.InvariantCulture));
                for (var l = 0; l < LayerCount; l++)
                {
                    writer.Write(',');
                    writer.Write(_layers[l][i].ToString("0.###", CultureInfo.InvariantCulture));
                }
                writer.Write('\n');
            }
        }
    }
}
