using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Timberborn.Localization;
using Timberborn.SelectionSystem;
using Timberborn.SingletonSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace TimberbornCityHeatMap
{
    // City summary window (panel chip "City"): idle count, worst commutes (click selects the beaver), a summary per
    // district and the city's top 5 suggestions. Built from the character tracker; refreshed every 2 s while open.
    public sealed class CityWindow : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        internal const float IdleLimit = 0.3f;
        private readonly HeatMapPanel _panel;
        private readonly CharacterTracker _tracker;
        private readonly TrackingWindow _tracking;
        private readonly EntitySelectionService _selection;
        private readonly ILoc _loc;
        private readonly BetterMapsLink _maps;
        private VisualElement _window, _worst;
        private Label _top, _bottom;
        private float _next;
        private int _drawnVersion = -1;

        public CityWindow(HeatMapPanel panel, CharacterTracker tracker, TrackingWindow tracking, EntitySelectionService selection, ILoc loc, BetterMapsLink maps)
        {
            _panel = panel;
            _tracker = tracker;
            _tracking = tracking;
            _selection = selection;
            _loc = loc;
            _maps = maps;
        }

        private bool IsOpen => _window != null && _window.style.display == DisplayStyle.Flex;

        public void Load() => HeatMapPanel.CityToggle = Toggle;

        public void Unload()
        {
            HeatMapPanel.CityToggle = null;
            _window?.RemoveFromHierarchy();
            _window = null;
        }

        private void Toggle()
        {
            if (_window == null && !Build()) return;
            var open = !IsOpen;
            _window.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
            if (open) { _window.BringToFront(); _next = 0; _drawnVersion = -1; }
        }

        public void UpdateSingleton()
        {
            if (!IsOpen || Time.unscaledTime < _next) return;
            // The tracker copies and computes at most every 2 s; this only looks for a new result.
            _next = Time.unscaledTime + 0.25f;
            if (!HeatSettings.On(Measure.CityTips))
            {
                // -2: the "off" text is drawn; switching back on redraws at once.
                if (_drawnVersion == -2) return;
                _drawnVersion = -2;
                _top.text = _loc.T("CityHeatMap.City.Off");
                _worst.Clear();
                _bottom.text = string.Empty;
                return;
            }
            _tracker.RequestCity(NoDistrict);
            var city = _tracker.City;
            if (city == null || _tracker.CitySerial == _drawnVersion) return;
            _drawnVersion = _tracker.CitySerial;
            try { Refresh(city); }
            catch (Exception e)
            {
                Log.Warning("City window refresh failed; closed. " + e);
                _window.style.display = DisplayStyle.None;
            }
        }

        private void Refresh(CityResult city)
        {
            var b = new StringBuilder();
            b.AppendLine(Format("CityHeatMap.City.Idle", city.Idle, city.Rows, IdleLimit * 100f));
            b.AppendLine().AppendLine("<b>" + _loc.T("CityHeatMap.City.Worst") + "</b>");
            _top.text = b.ToString();

            _worst.Clear();
            if (city.Worst.Count == 0) _worst.Add(Text(_loc.T("CityHeatMap.City.NoCommutes")));
            foreach (var (row, hours, metres) in city.Worst)
            {
                var tracked = _tracker.CityRow(row);
                if (tracked == null) continue;
                var chip = HeatMapPanel.MakeChip(Format("CityHeatMap.City.WorstLine", tracked.Log.Name, hours, metres, DistrictName(tracked)), () => Select(tracked));
                chip.style.unityTextAlign = TextAnchor.MiddleLeft;
                // Long Spanish lines wrap inside the button instead of running past the window (480 wide, 8 padding, scroll bar).
                chip.style.whiteSpace = WhiteSpace.Normal;
                chip.style.maxWidth = 448;
                chip.style.height = StyleKeyword.Auto;
                chip.style.minHeight = 30;
                chip.style.paddingTop = chip.style.paddingBottom = 4;
                _worst.Add(chip);
            }

            b.Clear();
            b.AppendLine("<b>" + _loc.T("CityHeatMap.City.Districts") + "</b>");
            foreach (var d in city.Districts)
            {
                b.AppendLine(Format("CityHeatMap.City.District", d.Name, d.Count, d.CommuteHours, d.CommuteMetres, d.TravelPerDay, d.IdlePerDay, d.IdleCount));
                if (d.Top.Count > 0) b.AppendLine("   " + TopText(d.Top[0]));
            }
            foreach (var (category, key, far) in new[] { (NeedCategory.Food, "CityHeatMap.City.FarFood", city.FarFood), (NeedCategory.Water, "CityHeatMap.City.FarWater", city.FarWater) })
            {
                b.AppendLine().AppendLine("<b>" + _loc.T(key) + "</b>");
                if (far.Count == 0) b.AppendLine(_loc.T("CityHeatMap.City.NoNeedTrips"));
                foreach (var h in far)
                    b.AppendLine(Format("CityHeatMap.City.FarLine", CharacterTracker.NameOf(_tracker.CityHome(h.Home)), category == NeedCategory.Food ? h.Food : h.Water, h.Residents));
            }
            b.AppendLine().AppendLine("<b>" + _loc.T("CityHeatMap.City.Top") + "</b>");
            if (city.Top.Count == 0) b.AppendLine(_loc.T("CityHeatMap.Tracking.NoSuggestions"));
            for (var i = 0; i < city.Top.Count; i++) b.AppendLine($"{i + 1}. " + TopText(city.Top[i]));
            b.AppendLine().Append(_loc.T("CityHeatMap.City.EstimateNote"));
            _bottom.text = b.ToString();
        }

        private string TopText((string Kind, string Need, int Characters, float SavedHoursPerDay) top) =>
            top.Kind == "commute"
                ? Format("CityHeatMap.City.TopCommute", top.SavedHoursPerDay, top.Characters, CharacterTracker.CommuteTargetMetres)
                : Format("CityHeatMap.City.TopNeed", top.SavedHoursPerDay, top.Characters, _loc.T(top.Need));

        private void Select(CharacterTracker.Tracked t)
        {
            if (!_tracker.IsTracked(t)) return;
            _selection.SelectAndFollow(t.Character);
            _tracking.Open(t);
        }

        private string NoDistrict => _loc.T("CityHeatMap.City.NoDistrict");
        private string DistrictName(CharacterTracker.Tracked t) => CharacterTracker.DistrictOf(t) ?? NoDistrict;

        private bool Build()
        {
            var root = _panel.Root;
            if (root == null) return false;
            _window = new VisualElement();
            _window.style.position = Position.Absolute;
            _window.style.left = 140;
            _window.style.top = 110;
            _window.style.width = 480;
            _window.style.maxHeight = Length.Percent(80);
            _window.style.backgroundColor = new Color(0.10f, 0.09f, 0.07f, 0.96f);
            _window.style.paddingLeft = _window.style.paddingRight = 8;
            _window.style.paddingTop = _window.style.paddingBottom = 6;
            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.alignItems = Align.Center;
            var title = Text(_loc.T("CityHeatMap.City.Title"));
            title.style.fontSize = 14;
            title.style.flexGrow = 1;
            header.Add(title);
            header.Add(HeatMapPanel.MakeChip(_loc.T("CityHeatMap.Tracking.ShowOnMap"), () => _maps.Show(BetterMapsLink.TrafficId, big: true)));
            header.Add(HeatMapPanel.MakeChip("X", Toggle));
            _window.Add(header);
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexShrink = 1;
            _top = Text(string.Empty);
            _worst = new VisualElement();
            _bottom = Text(string.Empty);
            scroll.Add(_top);
            scroll.Add(_worst);
            scroll.Add(_bottom);
            _window.Add(scroll);
            _window.style.display = DisplayStyle.None;
            root.Add(_window);
            return true;
        }

        private static Label Text(string text)
        {
            var label = new Label(text);
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.fontSize = 12;
            label.style.color = new Color(0.86f, 0.82f, 0.72f);
            return label;
        }

        private string Format(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, _loc.T(key), args);
    }
}
