using System;
using System.Collections.Generic;
using System.Globalization;

namespace TimberbornCityHeatMap
{
    // A stable snapshot for a map drawn over several frames. No game or map-provider types.
    public sealed class MapValues
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        public float Max { get; private set; }
        public long Snapshot { get; private set; }
        public float[] Buffer { get; private set; } = Array.Empty<float>();
        private int _stamp;

        public void OptionChanged() { unchecked { _stamp++; } }
        public int Version(int sourceVersion) => unchecked(sourceVersion * 397 ^ _stamp);

        // The other buffer: a background job fills it while the map draws from Buffer; Install swaps them.
        private float[] _spare = Array.Empty<float>();

        public void Copy(int width, int height, Func<int, float> value)
        {
            if (Buffer.Length != width * height) Buffer = new float[width * height];
            var max = Fill(Buffer, value);
            Width = width;
            Height = height;
            Max = max;
            unchecked { Snapshot++; }
        }

        // Values, then intensities (-1 = nothing); returns the highest value. Any thread: touches only `buffer`.
        public static float Fill(float[] buffer, Func<int, float> value)
        {
            var max = 0f;
            for (var i = 0; i < buffer.Length; i++)
            {
                var v = value(i);
                buffer[i] = v;
                if (v > max) max = v;
            }
            for (var i = 0; i < buffer.Length; i++)
                buffer[i] = buffer[i] > 0 ? HeatView.Intensity(buffer[i], max) : -1f;
            return max;
        }

        // Main thread, in Prepare (never while the map draws): the buffer for the next job.
        public float[] Spare(int length)
        {
            if (_spare.Length != length) _spare = new float[length];
            return _spare;
        }

        // Main thread, in Prepare: a job's finished buffer becomes the one drawn.
        public void Install(int width, int height, float[] buffer, float max)
        {
            _spare = Buffer;
            Buffer = buffer;
            Width = width;
            Height = height;
            Max = max;
            unchecked { Snapshot++; }
        }

        // Keep only the best candidates in a min-heap, then space them highest first.
        // Equal values keep row-major order, matching a stable descending sort.
        public static int[] TopSpaced(float[] values, int width, int count, int spacing, int candidates)
        {
            if (width <= 0 || count <= 0 || candidates <= 0 || values.Length == 0)
                return Array.Empty<int>();
            var heap = new int[Math.Min(candidates, values.Length)];
            var used = 0;
            bool Less(int a, int b) => values[a] < values[b] || (values[a] == values[b] && a > b);
            void SiftDown(int size)
            {
                var parent = 0;
                while (parent < size / 2)
                {
                    var child = parent * 2 + 1;
                    if (child + 1 < size && Less(heap[child + 1], heap[child])) child++;
                    if (!Less(heap[child], heap[parent])) break;
                    var swap = heap[parent]; heap[parent] = heap[child]; heap[child] = swap;
                    parent = child;
                }
            }
            for (var i = 0; i < values.Length; i++)
            {
                if (!(values[i] > 0)) continue;
                if (used < heap.Length)
                {
                    var child = used++;
                    heap[child] = i;
                    while (child > 0)
                    {
                        var parent = (child - 1) / 2;
                        if (!Less(heap[child], heap[parent])) break;
                        var swap = heap[parent]; heap[parent] = heap[child]; heap[child] = swap;
                        child = parent;
                    }
                }
                else if (Less(heap[0], i))
                {
                    heap[0] = i;
                    SiftDown(used);
                }
            }
            // Heap-sort the bounded candidate set into descending order.
            for (var end = used - 1; end > 0; end--)
            {
                var swap = heap[0]; heap[0] = heap[end]; heap[end] = swap;
                SiftDown(end);
            }
            var chosen = new int[Math.Min(count, used)];
            var picked = 0;
            for (var c = 0; c < used && picked < chosen.Length; c++)
            {
                var i = heap[c];
                var near = false;
                for (var p = 0; p < picked; p++)
                    if (Math.Max(Math.Abs(chosen[p] % width - i % width),
                        Math.Abs(chosen[p] / width - i / width)) < spacing)
                    { near = true; break; }
                if (!near) chosen[picked++] = i;
            }
            if (picked != chosen.Length) Array.Resize(ref chosen, picked);
            return chosen;
        }

        public float At(int x, int y) =>
            (uint)x < (uint)Width && (uint)y < (uint)Height ? Buffer[x + Width * y] : -1f;

        // Shadow check of the map-values job: null when both frames are the same, else the first difference.
        public static string FrameDiff(float[] a, float aMax, int[] aRings, List<FlowMark> aFlows, float[] b, float bMax, int[] bRings, List<FlowMark> bFlows)
        {
            if (a.Length != b.Length) return $"{a.Length} cells on the worker, {b.Length} on the main thread";
            for (var i = 0; i < a.Length; i++)
                if (a[i] != b[i] && !(float.IsNaN(a[i]) && float.IsNaN(b[i])))
                    return string.Format(CultureInfo.InvariantCulture, "cell {0}: {1:R} on the worker, {2:R} on the main thread", i, a[i], b[i]);
            if (aMax != bMax) return string.Format(CultureInfo.InvariantCulture, "maximum {0:R} on the worker, {1:R} on the main thread", aMax, bMax);
            if (aRings.Length != bRings.Length) return $"{aRings.Length} rings on the worker, {bRings.Length} on the main thread";
            for (var r = 0; r < aRings.Length; r++) if (aRings[r] != bRings[r]) return $"ring {r}: cell {aRings[r]} on the worker, {bRings[r]} on the main thread";
            if (aFlows.Count != bFlows.Count) return $"{aFlows.Count} flow marks on the worker, {bFlows.Count} on the main thread";
            for (var f = 0; f < aFlows.Count; f++)
            {
                FlowMark x = aFlows[f], y = bFlows[f];
                if (x.X != y.X || x.Y != y.Y || x.Angle != y.Angle || x.Strength != y.Strength || x.TwoWay != y.TwoWay) return $"flow mark {f} differs";
            }
            return null;
        }
    }

    // Which maps are on screen and whose trips the marks draw. The tracked character survives map switches: Better
    // Maps sends the previous map's OnScreen(false) after Show, so hiding a map must never clear it (0.3.0.0 bug).
    public sealed class MapScreens<T> where T : class
    {
        private readonly System.Collections.Generic.HashSet<string> _on = new System.Collections.Generic.HashSet<string>();
        public T Tracked { get; set; }
        public bool Any => _on.Count > 0;
        public void OnScreen(string id, bool on) { if (on) _on.Add(id); else _on.Remove(id); }
        public void Clear() { _on.Clear(); Tracked = null; }
    }
}
