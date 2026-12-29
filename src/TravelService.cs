using System;
using System.Collections.Generic;
using Timberborn.BlockSystem;
using Timberborn.Buildings;
using Timberborn.BuildingsNavigation;
using Timberborn.ConstructionSites;
using Timberborn.EntitySystem;
using Timberborn.GameDistricts;
using Timberborn.Hauling;
using Timberborn.InventorySystem;
using Timberborn.Navigation;
using Timberborn.SingletonSystem;
using Timberborn.TemplateSystem;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // Coverage for district-wide workplaces, which have no work range in the game: builders' huts (targets:
    // construction sites), hauling posts (targets: finished buildings with an inventory) and district centres (targets:
    // every finished building with a door). Distances use the call the game's own builders use
    // (ConstructionJob.StartConstructionJob [V IL, game 1.1.2.9]): the workplace's Accessible.FindRoadToTerrainPath to
    // the target's Accessible, i.e. roads from the workplace door, then terrain to the nearest of the target's accesses.
    // A construction site's Accessible is its ConstructionSiteAccessible one (accesses around the site), a finished
    // building's is its BuildingAccessible one (its door). Nearest workplace: tried in straight-line order, stopping
    // once the straight line is longer than the best path (Coverage.ShortestPath). Main thread, a time budget per frame,
    // started only when the panel asks; the comfortable distance only reclassifies, it does not path again.
    public sealed class TravelService : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        public const string Builders = "travel:builders", Hauling = "travel:hauling", District = "travel:district";
        // Every target is measured up to this many (a big town has ~67k entities; buildings with doors are far fewer).
        internal const int MaxTargets = 20000;
        private const double FrameBudgetMs = 2;
        private const int DiagnosticLines = 20;
        // Per-target diagnostics in Player.log: launch the game with -cityHeatMapTravelDebug.
        private static readonly bool Debug = Array.IndexOf(Environment.GetCommandLineArgs(), "-cityHeatMapTravelDebug") >= 0;

        public static TravelService Instance { get; private set; }
        // Panel toggle "Include paused sites": paused sites in a hut district are measured and drawn faded.
        public static bool IncludePaused = true;

        private readonly EntityRegistry _entities;
        private readonly List<(Accessible Accessible, Vector3 Position, object District)> _ends = new List<(Accessible, Vector3, object)>();
        private readonly List<object> _targetDistricts = new List<object>();
        private readonly List<bool> _targetPaused = new List<bool>();
        // Self-check: sites a builder has reserved must have a path (the game found one). Mismatches are logged.
        private readonly List<bool> _targetReserved = new List<bool>();
        private readonly List<bool> _targetUnknown = new List<bool>();
        private int _reservedSites, _reservedNoPath;
        private int _paused, _otherDistrict;
        private readonly List<Tile> _targets = new List<Tile>();
        private readonly List<Accessible> _targetAccess = new List<Accessible>();
        private readonly List<Vector3> _targetPositions = new List<Vector3>();
        private readonly List<float> _metres = new List<float>();
        private readonly List<float> _straight = new List<float>();
        private readonly Dictionary<string, int> _reasons = new Dictionary<string, int>();
        private string _key, _name;
        private int _next, _buildings, _debugLines;
        private float _comfortable = 40f;
        private bool _capped;
        private System.Diagnostics.Stopwatch _watch;

        public TravelService(EntityRegistry entities)
        {
            _entities = entities;
        }

        public bool Running => _key != null && _next < _targets.Count;
        public string Progress => Running ? _next + "/" + _targets.Count : string.Empty;

        public void Load() => Instance = this;

        public void Unload()
        {
            Instance = null;
            _key = null;
            Inventories.Clear();
        }

        // The district-wide types present on the map: key, display name (from the first building found), count.
        public List<(string Key, string Name, int Count)> Types()
        {
            var counts = new Dictionary<string, (string Name, int Count)>();
            foreach (var entity in _entities.Entities)
            {
                var key = KindOf(entity);
                if (key == null) continue;
                counts.TryGetValue(key, out var seen);
                counts[key] = (seen.Name ?? Label(entity), seen.Count + 1);
            }
            var list = new List<(string, string, int)>();
            foreach (var key in new[] { Builders, Hauling, District })
                if (counts.TryGetValue(key, out var c)) list.Add((key, c.Name, c.Count));
            return list;
        }

        public void Start(string key, float comfortable)
        {
            _key = null; // set only once collection succeeds, so a throw cannot leave a half-built run going
            if (!HeatSettings.On(Measure.Walking)) return;
            _comfortable = comfortable;
            _targets.Clear();
            _targetAccess.Clear();
            _targetPositions.Clear();
            _targetDistricts.Clear();
            _targetPaused.Clear();
            _targetReserved.Clear();
            _targetUnknown.Clear();
            _reservedSites = _reservedNoPath = 0;
            _paused = _otherDistrict = 0;
            _metres.Clear();
            _ends.Clear();
            _reasons.Clear();
            _next = 0;
            _buildings = 0;
            _debugLines = 0;
            _capped = false;
            _name = key;
            _watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var entity in _entities.Entities)
            {
                if (KindOf(entity) != key) continue;
                _buildings++;
                _name = Label(entity);
                var door = entity.GetComponent<BuildingAccessible>()?.Accessible;
                if (door != null) _ends.Add((door, entity.Transform.position, DistrictOf(entity)));
            }
            foreach (var entity in _entities.Entities)
            {
                if (!IsTarget(entity, key)) continue;
                var district = DistrictOf(entity);
                var paused = false;
                if (key == Builders)
                {
                    // The game (ConstructionJob.StartConstructionJob) sends builders only from a hut that has a district,
                    // and only to sites that are on. ConstructionRegistry.GetJobs is keyed by priority, not by district
                    // [V IL, game run 10: matching the site's district skipped all 2551 sites]. Sites are skipped (counted)
                    // only when no hut has a district; paused ones are measured (drawn faded) unless the panel's
                    // "Include paused sites" is off.
                    if (!_ends.Exists(e => e.District != null)) { _otherDistrict++; continue; }
                    paused = !entity.GetComponent<ConstructionSite>().IsOn;
                    if (paused) { _paused++; if (!IncludePaused) continue; }
                }
                if (_targets.Count >= MaxTargets) { _capped = true; break; }
                var p = entity.Transform.position;
                var access = TargetAccessible(entity, key);
                // Marker on the first access point (beside the site or at the door), not on the origin tile under the
                // model (game run 11: no marker visible). The distance still uses every access point.
                var marker = access != null && access.Accesses.Count > 0 ? access.Accesses[0] : p;
                _targets.Add(new Tile(Mathf.FloorToInt(marker.x), Mathf.FloorToInt(marker.z), Mathf.FloorToInt(marker.y + 0.05f)));
                _targetAccess.Add(access);
                var reserved = key == Builders && ReservedBuilders(entity.GetComponent<ConstructionSite>()) > 0;
                _targetReserved.Add(reserved);
                _targetUnknown.Add(false);
                if (reserved) _reservedSites++;
                _targetPositions.Add(p);
                _targetDistricts.Add(district);
                _targetPaused.Add(paused);
                _metres.Add(float.NaN);
            }
            _key = key;
            CoverageService.Current = null;
            if (_targets.Count == 0) Finish(); // game run 9: 0 builder targets left and no log line at all
        }

        // New comfortable distance: same paths, new colours and clusters.
        public void Reclassify(float comfortable)
        {
            _comfortable = comfortable;
            if (_key != null && !Running) Publish();
        }

        public void UpdateSingleton()
        {
            if (!Running) return;
            if (!HeatSettings.On(Measure.Walking)) { _key = null; return; }   // switched off mid-pass: drop it
            var frame = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                _metres[_next] = Distance(_next);
                _next++;
            } while (_next < _targets.Count && frame.Elapsed.TotalMilliseconds < FrameBudgetMs);
            if (!Running) Finish();
        }

        private void Finish()
        {
            Publish();
            var r = CoverageService.Current;
            if (r == null) return;
            var reasons = new List<string>();
            foreach (var kv in _reasons) reasons.Add(kv.Key + " " + kv.Value);
            Log.Info($"Travel {_key}: {_buildings} buildings ({_ends.Count} with a door), {_targets.Count} targets{(_capped ? " (capped)" : string.Empty)}{(_key == Builders ? $" ({_paused} paused{(IncludePaused ? " measured" : " skipped")}, {_otherDistrict} skipped as no hut has a district; self-check: {_reservedSites} with a builder, {_reservedNoPath} of them without a path)" : string.Empty)}, {r.Uncovered.Count} beyond {_comfortable:0} m, {r.Unreachable} without a path, {r.Unknown} unknown (no access points) ({string.Join(", ", reasons)}), {_watch.ElapsedMilliseconds} ms over several frames");
        }

        // Road-then-terrain metres from the nearest workplace door, or NaN with the reason counted.
        private float Distance(int i)
        {
            var target = _targetAccess[i];
            string reason = null;
            var d = float.NaN;
            try
            {
                if (_ends.Count == 0) reason = "no workplace door";
                else if (target == null) reason = "no accessible";
                else if (target.Accesses.Count == 0) { reason = "no access points"; _targetUnknown[i] = true; }
                else
                {
                    var p = _targetPositions[i];
                    _straight.Clear();
                    foreach (var e in _ends) _straight.Add(Vector3.Distance(e.Position, p));
                    d = Coverage.ShortestPath(_straight, k =>
                        _key == Builders && _ends[k].District == null ? float.NaN
                        : _ends[k].Accessible.FindRoadToTerrainPath(target, out _, out var m) ? m : float.NaN);
                    if (float.IsNaN(d)) reason = "no path";
                }
            }
            catch (Exception e) { reason = "error " + e.GetType().Name; }
            var check = reason != null && !_targetUnknown[i] && _targetReserved[i];
            if (check && _reservedNoPath++ < DiagnosticLines)
                Log.Warning($"Travel self-check: site {_targets[i].X},{_targets[i].Y},{_targets[i].Z} has a builder but {reason}; site origin {_targetPositions[i]}, paused {_targetPaused[i]}, accesses [{Accesses(target)}], {_ends.Count} hut doors ({_ends.FindAll(e => e.District != null).Count} in a district), nearest hut door {NearestDoor(i)}");
            else if (check) _reservedNoPath++;
            if (reason != null)
            {
                _reasons.TryGetValue(reason, out var n);
                _reasons[reason] = n + 1;
                if (Debug && _debugLines++ < DiagnosticLines)
                    Log.Info($"Travel debug {_key} target {_targets[i].X},{_targets[i].Y},{_targets[i].Z}: {reason}, {(target == null ? 0 : target.Accesses.Count)} access points{(target != null && target.Accesses.Count > 0 ? ", first " + target.Accesses[0] : string.Empty)}");
            }
            return d;
        }

        private static string Accesses(Accessible a)
        {
            if (a == null) return "none";
            var parts = new List<string>();
            for (var k = 0; k < a.Accesses.Count && k < 6; k++) parts.Add(a.Accesses[k].ToString());
            return string.Join(" ", parts) + (a.Accesses.Count > 6 ? $" (+{a.Accesses.Count - 6})" : string.Empty);
        }

        private string NearestDoor(int i)
        {
            var best = -1;
            for (var k = 0; k < _ends.Count; k++)
                if (best < 0 || Vector3.Distance(_ends[k].Position, _targetPositions[i]) < Vector3.Distance(_ends[best].Position, _targetPositions[i])) best = k;
            if (best < 0) return "none";
            var e = _ends[best];
            return $"{e.Position} accesses [{Accesses(e.Accessible)}] district {(e.District == null ? "none" : e.District.ToString())}";
        }

        // Builders holding a reservation on the site (ConstructionSite._reservations._builders, private) [V IL].
        private static System.Reflection.FieldInfo _reservationsField, _buildersField;
        private static int ReservedBuilders(ConstructionSite site)
        {
            try
            {
                _reservationsField ??= HarmonyLib.AccessTools.Field(typeof(ConstructionSite), "_reservations");
                var reservations = _reservationsField?.GetValue(site);
                if (reservations == null) return 0;
                _buildersField ??= HarmonyLib.AccessTools.Field(reservations.GetType(), "_builders");
                var builders = _buildersField?.GetValue(reservations);
                return builders == null ? 0 : (int)(builders.GetType().GetProperty("Count")?.GetValue(builders) ?? 0);
            }
            catch (Exception) { return 0; }
        }

        private void Publish()
        {
            var grid = Recorder.Grid;
            if (grid == null) return;
            var r = Coverage.FromTravel(grid.Width, grid.Height, _name, _buildings, _targets, _metres, _comfortable, _targetPaused, _otherDistrict, _targetUnknown);
            r.Capped = _capped;
            CoverageService.Current = r;
        }

        // Which district-wide type a finished building is, or null.
        private static string KindOf(EntityComponent entity)
        {
            var block = entity.GetComponent<BlockObject>();
            if (block == null || !block.IsFinished) return null;
            if (entity.GetComponent<DistrictCenter>() != null) return District;
            if (entity.GetComponent<HaulingCenter>() != null) return Hauling;
            // [H] Builders' huts are recognised by template name: their BuilderHubSpec may not be a component.
            var name = entity.GetComponent<TemplateSpec>()?.TemplateName ?? entity.GameObject.name;
            return name != null && name.IndexOf("Builder", StringComparison.OrdinalIgnoreCase) >= 0 ? Builders : null;
        }

        private static readonly List<Inventory> Inventories = new List<Inventory>();

        private static bool IsTarget(EntityComponent entity, string key)
        {
            var block = entity.GetComponent<BlockObject>();
            if (block == null || entity.GetComponent<Building>() == null) return false;
            if (key == Builders) return !block.IsFinished && entity.GetComponent<ConstructionSite>() != null;
            if (!block.IsFinished || KindOf(entity) == key) return false;
            // Only buildings with a door: workers walk to it.
            if (entity.GetComponent<BuildingAccessible>() == null) return false;
            // GetComponent throws on buildings with two inventories (game run 8: SmallTank); count them instead.
            if (key == Hauling) { Inventories.Clear(); entity.GetComponents(Inventories); return Inventories.Count > 0; }
            return true;
        }

        // The Accessible a worker walks to: the construction site's while unfinished, the door's once finished.
        private static Accessible TargetAccessible(EntityComponent entity, string key) => key == Builders
            ? entity.GetComponent<ConstructionSiteAccessible>()?.Accessible
            : entity.GetComponent<BuildingAccessible>()?.Accessible;

        // The district a building belongs to (its construction district while unfinished), or null.
        private static object DistrictOf(EntityComponent entity)
        {
            var d = entity.GetComponent<DistrictBuilding>();
            return d == null ? null : (object)d.GetDistrictOrConstructionDistrict();
        }

        private static string Label(EntityComponent entity)
        {
            var label = entity.GetComponent<LabeledEntity>();
            return label != null && !string.IsNullOrEmpty(label.DisplayName) ? label.DisplayName : entity.GameObject.name;
        }
    }
}
