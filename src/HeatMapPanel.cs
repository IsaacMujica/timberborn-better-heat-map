using System;
using System.Collections.Generic;
using Timberborn.CameraSystem;
using Timberborn.InputSystem;
using Timberborn.Localization;
using Timberborn.SingletonSystem;
using Timberborn.UILayoutSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace TimberbornCityHeatMap
{
    // Small in-game panel (top right): layer chips (all traffic, walking, zipline, by task), task chips for the by-task
    // layer, Reset and Export. A "Heat" button and the key binding (default Ctrl+Shift+H) open and close it.
    // While open, the selected layer is also drawn on world tiles.
    // Code-built UI Toolkit elements with inline styles, as in Settlement Stats.
    public sealed class HeatMapPanel : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton, IInputProcessor
    {
        internal const string ToggleKey = "LocalAI.CityHeatMap.TogglePanel";
        private const float StatusRefreshSeconds = 1f;

        private static readonly Color Text = new Color(0.93f, 0.89f, 0.78f);
        private static readonly Color Muted = new Color(0.70f, 0.66f, 0.56f);
        private static readonly Color ChipOn = new Color(0.30f, 0.42f, 0.24f);
        private static readonly Color ChipOff = new Color(0.20f, 0.18f, 0.15f);
        private static readonly Color Border = new Color(0.80f, 0.68f, 0.40f, 0.45f);

        private readonly UILayout _uiLayout;
        private readonly InputService _inputService;
        private readonly ILoc _loc;
        private readonly CameraService _cameraService;
        private readonly BetterMapsLink _maps;
        private readonly List<Button> _spotButtons = new List<Button>();
        private readonly List<(Button Button, HeatMode Mode)> _modeChips = new List<(Button, HeatMode)>();
        private readonly List<(Button Button, int Task)> _taskChips = new List<(Button, int)>();
        private VisualElement _panel, _taskRow;
        private readonly List<(Button Button, Measure Measure)> _measureChips = new List<(Button, Measure)>();
        private Label _status, _impact, _spotsTitle;
        private VisualElement _spotRow;
        // Coverage layer
        private readonly List<Button> _clusterButtons = new List<Button>();
        private readonly List<(Button Button, string Key)> _typeChips = new List<(Button, string)>();
        private VisualElement _coverageBox, _typeRow, _clusterRow;
        private Label _coverageSummary;
        private Button _whatIfChip;
        private Stepped _radius, _comfortable;

        // − value + chips. A plain SliderInt drew nothing in game run 6 (no game stylesheet for it).
        private sealed class Stepped
        {
            public int value;
            public Button Minus, Plus;
            public Label Shown;
            public void SetEnabled(bool on) { Minus.SetEnabled(on); Plus.SetEnabled(on); }
        }

        private static Stepped Stepper(VisualElement row, int min, int max, int step, int start, Action<int> changed)
        {
            var s = new Stepped { value = start };
            var label = s.Shown = Label(start.ToString(), Text, 13);
            label.style.minWidth = 28;
            label.style.unityTextAlign = TextAnchor.MiddleCenter;
            void Move(int d)
            {
                var v = Mathf.Clamp(s.value + d, min, max);
                if (v == s.value) return;
                s.value = v;
                label.text = v.ToString();
                changed(v);
            }
            s.Minus = Chip("-", () => Move(-step));
            s.Plus = Chip("+", () => Move(step));
            s.Minus.style.minWidth = s.Plus.style.minWidth = 30;
            row.Add(s.Minus);
            row.Add(label);
            row.Add(s.Plus);
            return s;
        }
        private VisualElement _whatIfRow, _travelRow;
        private Button _pausedChip;
        // Walking layer: metres by task and the walkers who moved most.
        private const int WalkerChips = 10;
        private readonly List<Button> _walkerButtons = new List<Button>();
        private readonly int[] _walkerIds = new int[WalkerChips];
        private VisualElement _walkBox;
        private bool _walkHover;
        private float _nextWalkerSort = -1f;
        private const float WalkerSortSeconds = 5f;
        private Label _taskMetres;
        private Stepped _halfLife;
        private string _coverageType;
        private bool _whatIf;
        private float _recomputeAt = -1f;
        private HeatView _view = HeatView.Default;
        private float _nextStatus;

        public HeatMapPanel(UILayout uiLayout, InputService inputService, ILoc loc, CameraService cameraService, BetterMapsLink maps)
        {
            _cameraService = cameraService;
            _maps = maps;
            _uiLayout = uiLayout;
            _inputService = inputService;
            _loc = loc;
        }

        public bool IsOpen => _panel != null && _panel.style.display == DisplayStyle.Flex;
        // UI root shared by the tracking and city summary windows.
        internal VisualElement Root => _panel?.panel?.visualTree;
        internal static Action CityToggle;
        internal static Button MakeChip(string text, Action click) => Chip(text, click);
        internal static void MarkChip(Button button, bool on) => SetChip(button, on);

        public void Load()
        {
            _panel = new VisualElement();
            _panel.style.backgroundColor = new Color(0.10f, 0.09f, 0.07f, 0.92f);
            _panel.style.paddingLeft = _panel.style.paddingRight = 8;
            _panel.style.paddingTop = _panel.style.paddingBottom = 6;
            _panel.style.marginTop = 4;
            _panel.style.minWidth = 300;
            _panel.style.maxWidth = 380;
            // The top-right column has a limited height: without this its children shrink and the rows overlap.
            _panel.style.flexShrink = 0;
            SetBorder(_panel, Border);
            _panel.Add(Label(_loc.T("CityHeatMap.Panel.Title"), Text, 14));

            var modes = Row();
            modes.style.flexWrap = Wrap.Wrap;
            foreach (var (mode, key) in new[] { (HeatMode.Traffic, "Traffic"), (HeatMode.Walking, "Walking"), (HeatMode.Zipline, "Zipline"), (HeatMode.ByTask, "ByTask"), (HeatMode.RoadSpots, "RoadSpots"), (HeatMode.ZiplineImpact, "ZiplineImpact"), (HeatMode.Coverage, "Coverage"), (HeatMode.Bottlenecks, "Bottlenecks") })
            {
                var chip = Chip(_loc.T("CityHeatMap.Panel." + key), () => Select(new HeatView(mode, _view.Task)));
                _modeChips.Add((chip, mode));
                modes.Add(chip);
            }
            _panel.Add(modes);

            // Legend of the shared scale (world tiles and exported pages): blue low, red high.
            var legend = Row();
            legend.Add(Label(_loc.T("CityHeatMap.Panel.Low"), Muted, 12));
            for (var k = 0; k < HeatOverlay.Bands; k++)
            {
                var swatch = new VisualElement();
                swatch.style.width = 22;
                swatch.style.height = 10;
                swatch.style.backgroundColor = HeatOverlay.BandColour(k, 1f);
                swatch.style.marginLeft = k == 0 ? 6 : 0;
                legend.Add(swatch);
            }
            var high = Label(_loc.T("CityHeatMap.Panel.High"), Muted, 12);
            high.style.marginLeft = 6;
            legend.Add(high);
            _panel.Add(legend);
            BuildWalkBox();

            _taskRow = Row();
            _taskRow.style.flexWrap = Wrap.Wrap;
            for (var task = HeatView.AllTasks; task < TaskGroups.Count; task++)
            {
                var t = task;
                var chip = Chip(_loc.T("CityHeatMap.Task." + (t == HeatView.AllTasks ? "all" : TaskGroups.Names[t])), () => Select(new HeatView(HeatMode.ByTask, t)));
                _taskChips.Add((chip, t));
                _taskRow.Add(chip);
            }
            _panel.Add(_taskRow);

            // "Build a road here": the busiest off-road tiles; a click moves the camera there.
            _spotsTitle = Label(_loc.T("CityHeatMap.Panel.SpotsTitle"), Muted, 12);
            _panel.Add(_spotsTitle);
            _spotRow = Row();
            _spotRow.style.flexWrap = Wrap.Wrap;
            for (var s = 0; s < HeatOverlay.SpotCount; s++)
            {
                var index = s;
                var chip = Chip(string.Empty, () => LookAt(index));
                _spotButtons.Add(chip);
                _spotRow.Add(chip);
            }
            _panel.Add(_spotRow);
            BuildCoverageBox();

            var actions = Row();
            actions.Add(Chip(_loc.T("CityHeatMap.Panel.Reset"), () => { HeatMapService.Reset(); RefreshStatus(); }));
            actions.Add(Chip(_loc.T("CityHeatMap.Panel.Export"), Export));
            actions.Add(Chip(_loc.T("CityHeatMap.Maps.Open"), () => _maps.Show(BetterMapsLink.TrafficId, big: true)));
            actions.Add(Chip(_loc.T("CityHeatMap.Panel.City"), () => CityToggle?.Invoke()));
            _panel.Add(actions);

            // Same values as the Mod Settings toggles (stored there when Mod Settings is installed).
            // One chip per measure; a chip whose parent measure is off is greyed out.
            var toggles = Row();
            toggles.style.flexWrap = Wrap.Wrap;
            for (var i = 0; i < HeatSettings.MeasureCount; i++)
            {
                var m = (Measure)i;
                var chip = Chip(_loc.T("CityHeatMap.Measure." + m), () => HeatSettings.SetMeasure(m, !HeatSettings.IsSet(m)));
                chip.tooltip = _loc.T("CityHeatMap.Measure." + m + "Tooltip");
                _measureChips.Add((chip, m));
                toggles.Add(chip);
            }
            _panel.Add(toggles);
            var fade = Row();
            fade.Add(Label(_loc.T("CityHeatMap.Panel.HalfLife"), Muted, 12));
            _halfLife = Stepper(fade, 0, 240, 6, HeatSettings.DecayHalfLifeHours, HeatSettings.SetDecayHalfLife);
            _panel.Add(fade);
            HeatSettings.Changed += OnSettingsChanged;
            _status = Label(string.Empty, Muted, 12);
            _status.style.whiteSpace = WhiteSpace.Normal;
            _status.style.maxWidth = 320;
            _panel.Add(_status);
            _impact = Label(string.Empty, Muted, 12);
            _impact.style.whiteSpace = WhiteSpace.Normal;
            _impact.style.maxWidth = 360;
            _panel.Add(_impact);

            _panel.style.display = DisplayStyle.None;
            _uiLayout.AddTopRight(_panel, 50);
            var toggle = Chip(_loc.T("CityHeatMap.Panel.Button"), Toggle);
            toggle.tooltip = _loc.T("CityHeatMap.Panel.ButtonTooltip");
            _uiLayout.AddTopRightButton(toggle, 50);
            _inputService.AddInputProcessor(this);
            Select(HeatView.Default);
            OnSettingsChanged();
        }

        public void Unload()
        {
            HeatSettings.Changed -= OnSettingsChanged;
            _inputService.RemoveInputProcessor(this);
            HeatView.Current = HeatView.Default;
            HeatOverlay.Visible = false;
        }

        // Coverage: building type chips (rebuilt when the layer opens or on Refresh), what-if radius, summary and the
        // biggest groups of targets outside every range.
        private void BuildCoverageBox()
        {
            _coverageBox = new VisualElement();
            _coverageBox.style.flexShrink = 0;
            _coverageBox.Add(Label(_loc.T("CityHeatMap.Panel.CoverageType"), Muted, 12));
            _typeRow = Row();
            _typeRow.style.flexWrap = Wrap.Wrap;
            _coverageBox.Add(_typeRow);
            var controls = _whatIfRow = Row();
            controls.Add(Chip(_loc.T("CityHeatMap.Panel.Refresh"), () => { RebuildTypes(); ComputeCoverage(); }));
            _whatIfChip = Chip(_loc.T("CityHeatMap.Panel.WhatIf"), () => { _whatIf = !_whatIf; ComputeCoverage(); });
            controls.Add(_whatIfChip);
            _radius = Stepper(controls, 3, 60, 3, 15, _ => { if (_whatIf) _recomputeAt = Time.unscaledTime + 0.3f; });
            _coverageBox.Add(controls);
            // Travel distance (builders, haulers, district centres): comfortable walking distance, reclassify only.
            _travelRow = Row();
            _travelRow.Add(Chip(_loc.T("CityHeatMap.Panel.Refresh"), () => { RebuildTypes(); ComputeCoverage(); }));
            _travelRow.Add(Label(_loc.T("CityHeatMap.Panel.Comfortable"), Muted, 12));
            _comfortable = Stepper(_travelRow, 10, 200, 10, 40, v => { TravelService.Instance?.Reclassify(v); RefreshCoverage(); });
            _pausedChip = Chip(_loc.T("CityHeatMap.Panel.IncludePaused"), () => { TravelService.IncludePaused = !TravelService.IncludePaused; ComputeCoverage(); });
            _travelRow.Add(_pausedChip);
            _coverageBox.Add(_travelRow);
            _coverageSummary = Label(string.Empty, Text, 12);
            _coverageSummary.style.whiteSpace = WhiteSpace.Normal;
            _coverageSummary.style.maxWidth = 360;
            _coverageBox.Add(_coverageSummary);
            _coverageBox.Add(Label(_loc.T("CityHeatMap.Panel.ClustersTitle"), Muted, 12));
            _clusterRow = Row();
            _clusterRow.style.flexWrap = Wrap.Wrap;
            for (var k = 0; k < Coverage.ClusterCount; k++)
            {
                var index = k;
                var chip = Chip(string.Empty, () => LookAtCluster(index));
                _clusterButtons.Add(chip);
                _clusterRow.Add(chip);
            }
            _coverageBox.Add(_clusterRow);
            _panel.Add(_coverageBox);
        }

        private void BuildWalkBox()
        {
            _walkBox = new VisualElement();
            _walkBox.style.flexShrink = 0;
            _taskMetres = Label(string.Empty, Text, 12);
            _taskMetres.style.whiteSpace = WhiteSpace.Normal;
            _taskMetres.style.maxWidth = 360;
            _walkBox.Add(_taskMetres);
            _walkBox.Add(Label(_loc.T("CityHeatMap.Panel.TopWalkers"), Muted, 12));
            var row = Row();
            row.style.flexWrap = Wrap.Wrap;
            for (var k = 0; k < WalkerChips; k++)
            {
                var index = k;
                var chip = Chip(string.Empty, () => { if (Recorder.TryWalkerPosition(_walkerIds[index], out var p)) _cameraService.MoveTargetTo(p); });
                _walkerButtons.Add(chip);
                row.Add(chip);
            }
            _walkBox.Add(row);
            // Freeze the list under the pointer so a chip does not change as it is clicked.
            _walkBox.RegisterCallback<PointerEnterEvent>(_ => _walkHover = true);
            _walkBox.RegisterCallback<PointerLeaveEvent>(_ => _walkHover = false);
            _panel.Add(_walkBox);
        }

        private void RefreshWalkers()
        {
            var stats = Recorder.Walkers;
            var parts = new List<string>();
            for (var g = 0; g < TaskGroups.Count; g++)
                if (stats.GroupMetres(g) > 0) parts.Add(_loc.T("CityHeatMap.Task." + TaskGroups.Names[g]) + " " + Metres(stats.GroupMetres(g)));
            _taskMetres.text = _loc.T("CityHeatMap.Panel.TaskMetres") + " " + string.Join(", ", parts);
            if (_walkHover || Time.unscaledTime < _nextWalkerSort) return;
            _nextWalkerSort = Time.unscaledTime + WalkerSortSeconds;
            var top = stats.Top(WalkerChips);
            for (var k = 0; k < _walkerButtons.Count; k++)
            {
                var button = _walkerButtons[k];
                button.style.display = k < top.Count ? DisplayStyle.Flex : DisplayStyle.None;
                if (k >= top.Count) continue;
                _walkerIds[k] = top[k].Id;
                button.text = top[k].Name + ": " + Metres(top[k].Metres);
            }
        }

        private static string Metres(float m) => m < 1000f ? (int)m + " m" : (m / 1000f).ToString("0.0") + " km";

        private void RebuildTypes()
        {
            _typeRow.Clear();
            _typeChips.Clear();
            var service = CoverageService.Instance;
            var types = (HeatSettings.On(Measure.Coverage) ? service?.Types() : null) ?? new List<(string Key, string Name, int Count)>();
            if (TravelService.Instance != null && HeatSettings.On(Measure.Walking)) types.AddRange(TravelService.Instance.Types());
            if (types.Count == 0) _typeRow.Add(Label(_loc.T("CityHeatMap.Panel.CoverageNone"), Muted, 12));
            foreach (var (key, name, count) in types)
            {
                var k = key;
                var chip = Chip(name + " (" + count + ")", () => { _coverageType = k; ComputeCoverage(); });
                _typeChips.Add((chip, k));
                _typeRow.Add(chip);
            }
            if (_coverageType == null || !types.Exists(t => t.Key == _coverageType)) _coverageType = types.Count > 0 ? types[0].Key : null;
        }

        private void ComputeCoverage()
        {
            _recomputeAt = -1f;
            foreach (var (button, key) in _typeChips) SetChip(button, key == _coverageType);
            SetChip(_whatIfChip, _whatIf);
            SetChip(_pausedChip, TravelService.IncludePaused);
            _pausedChip.style.display = _coverageType == TravelService.Builders ? DisplayStyle.Flex : DisplayStyle.None;
            _radius.SetEnabled(_whatIf);
            var travel = IsTravel(_coverageType);
            _whatIfRow.style.display = travel ? DisplayStyle.None : DisplayStyle.Flex;
            _travelRow.style.display = travel ? DisplayStyle.Flex : DisplayStyle.None;
            try
            {
                if (travel) TravelService.Instance?.Start(_coverageType, _comfortable.value);
                else CoverageService.Instance?.Compute(_coverageType, _whatIf ? _radius.value : 0);
            }
            catch (Exception e)
            {
                CoverageService.Clear();
                Log.Warning("Coverage failed: " + e);
                _coverageSummary.text = _loc.T("CityHeatMap.Panel.ExportFailed", e.Message);
                return;
            }
            RefreshCoverage();
        }

        private static bool IsTravel(string key) => key != null && key.StartsWith("travel:", StringComparison.Ordinal);

        private void RefreshCoverage()
        {
            var r = CoverageService.Current;
            var travel = TravelService.Instance;
            if (travel != null && travel.Running) _coverageSummary.text = _loc.T("CityHeatMap.Panel.Computing", travel.Progress);
            else if (r != null && r.Travel)
                _coverageSummary.text = string.Format(_loc.T("CityHeatMap.Panel.TravelSummary"), r.TypeName, r.Buildings, r.Targets.Count, r.Uncovered.Count, r.Comfortable, r.Unreachable)
                    + (r.PausedTargets > 0 || r.OtherDistrict > 0 ? "\n" + string.Format(_loc.T("CityHeatMap.Panel.TravelSites"), r.ActiveTargets, r.PausedTargets, r.OtherDistrict, r.Unreachable) : string.Empty)
                    + (r.Unknown > 0 ? "\n" + string.Format(_loc.T("CityHeatMap.Panel.TravelUnknown"), r.Unknown) : string.Empty);
            else _coverageSummary.text = r == null ? string.Empty
                : string.Format(_loc.T("CityHeatMap.Panel.CoverageSummary"), r.TypeName, r.Buildings, r.Covered.Count, r.Targets.Count, r.Uncovered.Count)
                  + (r.WhatIf ? " " + _loc.T("CityHeatMap.Panel.CoverageWhatIf", r.Radius) : string.Empty);
            var clusters = r?.Clusters ?? new List<HeatSpot>();
            for (var k = 0; k < _clusterButtons.Count; k++)
            {
                var button = _clusterButtons[k];
                button.style.display = k < clusters.Count ? DisplayStyle.Flex : DisplayStyle.None;
                if (k < clusters.Count)
                    button.text = !r.Travel ? _loc.T("CityHeatMap.Panel.Cluster", clusters[k].X, clusters[k].Y, (int)clusters[k].Value)
                        : clusters[k].Value >= Coverage.UnreachableValue
                            ? _loc.T("CityHeatMap.Panel.Cluster", clusters[k].X, clusters[k].Y, _loc.T("CityHeatMap.Panel.NoPath"))
                            : _loc.T("CityHeatMap.Panel.FarCluster", clusters[k].X, clusters[k].Y, (int)clusters[k].Value);
            }
        }

        private void LookAtCluster(int index)
        {
            var clusters = CoverageService.Current?.Clusters;
            if (clusters == null || index >= clusters.Count) return;
            var s = clusters[index];
            _cameraService.MoveTargetTo(new Vector3(s.X + 0.5f, Math.Max(0, s.Height), s.Y + 0.5f));
        }

        public bool ProcessInput()
        {
            if (!_inputService.IsKeyDown(ToggleKey)) return false;
            Toggle();
            return true;
        }

        public void UpdateSingleton()
        {
            if (!IsOpen) return;
            if (_recomputeAt >= 0 && Time.unscaledTime >= _recomputeAt) ComputeCoverage();
            if (Time.unscaledTime < _nextStatus) return;
            // Nothing recorded, decayed or reset since the last refresh, same layer and pause state: skip.
            var grid = Recorder.Grid;
            var key = (grid?.Version ?? -1, _view, HeatSettings.RecordMovement);
            if (_view.Mode != HeatMode.Coverage && key.Equals(_statusKey))
            {
                _nextStatus = Time.unscaledTime + StatusRefreshSeconds;
                return;
            }
            _statusKey = key;
            RefreshStatus();
        }

        private (int, HeatView, bool) _statusKey;

        private void Toggle()
        {
            _panel.style.display = IsOpen ? DisplayStyle.None : DisplayStyle.Flex;
            HeatView.Current = IsOpen ? _view : HeatView.Default;
            HeatOverlay.Visible = IsOpen;
            if (IsOpen && _view.Mode == HeatMode.Coverage) { RebuildTypes(); ComputeCoverage(); }
            if (IsOpen) RefreshStatus();
        }

        private void Select(HeatView view)
        {
            _view = view;
            if (IsOpen) HeatView.Current = view;
            foreach (var (button, mode) in _modeChips) SetChip(button, mode == view.Mode);
            foreach (var (button, task) in _taskChips) SetChip(button, task == view.Task);
            _taskRow.style.display = view.Mode == HeatMode.ByTask ? DisplayStyle.Flex : DisplayStyle.None;
            var spots = view.Mode == HeatMode.RoadSpots || view.Mode == HeatMode.Bottlenecks ? DisplayStyle.Flex : DisplayStyle.None;
            _spotsTitle.text = _loc.T(view.Mode == HeatMode.Bottlenecks ? "CityHeatMap.Panel.BottleneckTitle" : "CityHeatMap.Panel.SpotsTitle");
            _spotsTitle.style.display = _spotRow.style.display = spots;
            _walkBox.style.display = view.Mode == HeatMode.Walking ? DisplayStyle.Flex : DisplayStyle.None;
            if (view.Mode != HeatMode.Walking) _walkHover = false;   // a hidden box gets no PointerLeave
            var coverage = view.Mode == HeatMode.Coverage;
            var opening = coverage && _coverageBox.style.display != DisplayStyle.Flex;
            _coverageBox.style.display = coverage ? DisplayStyle.Flex : DisplayStyle.None;
            // Computed when the layer opens (and on type, radius or Refresh), not on every status tick.
            if (opening && _panel.style.display == DisplayStyle.Flex) { RebuildTypes(); ComputeCoverage(); }
            RefreshStatus();
        }

        private void LookAt(int index)
        {
            var spots = HeatOverlay.Spots;
            if (index >= spots.Count) return;
            var s = spots[index];
            // Unity x is map x, Unity z is map y, Unity y is the level.
            _cameraService.MoveTargetTo(new Vector3(s.X + 0.5f, Math.Max(0, s.Height), s.Y + 0.5f));
        }

        private void RefreshSpots()
        {
            var spots = HeatOverlay.Spots;
            for (var s = 0; s < _spotButtons.Count; s++)
            {
                var button = _spotButtons[s];
                button.style.display = s < spots.Count ? DisplayStyle.Flex : DisplayStyle.None;
                if (s < spots.Count) button.text = _loc.T("CityHeatMap.Panel.Spot", spots[s].X, spots[s].Y, (spots[s].Value / 3600f).ToString("0.0"));
            }
        }

        private void OnSettingsChanged()
        {
            foreach (var (button, m) in _measureChips)
            {
                SetChip(button, HeatSettings.IsSet(m) && HeatSettings.CanChange(m));
                button.SetEnabled(HeatSettings.CanChange(m));
            }
            // Modes of switched-off measures leave the panel; an open one falls back to Traffic.
            foreach (var (button, mode) in _modeChips) button.style.display = HeatView.ModeOn(mode) ? DisplayStyle.Flex : DisplayStyle.None;
            if (!HeatView.ModeOn(_view.Mode) && HeatView.ModeOn(HeatMode.Traffic)) Select(new HeatView(HeatMode.Traffic, _view.Task));
            else if (_view.Mode == HeatMode.Coverage && IsOpen) { RebuildTypes(); ComputeCoverage(); }
            // Mod Settings can change the half-life too.
            _halfLife.value = HeatSettings.DecayHalfLifeHours;
            _halfLife.Shown.text = _halfLife.value.ToString();
            RefreshStatus();
        }

        private void Export()
        {
            try
            {
                var path = HeatMapService.Export();
                _status.text = path == null ? _loc.T("CityHeatMap.Panel.NothingToExport") : _loc.T("CityHeatMap.Panel.Exported", path);
                _nextStatus = Time.unscaledTime + 8f;
            }
            catch (Exception e)
            {
                _status.text = _loc.T("CityHeatMap.Panel.ExportFailed", e.Message);
                Log.Warning("Export failed: " + e);
            }
        }

        private void RefreshStatus()
        {
            if (_status == null) return;
            _nextStatus = Time.unscaledTime + StatusRefreshSeconds;
            var grid = Recorder.Grid;
            if (Recorder.Error != null) { _status.text = Recorder.Error; return; }
            if (grid == null) { _status.text = string.Empty; return; }
            if (_view.Mode == HeatMode.Coverage) { RefreshCoverageStatus(); return; }
            double total = 0;
            var cells = 0;
            for (var i = 0; i < grid.Width * grid.Height; i++)
            {
                var v = _view.Value(grid, i);
                if (v <= 0) continue;
                total += v;
                cells++;
            }
            _status.text = _loc.T("CityHeatMap.Panel.Status", cells, (total / 3600.0).ToString("0.0"))
                + (HeatSettings.RecordMovement ? string.Empty : " " + _loc.T("CityHeatMap.Panel.Paused"));
            // City total for ziplines, from the overlay's last refresh (once a second while the panel is open).
            _impact.text = HeatOverlay.WalkSpeed <= 0
                ? _loc.T("CityHeatMap.Panel.NoWalkSpeed")
                : _loc.T("CityHeatMap.Panel.Saved", HeatOverlay.SavedHours.ToString("0.0"), HeatOverlay.WalkSpeed.ToString("0.00"));
            RefreshSpots();
            if (_view.Mode == HeatMode.Walking && IsOpen) RefreshWalkers();
        }

        // Coverage mode has no movement value (game run 6 showed "0 tiles, 0.0 beaver-hours"): show its own result.
        private void RefreshCoverageStatus()
        {
            var r = CoverageService.Current;
            var travel = TravelService.Instance;
            _status.text = travel != null && travel.Running ? _loc.T("CityHeatMap.Panel.Computing", travel.Progress)
                : r == null ? _loc.T("CityHeatMap.Panel.CoveragePick")
                : _loc.T("CityHeatMap.Panel.CoverageStatus", r.TypeName, r.Uncovered.Count, r.Targets.Count);
            _impact.text = string.Empty;
            // Travel distances arrive over several frames.
            RefreshCoverage();
        }

        private static VisualElement Row()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.marginTop = 4;
            row.style.flexShrink = 0;
            return row;
        }

        private static Label Label(string text, Color color, int size)
        {
            var label = new Label(text);
            label.style.color = color;
            label.style.fontSize = size;
            return label;
        }

        private static Button Chip(string text, Action click)
        {
            // Not focusable. [H] A focused button keeps keyboard events; in the first game run the toggle key missed a
            // close after chips had been clicked.
            var button = new Button(click) { text = text, focusable = false };
            // Bigger hit area: in game run 3 clicks near a chip's edge missed.
            button.style.height = 30;
            button.style.minWidth = 52;
            button.style.fontSize = 13;
            button.style.marginLeft = 0;
            button.style.marginRight = 4;
            button.style.marginTop = button.style.marginBottom = 2;
            button.style.paddingLeft = button.style.paddingRight = 12;
            button.style.paddingTop = button.style.paddingBottom = 0;
            button.style.unityTextAlign = TextAnchor.MiddleCenter;
            SetBorder(button, Border);
            SetChip(button, true);
            return button;
        }

        private static void SetChip(Button button, bool on)
        {
            button.style.backgroundColor = on ? ChipOn : ChipOff;
            button.style.color = on ? Text : Muted;
        }

        private static void SetBorder(VisualElement e, Color c)
        {
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = 1;
            e.style.borderTopColor = e.style.borderBottomColor = e.style.borderLeftColor = e.style.borderRightColor = c;
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius = e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = 3;
        }
    }
}
