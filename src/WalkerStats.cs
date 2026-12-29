using System;
using System.Collections.Generic;

namespace TimberbornCityHeatMap
{
    // Plain data, no game types: metres moved per walker and per task group, for the panel's "distance walked" box.
    // Main thread only, like HeatGrid.
    public sealed class WalkerStats
    {
        private readonly Dictionary<int, (string Name, float Metres)> _walkers = new Dictionary<int, (string, float)>();
        private readonly float[] _groups = new float[TaskGroups.Count];

        public double TotalMetres { get; private set; }

        public void Add(int id, string name, int group, float metres)
        {
            // !(metres > 0) also rejects NaN.
            if (!(metres > 0)) return;
            _walkers.TryGetValue(id, out var w);
            _walkers[id] = (name, w.Metres + metres);
            _groups[group >= 0 && group < _groups.Length ? group : TaskGroups.Other] += metres;
            TotalMetres += metres;
        }

        public float GroupMetres(int group) => group >= 0 && group < _groups.Length ? _groups[group] : 0f;

        public List<(int Id, string Name, float Metres)> Top(int n)
        {
            var all = new List<(int Id, string Name, float Metres)>(_walkers.Count);
            foreach (var kv in _walkers) all.Add((kv.Key, kv.Value.Name, kv.Value.Metres));
            all.Sort((a, b) => a.Metres != b.Metres ? b.Metres.CompareTo(a.Metres) : a.Id.CompareTo(b.Id));
            if (all.Count > n) all.RemoveRange(Math.Max(0, n), all.Count - Math.Max(0, n));
            return all;
        }

        // Same rule as HeatGrid.Scale, so decay keeps the box in step with the map.
        public void Scale(float factor)
        {
            if (factor >= 1f) return;
            var ids = new List<int>(_walkers.Keys);
            foreach (var id in ids)
            {
                var w = _walkers[id];
                _walkers[id] = (w.Name, w.Metres * factor);
            }
            for (var g = 0; g < _groups.Length; g++) _groups[g] *= factor;
            TotalMetres *= factor;
        }

        public void Clear()
        {
            _walkers.Clear();
            Array.Clear(_groups, 0, _groups.Length);
            TotalMetres = 0;
        }
    }
}
