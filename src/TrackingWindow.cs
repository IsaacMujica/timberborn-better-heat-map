using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Timberborn.BaseComponentSystem;
using Timberborn.CoreUI;
using Timberborn.EntityPanelSystem;
using Timberborn.Localization;
using Timberborn.SingletonSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace TimberbornCityHeatMap
{
    // Selection-window fragment for beavers and bots: two key figures and a "Tracking" button.
    public sealed class TrackingFragment : IEntityPanelFragment
    {
        private readonly CharacterTracker _tracker;
        private readonly TrackingWindow _window;
        private readonly ILoc _loc;
        private VisualElement _root;
        private Label _title, _detail;
        private Button _button;
        // VisualElement.pseudoStates is internal; Hover = 2 and Active = 1 in Unity's PseudoStates.
        private static readonly System.Reflection.PropertyInfo PseudoStates = typeof(VisualElement).GetProperty("pseudoStates", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private const int HoverOrActive = 1 | 2;
        private CharacterTracker.Tracked _shown;

        public TrackingFragment(CharacterTracker tracker, TrackingWindow window, ILoc loc)
        {
            _tracker = tracker;
            _window = window;
            _loc = loc;
        }

        public VisualElement InitializeFragment()
        {
            // The stock fragment box, text and button classes (EntityPanelCommonStyle in the game's UI), so the
            // bar looks like the panel's other sections instead of lying on the open map.
            _root = new NineSliceVisualElement();
            _root.AddToClassList("entity-sub-panel");
            _root.AddToClassList("bg-sub-box--green");
            _root.style.flexDirection = FlexDirection.Row;
            _root.style.alignItems = Align.Center;
            _root.style.paddingLeft = _root.style.paddingRight = 12;
            _root.style.paddingTop = _root.style.paddingBottom = 10;
            // Two lines on the left; they wrap before the button instead of running under it.
            var text = new VisualElement();
            text.style.flexGrow = 1;
            text.style.flexShrink = 1;
            text.style.flexBasis = 0;
            text.style.minWidth = 0;
            _title = Line("entity-panel__heading-text");
            _detail = Line("entity-panel__sub-text");
            _detail.style.marginTop = 2;
            text.Add(_title);
            text.Add(_detail);
            _root.Add(text);
            // NineSliceButton is internal to the game; it draws the stock button's sliced frame from these classes.
            var stock = Type.GetType("Timberborn.CoreUI.NineSliceButton, Timberborn.CoreUI");
            _button = stock != null ? (Button)Activator.CreateInstance(stock, true) : new Button();
            _button.AddToClassList("entity-fragment__button");
            _button.AddToClassList("entity-fragment__button--green");
            // Stock buttons (e.g. the district center's Migrate) carry their text as a Label child with entity-panel__text;
            // the button's own text is drawn in Unity's dark default colour.
            var caption = new Label(_loc.T("CityHeatMap.Tracking.Button"));
            caption.AddToClassList("entity-panel__text");
            _button.Add(caption);
            // The stock hover/press picture is lighter but keeps the text colour, so the label goes white then.
            // Style resolution follows every pseudo-state change of the button, whatever set it.
            ColorUtility.TryParseHtmlString(TrackingColours.HoverText, out var hoverText);
            _button.RegisterCallback<CustomStyleResolvedEvent>(_ =>
                caption.style.color = (Convert.ToInt32(PseudoStates?.GetValue(_button)) & HoverOrActive) != 0 ? new StyleColor(hoverText) : StyleKeyword.Null);
            _button.clicked += () => { if (_shown != null) _window.Open(_shown); };
            // As wide as its text, so line 1 keeps most of the bar.
            _button.style.flexGrow = 0;
            _button.style.flexShrink = 0;
            _button.style.flexBasis = StyleKeyword.Auto;
            _button.style.width = StyleKeyword.Auto;
            _button.style.minWidth = StyleKeyword.Auto;
            _button.style.maxWidth = Length.Percent(35);
            _button.style.alignSelf = Align.Center;
            _button.style.marginLeft = 10;
            _root.Add(_button);
            _root.style.display = DisplayStyle.None;
            return _root;
        }

        private static Label Line(string kind)
        {
            var label = new Label();
            label.AddToClassList("entity-panel__text");
            label.AddToClassList(kind);
            label.style.whiteSpace = WhiteSpace.Normal;
            return label;
        }

        public void ShowFragment(BaseComponent entity)
        {
            _shown = _tracker.Find(entity);
            _root.style.display = _shown != null ? DisplayStyle.Flex : DisplayStyle.None;
            UpdateFragment();
        }

        public void ClearFragment()
        {
            _shown = null;
            _root.style.display = DisplayStyle.None;
        }

        public void UpdateFragment()
        {
            if (_shown == null) return;
            if (!HeatSettings.On(Measure.Tracking)) { _title.text = _loc.T("CityHeatMap.Tracking.Off"); _detail.text = ""; return; }
            var log = _shown.Log;
            var commute = log.Average(TripKind.HomeToWork);
            var debuffs = 0;
            foreach (var d in log.DebuffsAtWork) debuffs += d.Value;
            _title.text = commute.Count == 0
                ? _loc.T("CityHeatMap.Tracking.ShortNoTrips")
                : Format("CityHeatMap.Tracking.Short", commute.Hours, commute.Metres);
            _detail.text = commute.Count == 0
                ? Format("CityHeatMap.Tracking.ShortDebuffs", debuffs)
                : Format(commute.Count == 1 ? "CityHeatMap.Tracking.ShortTrip" : "CityHeatMap.Tracking.ShortTrips", commute.Count, debuffs);
        }

        private string Format(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, _loc.T(key), args);
    }

    // Tracking window for one character: trips, debuffs, time by task, time budget and suggestions. Absolute
    // element on the Heat panel's UI root, refreshed once a second while open.
    public sealed class TrackingWindow : IUpdatableSingleton, IUnloadableSingleton
    {
        private readonly HeatMapPanel _panel;
        private readonly BetterMapsLink _maps;
        private readonly CharacterTracker _tracker;
        private readonly ILoc _loc;
        private VisualElement _window;
        private Label _title, _body;
        private CharacterTracker.Tracked _shown;
        private float _next;

        public TrackingWindow(HeatMapPanel panel, BetterMapsLink maps, CharacterTracker tracker, ILoc loc)
        {
            _panel = panel;
            _maps = maps;
            _tracker = tracker;
            _loc = loc;
        }

        private bool IsOpen => _window != null && _window.style.display == DisplayStyle.Flex;

        internal void Open(CharacterTracker.Tracked t)
        {
            if (_window == null && !Build()) return;
            _shown = t;
            _window.style.display = DisplayStyle.Flex;
            _window.BringToFront();
            _next = 0;
        }

        public void Unload()
        {
            _window?.RemoveFromHierarchy();
            _window = null;
            _shown = null;
        }

        public void UpdateSingleton()
        {
            if (!IsOpen || Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            if (!HeatSettings.On(Measure.Tracking)) { _body.text = _loc.T("CityHeatMap.Tracking.Off"); return; }
            if (_shown == null || !_tracker.IsTracked(_shown))
            {
                _body.text = _loc.T("CityHeatMap.Tracking.Gone");
                return;
            }
            try
            {
                _title.text = Format("CityHeatMap.Tracking.Title", _shown.Log.Name);
                _body.text = Text(_shown);
            }
            catch (Exception e)
            {
                Log.Warning("Tracking window refresh failed; closed. " + e);
                _window.style.display = DisplayStyle.None;
            }
        }

        private bool Build()
        {
            var root = _panel.Root;
            if (root == null) return false;
            _window = new VisualElement();
            _window.style.position = Position.Absolute;
            _window.style.right = 340;
            _window.style.top = 90;
            _window.style.width = 430;
            _window.style.maxHeight = Length.Percent(80);
            _window.style.backgroundColor = new Color(0.10f, 0.09f, 0.07f, 0.96f);
            _window.style.paddingLeft = _window.style.paddingRight = 8;
            _window.style.paddingTop = _window.style.paddingBottom = 6;
            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.alignItems = Align.Center;
            _title = new Label();
            _title.style.flexGrow = 1;
            _title.style.fontSize = 14;
            _title.style.color = new Color(0.93f, 0.89f, 0.78f);
            header.Add(_title);
            header.Add(HeatMapPanel.MakeChip(_loc.T("CityHeatMap.Tracking.ShowOnMap"), ShowOnMap));
            header.Add(HeatMapPanel.MakeChip("X", () => _window.style.display = DisplayStyle.None));
            _window.Add(header);
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexShrink = 1;
            _body = new Label();
            _body.style.whiteSpace = WhiteSpace.Normal;
            _body.style.fontSize = 12;
            _body.style.color = new Color(0.86f, 0.82f, 0.72f);
            scroll.Add(_body);
            _window.Add(scroll);
            _window.style.display = DisplayStyle.None;
            root.Add(_window);
            return true;
        }

        private void ShowOnMap()
        {
            if (_shown == null) return;
            _maps.Track(_shown);
            _maps.Show(BetterMapsLink.TrafficId, big: true);
        }

        private string Text(CharacterTracker.Tracked t)
        {
            var log = t.Log;
            var b = new StringBuilder();
            void Line(string key, params object[] args) => b.AppendLine(Format(key, args));
            void Head(string key) => b.AppendLine().AppendLine("<b>" + _loc.T(key) + "</b>");

            Line("CityHeatMap.Tracking.Age", t.Character.Age, log.Workdays, (log.WalkMetres + log.ZiplineMetres) / 1000f, log.ZiplineMetres / 1000f);

            Head("CityHeatMap.Tracking.Averages");
            foreach (var kind in new[] { TripKind.HomeToWork, TripKind.WorkToHome, TripKind.Need })
            {
                var a = log.Average(kind);
                Line("CityHeatMap.Tracking.Average", KindName(kind), a.Count, a.Hours, a.Metres);
            }

            Head("CityHeatMap.Tracking.Trips");
            var trips = log.Trips();
            if (trips.Count == 0) b.AppendLine(_loc.T("CityHeatMap.Tracking.NoTrips"));
            foreach (var trip in trips) Line("CityHeatMap.Tracking.Trip", KindName(trip.Kind), Clock(trip.StartHour), trip.Hours, trip.Metres);

            Head("CityHeatMap.Tracking.Debuffs");
            Debuffs(b, "CityHeatMap.Tracking.AtWork", log.DebuffsAtWork);
            Debuffs(b, "CityHeatMap.Tracking.OnTheWay", log.DebuffsOnTheWay);

            Head("CityHeatMap.Tracking.Tasks");
            var total = 0f;
            foreach (var s in log.TaskSeconds) total += s;
            for (var g = 0; g < TaskGroups.Count; g++)
                if (log.TaskSeconds[g] > 0) Line("CityHeatMap.Tracking.Task", _loc.T("CityHeatMap.Task." + TaskGroups.Names[g]), log.TaskSeconds[g] / total * 100f);

            Head("CityHeatMap.Tracking.Budget");
            var budget = log.Budget;
            if (budget.SampledHours < 1) b.AppendLine(_loc.T("CityHeatMap.Tracking.BudgetWait"));
            else
            {
                if (_tracker.TryWorkHours(out var ws, out var we)) Line("CityHeatMap.Tracking.WorkHours", ws, we, ((we - ws) % 24f + 24f) % 24f);
                Line("CityHeatMap.Tracking.BudgetLine", budget.PerDay(BudgetPart.Working), budget.PerDay(BudgetPart.Travelling), budget.PerDay(BudgetPart.Idle), budget.PerDay(BudgetPart.Sleeping), budget.PerDay(BudgetPart.Other), budget.SampledHours);
                for (var i = 0; i < t.NeedInfos.Length; i++)
                {
                    var below = budget.BelowWarningPerDay(i);
                    if (below > 0.05f) Line("CityHeatMap.Tracking.BelowWarning", _loc.T(t.NeedInfos[i].Name), below);
                }
            }

            Head("CityHeatMap.Tracking.Suggestions");
            var suggestions = _tracker.SuggestionsFor(t);
            if (suggestions.Count == 0) b.AppendLine(_loc.T("CityHeatMap.Tracking.NoSuggestions"));
            foreach (var s in suggestions) b.AppendLine("- " + SuggestionText(s) + Hint(t, s));
            return b.ToString();
        }

        internal string SuggestionText(Suggestion s) => s.Kind == "commute"
            ? Format("CityHeatMap.Suggest.Commute", s.NowHours, s.NowMetres, s.TargetMetres, s.SavedHoursPerDay)
            : Format("CityHeatMap.Suggest.Need", _loc.T(s.Need), s.SavedHoursPerDay, s.NowHours, s.NowMetres, s.CloserMetres, s.TargetMetres);

        // Move-closer hint, searched now (the window asked), cached 10 s per character and suggestion kind.
        private readonly Dictionary<(int, string), (float Until, string Text)> _hints = new Dictionary<(int, string), (float, string)>();

        private string Hint(CharacterTracker.Tracked t, Suggestion s)
        {
            var key = (t.Log.Id, s.Kind);
            if (_hints.TryGetValue(key, out var cached) && Time.unscaledTime < cached.Until) return cached.Text;
            string text;
            if (s.Kind == "commute")
            {
                var house = _tracker.FreeHouseNear(t, s.TargetMetres);
                text = house == null ? Format("CityHeatMap.Hint.NoHouse", s.TargetMetres) : Format("CityHeatMap.Hint.House", CharacterTracker.NameOf(house));
            }
            else
            {
                var category = NeedCategories.Of(s.Kind.Substring(5));
                var building = _tracker.NeedBuildingNear(t, category, s.TargetMetres);
                text = building == null ? Format("CityHeatMap.Hint.NoBuilding", s.TargetMetres) : Format("CityHeatMap.Hint.Building", CharacterTracker.NameOf(building));
            }
            text = " " + text;
            if (_hints.Count > 500) _hints.Clear();
            _hints[key] = (Time.unscaledTime + 10f, text);
            return text;
        }

        private void Debuffs(StringBuilder b, string key, IReadOnlyDictionary<string, int> counts)
        {
            if (counts.Count == 0) { b.AppendLine(Format(key, "0")); return; }
            var parts = new List<string>();
            foreach (var pair in counts) parts.Add(pair.Key + " x" + pair.Value);
            b.AppendLine(Format(key, string.Join(", ", parts)));
        }

        private string KindName(TripKind kind) => _loc.T("CityHeatMap.Tracking.Kind." + kind);

        private static string Clock(float hour)
        {
            var h = ((hour % 24f) + 24f) % 24f;
            return $"{(int)h:00}:{(int)((h - (int)h) * 60):00}";
        }

        private string Format(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, _loc.T(key), args);
    }
}
