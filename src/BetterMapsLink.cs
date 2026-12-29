using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Timberborn.GameFactionSystem;
using Timberborn.AssetSystem;
using Timberborn.Localization;
using Timberborn.PathSystem;
using Timberborn.SingletonSystem;
using TimberbornBetterMaps;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // All Better Maps API usage stays here. Registration is behind a JIT boundary so a changed
    // member can be caught by Load before it disrupts loading the rest of the game.
    public sealed class BetterMapsLink : ILoadableSingleton, IUnloadableSingleton
    {
        internal const string TrafficId = "cityheatmap.traffic";
        private readonly ILoc _loc;
        private readonly IAssetLoader _assets;
        private readonly CharacterTracker _tracker;
        private readonly IPathService _paths;
        private readonly FactionService _factionService;
        private string _factionId;
        private bool _registeredLive;
        private readonly List<string> _ids = new List<string>();
        private readonly MapScreens<CharacterTracker.Tracked> _screens = new MapScreens<CharacterTracker.Tracked>();

        private struct Ring
        {
            internal Vector2 Position;
            internal float Value;
        }

        private sealed class Layer
        {
            internal readonly MapValues Values = new MapValues();
            internal readonly bool HasFlowWorst, HasHomes;
            internal bool Now = true, Flow, Worst;
            internal int Homes;
            internal float NextRoads;
            internal Ring[] Rings = Array.Empty<Ring>();
            internal List<FlowMark> Flows = new List<FlowMark>();
            // The values version the last job was started for: the same again starts none.
            internal int Started = int.MinValue;

            internal Layer(bool flowWorst, bool homes)
            {
                HasFlowWorst = flowWorst;
                HasHomes = homes;
                Flow = flowWorst;
            }
        }

        public BetterMapsLink(ILoc loc, CharacterTracker tracker, IPathService paths, FactionService factionService, IAssetLoader assets)
        {
            _loc = loc;
            _tracker = tracker;
            _paths = paths;
            _factionService = factionService;
            _assets = assets;
        }

        public bool AnyOnScreen => _screens.Any;

        // One map job at a time (one map is prepared at a time). It reads only the copies below, made in Prepare.
        private sealed class MapFrame
        {
            internal Layer Layer;
            internal int Width, Height;
            internal float[] Buffer;
            internal float Max;
            internal int[] Rings;
            internal List<FlowMark> Flows;
        }

        private BackgroundJob<MapFrame> _mapJob = new BackgroundJob<MapFrame>("map values");
        private MapFrame _mapCheck;   // main-thread result of a checked run, made from the same copies when it started
        private HeatGrid _shadow;
        private LiveGrid _liveShadow;
        private static readonly int[] FlowLayers = { HeatGrid.WalkMetres, HeatGrid.ZiplineMetres, HeatGrid.TubeMetres };
        private static readonly int[] TubeLayer = { HeatGrid.TubeSeconds };

        public void Load()
        {
            if (_mapJob == null) _mapJob = new BackgroundJob<MapFrame>("map values");
            _factionId = null;
            try { _factionId = _factionService?.Current?.Id; }
            catch { _factionId = null; }
            try { Register(); }
            catch (Exception e)
            {
                Log.Warning("Better Maps registration unavailable. " + e);
                Unload();
                return;
            }
            try { RegisterSettings(); }
            catch (Exception e) { Log.Warning("Better Maps gear switches unavailable (needs Better Maps 0.2.2.0). " + e.Message); }
            HeatSettings.Changed += OnSettingsChanged;
        }

        // The Now option is added with the map, so a Live view switch registers the maps again without it.
        private void OnSettingsChanged()
        {
            if (HeatSettings.On(Measure.Live) == _registeredLive) return;
            RemoveAll();
            try { Register(); }
            catch (Exception e) { Log.Warning("Better Maps registration failed after a switch change. " + e); RemoveAll(); }
        }

        public void Unload()
        {
            HeatSettings.Changed -= OnSettingsChanged;
            RemoveAll();
            _screens.Clear();
            _shadow = null;
            _liveShadow = null;
            _mapJob = null;
            _mapCheck = null;
        }

        private void RemoveAll()
        {
            foreach (var id in _ids)
            {
                try { Remove(id); }
                catch (Exception e) { Log.Warning("Better Maps removal failed for " + id + ". " + e); }
            }
            _ids.Clear();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Remove(string id) => Maps.Remove(id);

        // The measure switches in the maps' gear part, through the same settings as the panel and Mod Settings (the
        // panel toggle event saves them). Better Maps drops them when the game is left.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RegisterSettings()
        {
            foreach (var m in HeatSettings.Switches)
            {
                var measure = m;
                Maps.AddSetting(MapGroup, T("Gear." + measure), T("Measure." + measure + "Tooltip"),
                    () => HeatSettings.IsSet(measure), () => HeatSettings.SetMeasure(measure, !HeatSettings.IsSet(measure)),
                    () => HeatSettings.CanChange(measure));
            }
        }

        internal const string MapGroup = "Better Heat Map";

        internal void Track(CharacterTracker.Tracked tracked) => _screens.Tracked = tracked;

        internal void Show(string id, bool big = true)
        {
            var tracked = _screens.Tracked;
            try
            {
                ShowMap(id, big);
                // Switching maps can send the old map's OnScreen(false) before the new map opens.
                _screens.Tracked = tracked;
            }
            catch (Exception e) { Log.Warning("Better Maps could not show " + id + ". " + e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ShowMap(string id, bool big) => Maps.Show(id, big);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Register()
        {
            _registeredLive = HeatSettings.On(Measure.Live);
            Add(TrafficId, Name(TrafficId), new HeatView(HeatMode.Traffic, -1), LiveGrid.Traffic);
            Add("cityheatmap.zipline", Name("cityheatmap.zipline"), new HeatView(HeatMode.Zipline, -1), LiveGrid.Zipline);
            Add("cityheatmap.tube", Name("cityheatmap.tube"), null, LiveGrid.Tube);
            Add("cityheatmap.slow", Name("cityheatmap.slow"), new HeatView(HeatMode.Bottlenecks, -1), LiveGrid.Slow);
            Add("cityheatmap.walking", Name("cityheatmap.walking"), new HeatView(HeatMode.Walking, -1));
            Add("cityheatmap.roadspots", Name("cityheatmap.roadspots"), new HeatView(HeatMode.RoadSpots, -1));
            Add("cityheatmap.ziplineimpact", Name("cityheatmap.ziplineimpact"), new HeatView(HeatMode.ZiplineImpact, -1));
            Add("cityheatmap.tasks", Name("cityheatmap.tasks"), new HeatView(HeatMode.ByTask, -1));
            for (var task = 0; task < TaskGroups.Count; task++)
                Add("cityheatmap.task." + TaskGroups.Names[task], Name("cityheatmap.task." + TaskGroups.Names[task]), new HeatView(HeatMode.ByTask, task));
        }

        private void Add(string id, string name, HeatView view, int liveLayer = -1)
        {
            var layer = new Layer(id == TrafficId || id == "cityheatmap.walking" || id == "cityheatmap.slow", id == TrafficId);
            var values = layer.Values;
            var live = liveLayer >= 0 && _registeredLive;
            bool UseLive() => live && layer.Now && HeatSettings.On(Measure.Live);
            // Value reads only the buffer Install put in place during Prepare, so Better Maps may paint on its thread.
            var map = new LiveMap(id, MapGroup, name, at => values.At(at.x, at.y))
            {
                AnyThread = true,
                RefreshSeconds = 0.5f,
                Icon = IconFor(id),
                LowText = T("Panel.Low"),
                HighText = T("Panel.High"),
                Description = T(live ? "Maps.LiveDescription" : "Maps.TotalDescription"),
                // A job finished on the worker changes it too, so a paused game still shows the result.
                Version = () => unchecked(values.Version(UseLive() ? Recorder.Live?.Version ?? 0 : Recorder.Grid?.Version ?? 0) + 7919 * (_mapJob?.Finished ?? 0)),
                Prepare = () =>
                {
                    var job = _mapJob;
                    if (job == null) return;   // unloaded
                    var begin = job.Begin();
                    try { PrepareValues(layer, view, liveLayer, UseLive()); }
                    finally { job.End(begin); }
                },
                Info = () => string.Format(CultureInfo.InvariantCulture, T("Maps.Info"), T(UseLive() ? "Maps.Now" : "Maps.SinceLoading"), values.Max),
                OnScreen = on =>
                {
                    if (on) { _screens.OnScreen(id, true); DisplaySpeed(); }
                    else
                    {
                        _screens.OnScreen(id, false);
                    }
                },
                Marks = marks => DrawMarks(marks, layer, view, liveLayer),
            };
            // Availability follows the faction and the measure switches, never recorded rides; Better Maps polls it.
            var faction = liveLayer == LiveGrid.Tube ? "Folktails"
                : liveLayer == LiveGrid.Zipline || view?.Mode == HeatMode.ZiplineImpact ? "IronTeeth" : null;
            map.Available = () => Recorder.Grid != null && (faction == null || _factionId != faction)
                && (view == null ? HeatSettings.On(Measure.Rides) : HeatView.ModeOn(view.Mode));
            void Changed() { values.OptionChanged(); Maps.Refresh(id); }
            if (live)
                map.AddOption(T("Maps.Source"), T("Maps.SourceTooltip"), () => layer.Now, () => { layer.Now = !layer.Now; Changed(); });
            if (layer.HasFlowWorst)
                map.AddOption(T("Maps.Flow"), T("Maps.FlowTooltip"), () => layer.Flow, () => { layer.Flow = !layer.Flow; Changed(); });
            if (layer.HasHomes)
                map.AddOption(T("Maps.Homes"), T("Maps.HomesTooltip"), () => layer.Homes != 0, () => { layer.Homes = (layer.Homes + 1) % 5; Changed(); });
            if (layer.HasFlowWorst)
                map.AddOption(T("Maps.Worst"), T("Maps.WorstTooltip"), () => layer.Worst, () => { layer.Worst = !layer.Worst; Changed(); });
            _ids.Add(id); // Include even a partially successful Add in cleanup.
            Maps.Add(map);
        }

        // Main thread, in Better Maps' Prepare (never while a map paints). Copies what this map reads into the shadow
        // grids and starts one job; the switch off runs the same job inline, so both paths give the same values.
        private void PrepareValues(Layer layer, HeatView view, int liveLayer, bool useLive)
        {
            var values = layer.Values;
            TakeMap();
            var grid = Recorder.Grid;
            if (grid == null)
            {
                values.Copy(0, 0, _ => 0f);
                layer.Rings = Array.Empty<Ring>();
                layer.Flows = new List<FlowMark>();
                layer.Started = int.MinValue;
                return;
            }
            DisplaySpeed();
            if (view?.Mode == HeatMode.RoadSpots && HeatSettings.On(Measure.Roads) && Time.unscaledTime >= layer.NextRoads)
            {
                layer.NextRoads = Time.unscaledTime + 5f;
                for (var i = 0; i < grid.Width * grid.Height; i++)
                {
                    var height = grid.HeightAt(i);
                    if (height >= 0 && grid.Get(HeatGrid.WalkSeconds, i) > 0)
                        grid.SetRoad(i, _paths.IsPath(new Vector3Int(i % grid.Width, i / grid.Width, height)));
                }
            }
            var live = useLive ? Recorder.Live : null;
            var key = values.Version(useLive ? live?.Version ?? 0 : grid.Version);
            if (key == layer.Started || _mapJob.Running) return;

            var rings = liveLayer == LiveGrid.Slow || view?.Mode == HeatMode.RoadSpots;
            var flows = layer.HasFlowWorst && layer.Flow;
            var walkSpeed = HeatView.WalkSpeed;
            ILiveHeat liveCopy = null;
            if (live != null) liveCopy = _liveShadow = live.CopyTo(_liveShadow, HeatSettings.On(Measure.ReuseCopy));
            HeatGrid copy = null;
            if (!useLive || flows)
            {
                var layers = new List<int>(view != null ? view.Layers() : TubeLayer);
                if (flows) layers.AddRange(FlowLayers);
                copy = _shadow = grid.CopyTo(_shadow, layers, view?.Mode == HeatMode.RoadSpots, flows, HeatSettings.On(Measure.ReuseCopy));
            }
            int w = grid.Width, h = grid.Height;
            var buffer = values.Spare(w * h);
            MapFrame Make(float[] into)
            {
                var frame = new MapFrame { Layer = layer, Width = w, Height = h, Buffer = into };
                frame.Max = MapValues.Fill(into, useLive
                    ? (Func<int, float>)(i => liveCopy?.Value(liveLayer, i % w, i / w) ?? 0f)
                    : view != null ? i => view.Value(copy, i, walkSpeed) : (Func<int, float>)(i => copy.Get(HeatGrid.TubeSeconds, i)));
                frame.Rings = rings ? MapValues.TopSpaced(into, w, HeatOverlay.SpotCount, HeatOverlay.SpotSpacing,
                    Math.Max(64, HeatOverlay.SpotCount * 8)) : Array.Empty<int>();
                frame.Flows = flows ? BigMapModel.FlowMarks(copy, HeatHtml.FlowBlock, HeatHtml.FlowCount) : new List<FlowMark>();
                return frame;
            }
            // A checked run: the main-thread result is made now, from the same copies and view, before the worker starts.
            var check = _mapJob.ShadowNext ? Make(new float[w * h]) : null;
            var started = _mapJob.Start(() => Make(buffer), key);
            if (!started) return;
            _mapCheck = check;
            layer.Started = key;
            TakeMap();
        }

        // Main thread: a finished map job becomes what its map draws.
        private void TakeMap()
        {
            if (_mapJob == null || !_mapJob.TryTake(out var frame, out _)) return;
            var check = _mapCheck;
            _mapCheck = null;
            if (_mapJob.ShadowDue && check != null && !Background.Shadow(_mapJob.Name,
                    MapValues.FrameDiff(frame.Buffer, frame.Max, frame.Rings, frame.Flows, check.Buffer, check.Max, check.Rings, check.Flows)))
                frame = check;
            var layer = frame.Layer;
            layer.Values.Install(frame.Width, frame.Height, frame.Buffer, frame.Max);
            if (layer.Rings.Length != frame.Rings.Length) layer.Rings = new Ring[frame.Rings.Length];
            for (var r = 0; r < frame.Rings.Length; r++)
            {
                var i = frame.Rings[r];
                layer.Rings[r] = new Ring { Position = Centre(i % frame.Width, i / frame.Width), Value = frame.Buffer[i] };
            }
            layer.Flows = frame.Flows;
        }

        // Display-only: never called by the recorder or the decay loop while maps are hidden.
        private void DisplaySpeed()
        {
            if (!AnyOnScreen) return;
            var grid = Recorder.Grid;
            if (grid == null) return;
            HeatView.WalkSpeed = grid.AverageWalkSpeed();
            Recorder.Live?.SetWalkSpeed(HeatView.WalkSpeed);
        }

        private void DrawMarks(MapMarks marks, Layer layer, HeatView view, int liveLayer)
        {
            var grid = Recorder.Grid;
            if (grid == null) return;
            if (marks.Big && layer.HasFlowWorst && layer.Flow)
                foreach (var flow in layer.Flows)
                    marks.Arrow(Centre(Math.Min(grid.Width - 1, flow.X), Math.Min(grid.Height - 1, flow.Y)), flow.Angle,
                        HeatHtml.FlowBlock * 0.9f * (0.4f + 0.6f * flow.Strength), flow.TwoWay);

            // Homes and worst commutes come from the City job's last result (computed from a snapshot of the tracker).
            var city = (layer.HasHomes && layer.Homes != 0) || (marks.Big && layer.HasFlowWorst && layer.Worst) ? CityNow() : null;
            if (city != null && layer.HasHomes && layer.Homes != 0)
            {
                var homes = layer.Homes == 1 ? city.Commutes : CityModel.HomeNeeds(city, (NeedCategory)(layer.Homes - 1));
                var max = 0f;
                foreach (var home in homes) max = Math.Max(max, home.Item2);
                for (var k = 0; k < homes.Count && k < 4000; k++)
                    marks.Dot(Centre(city.HomeX[homes[k].Item1], city.HomeY[homes[k].Item1]), Colour(max > 0 ? homes[k].Item2 / max : 0f), 8f);
            }

            if (city != null && marks.Big && layer.HasFlowWorst && layer.Worst)
                foreach (var worst in city.Worst)
                {
                    var t = _tracker.CityRow(worst.Row);
                    if (t != null && CharacterTracker.TileOf(t.Dweller != null ? t.Dweller.Home : null, out var hx, out var hy)
                        && CharacterTracker.TileOf(t.Worker != null ? t.Worker.Workplace : null, out var wx, out var wy))
                        marks.Line(Centre(hx, hy), Centre(wx, wy), Color.yellow, 2f);
                }

            if (liveLayer == LiveGrid.Slow || view?.Mode == HeatMode.RoadSpots)
                foreach (var ring in layer.Rings)
                    marks.Ring(ring.Position, Colour(ring.Value), 8f);

            if (_screens.Tracked == null || !_tracker.IsTracked(_screens.Tracked)) return;
            foreach (var trip in _screens.Tracked.Log.Trips())
                marks.Line(Centre(trip.FromX, trip.FromY), Centre(trip.ToX, trip.ToY), Color.yellow, 3f);
            if (CharacterTracker.TileOf(_screens.Tracked.Dweller != null ? _screens.Tracked.Dweller.Home : null, out var homeX, out var homeY))
                marks.Ring(Centre(homeX, homeY), new Color(0.3f, 0.6f, 1f), 12f);
            if (CharacterTracker.TileOf(_screens.Tracked.Worker != null ? _screens.Tracked.Worker.Workplace : null, out var workX, out var workY))
                marks.Ring(Centre(workX, workY), new Color(1f, 0.3f, 0.2f), 12f);
            var position = _screens.Tracked.Character.Transform.position;
            marks.Ring(Centre(Mathf.FloorToInt(position.x), Mathf.FloorToInt(position.z)), Color.yellow, 10f);
        }

        private CityResult CityNow()
        {
            _tracker.RequestCity(T("City.NoDistrict"));
            return _tracker.City;
        }

        // Texts keep "\n" escapes in the CSV; Better Maps tooltips need real line breaks.
        private string T(string key) => _loc.T("CityHeatMap." + key).Replace("\\n", "\n");
        // Short names: the toolbar shows a map's first two letters when it has no icon (unique per language, tested).
        // Toolbar picture: Sprites/CityHeatMap/<id without "cityheatmap.", dots as dashes>.png. Missing = null (letters).
        private Sprite IconFor(string id)
        {
            try { return _assets.LoadSafe<Sprite>("Sprites/CityHeatMap/" + id.Substring("cityheatmap.".Length).Replace('.', '-')); }
            catch (Exception e) { Log.Warning("Icon missing for " + id + ". " + e.Message); return null; }
        }

        private string Name(string id) => T("Maps.Name." + id.Substring("cityheatmap.".Length));
        private static Vector2 Centre(float x, float y) => new Vector2(x + 0.5f, y + 0.5f);
        private static Color Colour(float intensity)
        {
            HeatView.ColdHot(intensity, out var r, out var g, out var b);
            return new Color(r, g, b, 0.95f);
        }
    }
}
