using System;
using System.IO;
using Timberborn.GameSaveRuntimeSystem;
using Timberborn.MapStateSystem;
using Timberborn.PlatformUtilities;
using Timberborn.SingletonSystem;
using Timberborn.TimeSystem;

namespace TimberbornCityHeatMap
{
    // Owns the heat grid of the loaded game: sized from the real map on load, decayed in game time, exported on unload.
    public sealed class HeatMapService : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        // Decay is applied in steps of at least this many game hours, so the whole grid is not scaled every frame.
        private const float DecayStepHours = 0.25f;

        private readonly MapSize _mapSize;
        private readonly IDayNightCycle _dayNightCycle;
        private readonly GameLoader _gameLoader;
        private float _lastDecayDay;
        private float _lastLiveDecayDay;
        private bool _liveWasOn = true;
        private static string _settlementName, _saveName;

        public HeatMapService(MapSize mapSize, IDayNightCycle dayNightCycle, GameLoader gameLoader)
        {
            _mapSize = mapSize;
            _dayNightCycle = dayNightCycle;
            _gameLoader = gameLoader;
        }

        public void Load()
        {
            var size = _mapSize.TotalSize;
            Background.NewGeneration();
            Recorder.Start(new HeatGrid(size.x, size.y), new LiveGrid(size.x, size.y));
            _lastDecayDay = _dayNightCycle.PartialDayNumber;
            _lastLiveDecayDay = _dayNightCycle.PartialDayNumber;
            _settlementName = _saveName = null;
            try
            {
                // The save this game was loaded from; null for a new game (exports then fall back to "heatmap").
                var save = _gameLoader.LoadedSave;
                _settlementName = save?.SettlementReference?.SettlementName;
                _saveName = save?.SaveName;
            }
            catch (Exception e) { Log.Warning("Save name unavailable: " + e.Message); }
            Log.Info($"Recording on a {size.x}x{size.y} map" + (Recorder.Error != null ? " (" + Recorder.Error + ")" : "") + $", live grid {Recorder.Live.Bytes / 1024} KiB.");
        }

        public void UpdateSingleton()
        {
            var grid = Recorder.Grid;
            if (grid == null) return;
            Background.Tick(UnityEngine.Time.unscaledDeltaTime);
            grid.PollDecay();
            Recorder.Live?.PollDecay();
            var day = _dayNightCycle.PartialDayNumber;
            var elapsedHours = (day - _lastDecayDay) * 24f;
            if (HeatSettings.DecayHalfLifeHours <= 0 || elapsedHours < 0) _lastDecayDay = day;
            else if (elapsedHours >= DecayStepHours)
            {
                var factor = HeatGrid.DecayFactor(elapsedHours, HeatSettings.DecayHalfLifeHours);
                // Busy with the last pass: try again next frame, with the longer elapsed time.
                if (grid.StartDecay(factor))
                {
                    Recorder.Walkers.Scale(factor);
                    _lastDecayDay = day;
                }
            }
            var live = Recorder.Live;
            var liveOn = HeatSettings.On(Measure.Live);
            // Back on after a pause: the old last hour is stale, start it again.
            if (liveOn && !_liveWasOn) live?.Clear();
            _liveWasOn = liveOn;
            if (!liveOn) _lastLiveDecayDay = day;
            else if (live != null)
            {
                var liveElapsed = (day - _lastLiveDecayDay) * 24f;
                if (liveElapsed < 0) _lastLiveDecayDay = day;
                else if (liveElapsed >= DecayStepHours && live.StartDecay(liveElapsed)) _lastLiveDecayDay = day;
            }
        }

        public void Unload()
        {
            // A decay pass still on the worker is waited for (at most 100 ms) or finished here, so the export has it.
            Recorder.Grid?.CompleteDecay(100);
            Recorder.Live?.CompleteDecay(100);
            Log.Info("Summary: " + Recorder.Report());
            if (Recorder.HookTiming) Log.Info(Recorder.HookTimingReport() + "\n" + Background.TimingReport());
            Log.Info(Background.ShadowReport());
            Background.ClearShadowCounts();
            try { Export(); }
            catch (Exception e) { Log.Warning("Export failed: " + e.Message); }
            var still = Background.Shutdown(100);
            if (still > 0) Log.Warning(still + " background job(s) still running at unload; their results are dropped.");
            Recorder.Stop();
        }

        public static void Reset()
        {
            Recorder.DropPending();
            Background.NewGeneration();
            Recorder.Grid?.Clear();
            Recorder.Live?.Clear();
            Recorder.Walkers.Clear();
            Recorder.ResetCounters();
        }

        // Writes <settlement>-<save>-<timestamp>-movement.csv (heatmap-<timestamp> without a save name) and one HTML
        // page per layer group to Documents\Timberborn\Maps. Returns the CSV path, or null when nothing was recorded.
        public static string Export()
        {
            Recorder.FlushAll();
            var grid = Recorder.Grid;
            if (grid == null || grid.Total(HeatGrid.WalkSeconds) + grid.Total(HeatGrid.ZiplineSeconds) + grid.Total(HeatGrid.TubeSeconds) <= 0) return null;
            var folder = Path.Combine(UserDataFolder.Folder, "Maps");
            Directory.CreateDirectory(folder);
            var stem = Path.Combine(folder, ExportNames.Stem(_settlementName, _saveName, DateTime.Now));
            using (var writer = new StreamWriter(stem + "-movement.csv")) grid.WriteCsv(writer);
            foreach (var (page, layers) in HeatHtml.Pages)
                File.WriteAllText(stem + "-" + page + ".html", HeatHtml.Build(grid, "Better Heat Map: " + page, layers));
            var coverage = CoverageService.Current;
            if (coverage != null) File.WriteAllText(stem + "-coverage.html", HeatHtml.BuildCoverage(coverage, "Better Heat Map: coverage"));
            Log.Info("Exported " + stem + "-movement.csv");
            return stem + "-movement.csv";
        }
    }
}
