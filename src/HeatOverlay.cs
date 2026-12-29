using System;
using System.Collections.Generic;
using Timberborn.PathSystem;
using Timberborn.Rendering;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // In-world heat tiles for the panel's layer, shown only while the panel is open (HeatOverlay.Visible) and rebuilt at
    // most once a second. Colours come in bands, one game AreaTileDrawer per band: the drawer the game uses for its own
    // range previews, so tile placement and levels are the game's. 8 bands along the shared cold-to-hot scale
    // (blue low to red high, HeatView.ColdHot); alpha is the opacity setting. Also keeps the road mask, the "build a road here" spots and
    // the zipline time-saved total that the panel shows.
    public sealed class HeatOverlay : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        internal const int Bands = 8, SpotCount = 20, SpotSpacing = 4, Drawers = Bands * 2; // second set: the same scale faded, for paused construction sites
        private const float PausedAlpha = 0.35f;
        private const float RefreshSeconds = 1f, RoadRefreshSeconds = 5f;

        public static bool Visible;
        public static List<HeatSpot> Spots { get; private set; } = new List<HeatSpot>();
        public static double SavedHours { get; private set; }
        public static float WalkSpeed { get; private set; }

        private readonly AreaTileDrawerFactory _drawerFactory;
        private readonly IPathService _pathService;
        private readonly List<Vector3Int>[] _cells = new List<Vector3Int>[Drawers];
        private AreaTileDrawer[] _drawers;
        private GameObject _root;
        private int _opacity = -1;
        private float _nextRefresh, _nextRoads;
        private bool _shown, _failed;
        private HeatView _roadsView;
        private CoverageResult _drawnCoverage;
        private int _drawnVersion = -1;
        private HeatView _drawnView;

        // The scan (walk speed, saved hours, spots, cell bands) runs on the background thread over a copy of the grid
        // layers it reads; the drawers stay on the main thread.
        private sealed class OverlayFrame
        {
            internal float WalkSpeed;
            internal double SavedHours;
            internal List<HeatSpot> Spots;
            internal List<Vector3Int>[] Cells;
            internal HeatView View;
        }

        private BackgroundJob<OverlayFrame> _job = new BackgroundJob<OverlayFrame>("world overlay");
        private readonly List<Vector3Int>[] _back = new List<Vector3Int>[Drawers];
        private HeatGrid _shadow;
        private static readonly int[] SpeedLayers = { HeatGrid.WalkSeconds, HeatGrid.WalkMetres, HeatGrid.ZiplineSeconds, HeatGrid.ZiplineMetres };

        public HeatOverlay(AreaTileDrawerFactory drawerFactory, IPathService pathService)
        {
            _drawerFactory = drawerFactory;
            _pathService = pathService;
        }

        public void Load()
        {
            if (_job == null) _job = new BackgroundJob<OverlayFrame>("world overlay");
            for (var k = 0; k < _cells.Length; k++) { _cells[k] = new List<Vector3Int>(); _back[k] = new List<Vector3Int>(); }
        }

        public void Unload()
        {
            Visible = false;
            DestroyDrawers();
            Spots = new List<HeatSpot>();
            _shadow = null;
            _job = null;
        }

        public void UpdateSingleton()
        {
            if (_job == null) return;   // unloaded
            var grid = Recorder.Grid;
            // A switched-off measure draws nothing and scans nothing.
            if (!Visible || grid == null || _failed || !HeatView.ModeOn(HeatView.Current.Mode))
            {
                if (_shown) Hide();
                return;
            }
            try
            {
                var begin = _job.Begin();
                try { TakeOverlay(); }
                finally { _job.End(begin); }
                if (Time.unscaledTime < _nextRefresh) return;
                _nextRefresh = Time.unscaledTime + RefreshSeconds;
                // Skip when the grid and layer are unchanged (coverage keeps its own check on the result), and while
                // the last scan still runs (tried again next second).
                var view = HeatView.Current;
                if (_shown && view.Mode != HeatMode.Coverage && grid.Version == _drawnVersion && view.Equals(_drawnView)) return;
                if (_job.Running) return;
                _drawnVersion = grid.Version;
                _drawnView = view;
                begin = _job.Begin();
                try { Refresh(grid); }
                finally { _job.End(begin); }
            }
            catch (Exception e)
            {
                // Reported once; the panel, Better Maps and recording keep working without the world tiles.
                _failed = true;
                Log.Warning("World overlay turned off after an error: " + e);
                DestroyDrawers();
            }
        }

        private void Refresh(HeatGrid grid)
        {
            var view = HeatView.Current;
            if (view.Mode == HeatMode.RoadSpots && (Time.unscaledTime >= _nextRoads || !view.Equals(_roadsView))) RefreshRoads(grid);
            EnsureDrawers();
            var coverage = view.Mode == HeatMode.Coverage;
            if (coverage) RefreshCoverage();
            else _drawnCoverage = null;

            var layers = new List<int>(SpeedLayers);
            layers.AddRange(view.Layers());
            var copy = _shadow = grid.CopyTo(_shadow, layers, view.Mode == HeatMode.RoadSpots, false, HeatSettings.On(Measure.ReuseCopy));
            var cells = coverage ? null : _back;
            if (_job.Start(() => Scan(copy, view, cells), grid.Version)) TakeOverlay();
        }

        // Any thread: reads only `grid` (a copy) and writes only `cells`.
        private static OverlayFrame Scan(HeatGrid grid, HeatView view, List<Vector3Int>[] cells)
        {
            var f = new OverlayFrame { View = view, Cells = cells };
            f.WalkSpeed = grid.AverageWalkSpeed();
            f.SavedHours = HeatView.SavedHours(grid, f.WalkSpeed);
            f.Spots = view.Mode == HeatMode.RoadSpots || view.Mode == HeatMode.Bottlenecks
                ? view.TopSpots(grid, SpotCount, SpotSpacing, f.WalkSpeed) : null;
            if (cells == null) return f;
            foreach (var list in cells) list.Clear();
            var max = view.Max(grid, f.WalkSpeed);
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var value = view.Value(grid, i, f.WalkSpeed);
                var height = grid.HeightAt(i);
                if (value <= 0 || height < 0) continue;
                var band = Math.Min(Bands - 1, (int)(HeatView.Intensity(value, max) * Bands));
                cells[band].Add(new Vector3Int(i % grid.Width, i / grid.Width, height));
            }
            return f;
        }

        // Main thread: a finished scan becomes what the panel shows and the drawers draw.
        private void TakeOverlay()
        {
            if (_job == null || !_job.TryTake(out var f, out _)) return;
            WalkSpeed = HeatView.WalkSpeed = f.WalkSpeed;
            SavedHours = f.SavedHours;
            if (f.Spots != null) Spots = f.Spots;
            else if (Spots.Count > 0) Spots = new List<HeatSpot>();
            // Drawn only if the overlay still shows this view; copied, so the next scan can refill the back lists.
            if (f.Cells == null || !Visible || _drawers == null || !f.View.Equals(HeatView.Current)) return;
            for (var k = 0; k < _cells.Length; k++)
            {
                _cells[k].Clear();
                _cells[k].AddRange(f.Cells[k]);
            }
            ShowCells();
        }

        // Coverage on the same scale: tiles inside a range blue (fine), targets outside every range red (work
        // missed). Redrawn only when CoverageService computes a new result (the panel asks for one), not every second.
        private void RefreshCoverage()
        {
            var r = CoverageService.Current;
            if (_shown && ReferenceEquals(r, _drawnCoverage)) return;
            _drawnCoverage = r;
            foreach (var list in _cells) list.Clear();
            if (r != null)
            {
                foreach (var t in r.Covered) _cells[0].Add(new Vector3Int(t.X, t.Y, t.Z));
                if (r.Travel)
                    // Travel distance: each target on the scale, near blue to red beyond the comfortable distance.
                    for (var k = 0; k < r.Targets.Count; k++)
                        _cells[(r.TargetPaused[k] ? Bands : 0) + Math.Min(Bands - 1, (int)(r.TargetHeat[k] * Bands))].Add(new Vector3Int(r.Targets[k].X, r.Targets[k].Y, r.Targets[k].Z));
                else
                    foreach (var t in r.Uncovered) _cells[Bands - 1].Add(new Vector3Int(t.X, t.Y, t.Z));
            }
            ShowCells();
        }

        private void ShowCells()
        {
            for (var k = 0; k < _drawers.Length; k++)
            {
                _drawers[k].UpdateArea(_cells[k]);
                _drawers[k].ShowAllTiles();
            }
            _shown = true;
        }

        // [H] A walker on a path stands inside the path's block, so IsPath at (x, y, recorded height) tells road tiles.
        private void RefreshRoads(HeatGrid grid)
        {
            _nextRoads = Time.unscaledTime + RoadRefreshSeconds;
            _roadsView = HeatView.Current;
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var height = grid.HeightAt(i);
                if (height < 0 || grid.Get(HeatGrid.WalkSeconds, i) <= 0) continue;
                grid.SetRoad(i, _pathService.IsPath(new Vector3Int(i % grid.Width, i / grid.Width, height)));
            }
        }

        private void EnsureDrawers()
        {
            if (_drawers != null && _opacity == HeatSettings.TileOpacity) return;
            DestroyDrawers();
            _opacity = HeatSettings.TileOpacity;
            _root = new GameObject("CityHeatMapOverlay");
            _drawers = new AreaTileDrawer[Drawers];
            for (var k = 0; k < _drawers.Length; k++) _drawers[k] = _drawerFactory.Create(BandColour(k % Bands, (k < Bands ? 1f : PausedAlpha) * _opacity / 100f), _root);
        }

        // Band k of the shared cold-to-hot scale (0 blue ... Bands-1 red).
        internal static Color BandColour(int k, float alpha)
        {
            HeatView.ColdHot(k / (float)(Bands - 1), out var r, out var g, out var b);
            return new Color(r, g, b, alpha);
        }

        private void Hide()
        {
            if (_drawers != null) foreach (var d in _drawers) d.HideAllTiles();
            _shown = false;
            Spots = new List<HeatSpot>();
        }

        private void DestroyDrawers()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _drawers = null;
            _drawnCoverage = null;
            _shown = false;
        }
    }
}
