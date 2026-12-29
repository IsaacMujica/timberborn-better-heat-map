using System;
using System.Collections.Generic;
using Timberborn.BlockSystem;
using Timberborn.BuildingsNavigation;
using Timberborn.EntitySystem;
using Timberborn.Forestry;
using Timberborn.Planting;
using Timberborn.SingletonSystem;
using Timberborn.TemplateSystem;
using Timberborn.Yielding;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // Coverage layer, game side. Finds the building types that have a work range (BuildingTerrainRange: lumberjacks,
    // gatherers, foresters, farmhouses and the like), reads each finished building's range as the game computed it,
    // and collects that type's work targets: trees in the cutting area and gatherable plants its YieldRemovingBuilding
    // allows, or marked planting spots its PlanterBuilding can plant. Runs on the main thread, only when the panel asks
    // (layer opened, type or radius changed, Refresh), never every frame.
    public sealed class CoverageService : ILoadableSingleton, IUnloadableSingleton
    {
        public static CoverageService Instance { get; private set; }
        public static CoverageResult Current { get; internal set; }

        private readonly EntityRegistry _entities;
        private readonly PlantingService _planting;
        private readonly TreeCuttingArea _cuttingArea;
        private readonly List<Yielder> _yielders = new List<Yielder>();

        public CoverageService(EntityRegistry entities, PlantingService planting, TreeCuttingArea cuttingArea)
        {
            _entities = entities;
            _planting = planting;
            _cuttingArea = cuttingArea;
        }

        public void Load() => Instance = this;

        public void Unload()
        {
            Instance = null;
            Current = null;
        }

        public static void Clear() => Current = null;

        // Building types with a work range present on the map: template key, display name, number of finished buildings.
        public List<(string Key, string Name, int Count)> Types()
        {
            var found = new Dictionary<string, (string Name, int Count)>();
            foreach (var entity in _entities.Entities)
            {
                if (!IsRangedBuilding(entity)) continue;
                var key = KeyOf(entity);
                found.TryGetValue(key, out var seen);
                found[key] = (seen.Name ?? NameOf(entity, key), seen.Count + 1);
            }
            var list = new List<(string, string, int)>();
            foreach (var kv in found) list.Add((kv.Key, kv.Value.Name, kv.Value.Count));
            list.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.CurrentCulture));
            return list;
        }

        // radius <= 0: real ranges; radius > 0: what-if circles of that radius around each building.
        public CoverageResult Compute(string key, int radius)
        {
            var grid = Recorder.Grid;
            if (grid == null || key == null || !HeatSettings.On(Measure.Coverage)) return Current = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var ranges = new List<IEnumerable<Tile>>();
            var origins = new List<Tile>();
            var targets = new List<Tile>();
            var collected = false;
            string name = key;
            foreach (var entity in _entities.Entities)
            {
                if (!IsRangedBuilding(entity) || KeyOf(entity) != key) continue;
                name = NameOf(entity, key);
                var range = entity.GetComponent<BuildingTerrainRange>().GetRange();
                var tiles = new List<Tile>();
                foreach (var c in range) tiles.Add(new Tile(c.x, c.y, c.z));
                ranges.Add(tiles);
                var p = entity.Transform.position;
                origins.Add(new Tile(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.z), Mathf.FloorToInt(p.y + 0.05f)));
                // Every building of a type has the same target rules: collect them once.
                if (!collected) CollectTargets(entity, targets);
                collected = true;
            }
            Current = radius > 0
                ? Coverage.FromRadius(grid.Width, grid.Height, name, origins, radius, targets, (x, y) => grid.TryIndex(x, y, out var i) ? grid.HeightAt(i) : -1)
                : Coverage.FromRanges(grid.Width, grid.Height, name, ranges, targets);
            Log.Info($"Coverage {key}: {ranges.Count} buildings, {Current.Covered.Count} tiles, {targets.Count} targets, {Current.Uncovered.Count} outside, {watch.ElapsedMilliseconds} ms" + (radius > 0 ? $", what-if radius {radius}" : string.Empty));
            return Current;
        }

        private void CollectTargets(EntityComponent building, List<Tile> targets)
        {
            var planter = building.GetComponent<PlanterBuilding>();
            if (planter != null)
                foreach (var c in _planting.PlantingCoordinates)
                {
                    var resource = _planting.GetResourceAt(c);
                    if (resource != null && planter.CanPlant(resource)) targets.Add(new Tile(c.x, c.y, c.z));
                }
            var remover = building.GetComponent<YieldRemovingBuilding>();
            if (remover == null) return;
            var inArea = new HashSet<Yielder>(_cuttingArea.YieldersInArea);
            foreach (var entity in _entities.Entities)
            {
                _yielders.Clear();
                entity.GetComponents(_yielders);
                foreach (var y in _yielders)
                {
                    if (!y.IsYielding || !remover.IsAllowed(y.YielderSpec)) continue;
                    // [H] Trees ("Cuttable") are work only inside the player's cutting area; other yields always are.
                    if (y.ComponentName == "Cuttable" && !inArea.Contains(y)) continue;
                    var c = y.Coordinates;
                    targets.Add(new Tile(c.x, c.y, c.z));
                    break;
                }
            }
        }

        private static bool IsRangedBuilding(EntityComponent entity)
        {
            if (entity.GetComponent<BuildingTerrainRange>() == null) return false;
            var block = entity.GetComponent<BlockObject>();
            return block != null && block.IsFinished;
        }

        private static string KeyOf(EntityComponent entity)
        {
            var spec = entity.GetComponent<TemplateSpec>();
            return spec?.TemplateName ?? entity.GameObject.name;
        }

        private static string NameOf(EntityComponent entity, string key)
        {
            var label = entity.GetComponent<LabeledEntity>();
            return label != null && !string.IsNullOrEmpty(label.DisplayName) ? label.DisplayName : key;
        }
    }
}
