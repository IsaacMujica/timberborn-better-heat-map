using System;
using System.Collections.Generic;
using Timberborn.BaseComponentSystem;
using Timberborn.CharacterMovementSystem;
using Timberborn.Characters;
using Timberborn.DwellingSystem;
using Timberborn.EntitySystem;
using Timberborn.EnterableSystem;
using Timberborn.GameDistricts;
using Timberborn.NeedSystem;
using Timberborn.SingletonSystem;
using Timberborn.StatusSystem;
using Timberborn.TimeSystem;
using Timberborn.WorkSystem;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // Per-character tracking for the selection-window fragment, the Tracking window and the city summary.
    // A character is tracked from its first recorded move or its first selection. Its events (entered/left a
    // building, status toggled, died) are subscribed once and removed on death or unload. Main thread only:
    // the movement hook calls OnMove from the recorder, which already drops off-thread calls.
    public sealed class CharacterTracker : ILoadableSingleton, IUnloadableSingleton, IUpdatableSingleton
    {
        private const float SampleSeconds = 1f;
        internal static CharacterTracker Instance;

        internal sealed class Tracked
        {
            internal CharacterLog Log;
            internal Character Character;
            internal Dweller Dweller;
            internal Worker Worker;
            internal Enterer Enterer;
            internal StatusSubject Status;
            internal NeedManager Needs;
            internal Citizen Citizen;
            internal NeedInfo[] NeedInfos;
            internal Enterable Inside;
            internal Place InsidePlace;
            internal int LastGroup = TaskGroups.Other;
            internal MovementAnimator Animator;
            internal bool Moved;
            internal EventHandler<EnteredEnterableEventArgs> OnEntered;
            internal EventHandler OnExited, OnDied;
            internal EventHandler<StatusInstance> OnStatus;
            internal bool[] Below;
            internal float[] Points;
            // Need points when the character last left home or work: effects can land after leaving the need building.
            internal float[] TripStart;
            // Every need that runs down, for need-trip tags. Not NeedInfos: those also need a warning threshold, which
            // stock needs may lack, and stop at 8 (0.3.0.3 counted 0 visits because NeedInfos was empty).
            internal string[] TagIds;
        }

        private readonly IDayNightCycle _dayNightCycle;
        private readonly CharacterLogs _logs = new CharacterLogs();
        private readonly Dictionary<MovementAnimator, Tracked> _byAnimator = new Dictionary<MovementAnimator, Tracked>();
        private readonly Dictionary<Character, Tracked> _byCharacter = new Dictionary<Character, Tracked>();
        private readonly List<Tracked> _all = new List<Tracked>();
        private int _nextId;
        private float _nextSample, _lastHour = float.NaN;

        private readonly WorkingHoursManager _workingHours;
        // Need buildings seen at the end of a tagged need trip, per category, with their tile (for move-closer hints).
        private readonly Dictionary<Enterable, Vector2Int>[] _needBuildings =
            { new Dictionary<Enterable, Vector2Int>(), new Dictionary<Enterable, Vector2Int>(), new Dictionary<Enterable, Vector2Int>(), new Dictionary<Enterable, Vector2Int>() };

        public CharacterTracker(IDayNightCycle dayNightCycle, WorkingHoursManager workingHours)
        {
            _dayNightCycle = dayNightCycle;
            _workingHours = workingHours;
        }

        // The game's working hours (WorkingHoursManager: private _startHours, public EndHours), read, not inferred.
        internal bool TryWorkHours(out float start, out float end)
        {
            start = end = 0;
            try
            {
                start = Convert.ToSingle(HarmonyLib.Traverse.Create(_workingHours).Field("_startHours").GetValue());
                end = Convert.ToSingle(_workingHours.EndHours);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal CharacterLogs Logs => _logs;
        internal IReadOnlyList<Tracked> All => _all;
        internal bool IsTracked(Tracked t) => t.Character != null && _byCharacter.TryGetValue(t.Character, out var live) && live == t;
        internal float Hour => _dayNightCycle.PartialDayNumber * 24f;

        public void Load()
        {
            Instance = this;
            if (_cityJob == null) _cityJob = new BackgroundJob<CityResult>("city");
        }

        // O(N): unsubscribe each once, then drop every table at once.
        public void Unload()
        {
            int needTrips = 0, untagged = 0, noNeeds = 0, noWarning = 0;
            foreach (var t in _all)
            {
                if (t.TagIds == null || t.TagIds.Length == 0) noNeeds++;
                if (t.NeedInfos.Length == 0) noWarning++;
                foreach (var trip in t.Log.Trips())
                    if (trip.Kind == TripKind.Need) { needTrips++; if (trip.Category == NeedCategory.Unknown) untagged++; }
            }
            Log.Info($"Need trips: {NeedVisits} visits, tagged at exit {NeedTaggedAtExit}, tagged on return {NeedTaggedOnReturn}, no rise {NeedNoRise}; "
                + $"enterer events {EntererEvents}, other-building entries with no need ids {NeedNoIds}, characters {_all.Count} ({noNeeds} with no need ids, {noWarning} with no warning needs); "
                + $"need trips kept {needTrips} ({untagged} untagged); tagged food {TaggedBy[(int)NeedCategory.Food]}, water {TaggedBy[(int)NeedCategory.Water]}, "
                + $"leisure {TaggedBy[(int)NeedCategory.Leisure]}, unknown {TaggedBy[(int)NeedCategory.Unknown]}.");
            NeedVisits = NeedTaggedAtExit = NeedTaggedOnReturn = NeedNoRise = NeedNoIds = EntererEvents = 0;
            Array.Clear(TaggedBy, 0, TaggedBy.Length);
            foreach (var t in _all) Unsubscribe(t);
            _all.Clear();
            _byCharacter.Clear();
            _byAnimator.Clear();
            _cityJob = null;
            _logs.Clear();
            foreach (var d in _needBuildings) d.Clear();
            City = null;
            _cityRows = _pendingRows = null;
            _cityHomes = _pendingHomes = null;
            _cityStarted = int.MinValue;
            Instance = null;
        }

        // Changes on every move, trip and budget sample, so windows can skip a refresh when nothing changed.
        internal int Version { get; private set; }

        // From the movement hook, once per move of a moving character.
        internal void OnMove(MovementAnimator animator, EntityComponent entity, int group, float seconds, float metres, bool zipline)
        {
            if (animator == null) return;   // Unity check: destroyed (death, kit grown up)
            if (!MoveBatch.Alive(true, entity != null && entity.Deleted)) return;   // being removed: GetComponent would throw
            if (!_byAnimator.TryGetValue(animator, out var t))
            {
                var character = animator.GetComponent<Character>();
                t = character == null ? null : Track(character);
                _byAnimator[animator] = t;
                if (t == null) return;
            }
            if (t == null) return;
            t.Log.AddMove(group, seconds, metres, zipline, _dayNightCycle.DayNumber);
            t.Animator = animator;
            Version++;
            t.LastGroup = group;
            if (metres > 0) t.Moved = true;
        }

        internal Tracked Find(BaseComponent entity)
        {
            var character = entity == null ? null : entity.GetComponent<Character>();
            return character == null ? null : Track(character);
        }

        internal Tracked Track(Character character)
        {
            if (_byCharacter.TryGetValue(character, out var t)) return t;
            if (!character.Alive) return null;
            t = new Tracked
            {
                Log = _logs.GetOrAdd(++_nextId, character.FirstName),
                Character = character,
                Dweller = character.GetComponent<Dweller>(),
                Worker = character.GetComponent<Worker>(),
                Enterer = character.GetComponent<Enterer>(),
                Status = character.GetComponent<StatusSubject>(),
                Needs = character.GetComponent<NeedManager>(),
                Citizen = character.GetComponent<Citizen>(),
            };
            t.NeedInfos = NeedsOf(t.Needs);
            t.Below = new bool[t.NeedInfos.Length];
            var tracked = t;
            if (t.Enterer != null)
            {
                t.OnEntered = (_, e) => Entered(tracked, e.Enterable);
                t.OnExited = (_, __) => Exited(tracked);
                t.Enterer.EnteredEnterable += t.OnEntered;
                t.Enterer.ExitedEnterable += t.OnExited;
                if (t.Enterer.IsInside) Entered(t, t.Enterer.CurrentBuilding, false);
            }
            if (t.Status != null)
            {
                t.OnStatus = (_, s) => StatusToggled(tracked, s);
                t.Status.StatusToggled += t.OnStatus;
            }
            t.OnDied = (_, __) => Forget(tracked);
            character.Died += t.OnDied;
            _byCharacter[character] = t;
            _all.Add(t);
            return t;
        }

        // On death: one character, so the list removal is O(N) once per death.
        private void Forget(Tracked t)
        {
            Unsubscribe(t);
            _byCharacter.Remove(t.Character);
            _all.Remove(t);
            _logs.Remove(t.Log.Id);
            if (t.Animator != null) _byAnimator.Remove(t.Animator);
        }

        private static void Unsubscribe(Tracked t)
        {
            if (t.Enterer != null)
            {
                t.Enterer.EnteredEnterable -= t.OnEntered;
                t.Enterer.ExitedEnterable -= t.OnExited;
            }
            if (t.Status != null) t.Status.StatusToggled -= t.OnStatus;
            if (t.Character != null) t.Character.Died -= t.OnDied;
        }

        // The needs whose low points hurt, for the warning budget and hints (see NeedInfo.WarningNeeds). Below-warning is
        // read with the game's NeedIsBelowWarningThreshold: points <= |DailyDelta|/24 * HoursWarningThreshold, so
        // points <= 0 for stock needs, whose threshold is 0.
        private static NeedInfo[] NeedsOf(NeedManager needs)
        {
            if (needs == null) return Array.Empty<NeedInfo>();
            var all = new List<(NeedInfo, bool)>();
            foreach (var spec in needs.NeedSpecs)
                all.Add((new NeedInfo { Id = spec.Id, Name = spec.DisplayNameLocKey, DailyDelta = spec.DailyDelta, Maximum = spec.MaximumValue, HoursWarningThreshold = spec.HoursWarningThreshold },
                    needs.NeedIsCritical(spec.Id)));
            return NeedInfo.WarningNeeds(all, TimeBudget.MaxNeeds);
        }

        internal Place PlaceOf(Tracked t, Enterable enterable)
        {
            if (enterable == null) return Place.None;
            var home = t.Dweller != null ? t.Dweller.Home : null;
            if (home != null && home.GetComponent<Enterable>() == enterable) return Place.Home;
            var work = t.Worker != null ? t.Worker.Workplace : null;
            if (work != null && work.GetComponent<Enterable>() == enterable) return Place.Work;
            return Place.Other;
        }

        private void Entered(Tracked t, Enterable enterable, bool trip = true)
        {
            t.Inside = enterable;
            t.InsidePlace = PlaceOf(t, enterable);
            // shortcut: a trip open when Beaver tracking went off closes at the first entry after it is back on.
            if (!trip || !HeatSettings.On(Measure.Tracking)) return;
            EntererEvents++;
            var needs = HeatSettings.On(Measure.NeedTrips);
            // Back home or at work after a need visit that showed no rise inside: tag it from the whole trip.
            if (needs && (t.InsidePlace == Place.Home || t.InsidePlace == Place.Work) && t.TripStart != null && t.Log.LastNeedTripUntagged)
            {
                var best = NeedRise.MostRisen(t.TripStart, CurrentPoints(t));
                if (best >= 0) { Tag(t, NeedCategories.Of(TagIdsOf(t)[best])); NeedTaggedOnReturn++; }
                else NeedNoRise++;
            }
            if (needs && t.InsidePlace == Place.Other)
            {
                if (TagIdsOf(t).Length > 0) t.Points = CurrentPoints(t);
                else NeedNoIds++;
            }
            Tile(t, out var x, out var y);
            t.Log.Enter(t.InsidePlace, Hour, x, y);
        }

        private void Exited(Tracked t)
        {
            var building = t.Inside;
            var from = t.InsidePlace;
            t.Inside = null;
            t.InsidePlace = Place.None;
            if (!HeatSettings.On(Measure.Tracking)) return;
            if (HeatSettings.On(Measure.NeedTrips))
            {
                if (from == Place.Other && t.Points != null) TagNeedTrip(t, building);
                if ((from == Place.Home || from == Place.Work) && TagIdsOf(t).Length > 0) t.TripStart = CurrentPoints(t);
            }
            Tile(t, out var x, out var y);
            t.Log.Exit(from, Hour, x, y);
        }

        // A need trip's category is the need that rose most while inside the building.
        private void TagNeedTrip(Tracked t, Enterable building)
        {
            NeedVisits++;
            var best = NeedRise.MostRisen(t.Points, CurrentPoints(t));
            if (best < 0) return;
            NeedTaggedAtExit++;
            var category = NeedCategories.Of(TagIdsOf(t)[best]);
            Tag(t, category);
            if (category != NeedCategory.Unknown && building != null && TileOf(building, out var x, out var y))
                _needBuildings[(int)category][building] = new Vector2Int(x, y);
        }

        private static string[] TagIdsOf(Tracked t)
        {
            // Read again while empty, in case the needs were not set up yet when the character was first seen.
            if ((t.TagIds == null || t.TagIds.Length == 0) && t.Needs != null)
            {
                var specs = new List<(string, float)>();
                foreach (var spec in t.Needs.NeedSpecs) specs.Add((spec.Id, spec.DailyDelta));
                t.TagIds = NeedRise.Decaying(specs);
            }
            return t.TagIds ?? Array.Empty<string>();
        }

        private static float[] CurrentPoints(Tracked t)
        {
            var ids = TagIdsOf(t);
            var points = new float[ids.Length];
            for (var i = 0; i < points.Length; i++) points[i] = t.Needs.GetNeedPoints(ids[i]);
            return points;
        }

        private static void Tag(Tracked t, NeedCategory category)
        {
            if (t.Log.LastNeedTripUntagged) TaggedBy[(int)category]++;
            t.Log.TagLastNeedTrip(category);
        }

        // Counted for the unload summary, to see in the log where need trips get (or miss) their category.
        internal static int NeedVisits, NeedTaggedAtExit, NeedTaggedOnReturn, NeedNoRise, NeedNoIds, EntererEvents;
        internal static readonly int[] TaggedBy = new int[4];

        private void StatusToggled(Tracked t, StatusInstance status)
        {
            if (status == null || !status.IsActive) return;
            var atWork = t.InsidePlace == Place.Work || (t.LastGroup == TaskGroups.Work && !t.Log.OnTheWay);
            t.Log.Debuff(status.StatusDescription, atWork);
        }

        private static void Tile(Tracked t, out int x, out int y)
        {
            var p = t.Character.Transform.position;
            x = Mathf.FloorToInt(p.x);
            y = Mathf.FloorToInt(p.z);
        }

        internal static bool TileOf(BaseComponent building, out int x, out int y)
        {
            x = y = 0;
            if (building == null) return false;
            var p = building.Transform.position;
            x = Mathf.FloorToInt(p.x);
            y = Mathf.FloorToInt(p.z);
            return true;
        }

        // Time budget: once a second, each tracked character's game hours since the last sample go to one part,
        // and to each need that is below its warning.
        public void UpdateSingleton()
        {
            if (Time.unscaledTime < _nextSample || !HeatSettings.On(Measure.Tracking)) return;
            _nextSample = Time.unscaledTime + SampleSeconds;
            Version++;
            var hour = Hour;
            var hours = float.IsNaN(_lastHour) ? 0 : hour - _lastHour;
            _lastHour = hour;
            if (hours <= 0 || hours > 6) return;   // paused, or a load jump
            var night = !_dayNightCycle.IsDaytime;
            // A kit growing up is destroyed without Died: forget it here (Unity == null on the destroyed character).
            for (var i = _all.Count - 1; i >= 0; i--)
                if (_all[i].Character == null) Forget(_all[i]);
            // The time budget is part of Need trips and time budget: off, no need reads at all.
            if (!HeatSettings.On(Measure.NeedTrips)) { foreach (var t in _all) t.Moved = false; return; }
            foreach (var t in _all)
            {
                for (var i = 0; i < t.NeedInfos.Length; i++)
                    t.Below[i] = t.Needs.NeedIsBelowWarningThreshold(t.NeedInfos[i].Id);
                t.Log.Budget.Sample(PartOf(t, night), hours, t.Below);
                t.Moved = false;
            }
        }

        private BudgetPart PartOf(Tracked t, bool night)
        {
            if (t.InsidePlace == Place.Home && night) return BudgetPart.Sleeping;
            if (t.InsidePlace == Place.Work) return BudgetPart.Working;
            if (t.Moved) return BudgetPart.Travelling;
            if (t.LastGroup == TaskGroups.Idle) return BudgetPart.Idle;
            if (_workingHours.AreWorkingHours && t.Worker != null && t.Worker.Workplace != null && t.LastGroup != TaskGroups.Needs) return BudgetPart.Working;
            if (t.LastGroup == TaskGroups.Work || t.LastGroup == TaskGroups.Builders || t.LastGroup == TaskGroups.Harvest || t.LastGroup == TaskGroups.Planting) return BudgetPart.Working;
            return BudgetPart.Other;
        }

        internal List<Suggestion> SuggestionsFor(Tracked t) => CityModel.Suggest(t.Log, t.NeedInfos, CommuteTargetMetres, MinSavedHours);

        internal const float CommuteTargetMetres = 60f, MinSavedHours = 0.3f;

        // Move-closer hints, searched only when a window asks. A free house: same district, a free adult slot, the
        // nearest to the workplace within the target (straight line, at most MaxHintCandidates houses looked at).
        internal const int MaxHintCandidates = 2000;

        internal Dwelling FreeHouseNear(Tracked t, float maxMetres)
        {
            var work = t.Worker != null ? t.Worker.Workplace : null;
            var district = t.Citizen != null && t.Citizen.HasAssignedDistrict ? t.Citizen.AssignedDistrict : null;
            if (work == null || district == null || !TileOf(work, out var wx, out var wy)) return null;
            var houses = new List<Dwelling>();
            var tiles = new List<(float X, float Y)>();
            foreach (var d in district.DistrictBuildingRegistry.GetEnabledBuildingsInstant<Dwelling>())
            {
                if (houses.Count >= MaxHintCandidates) break;
                if (d == null || d.FreeAdultSlots <= 0 || (t.Dweller != null && d == t.Dweller.Home)) continue;
                if (!TileOf(d, out var x, out var y)) continue;
                houses.Add(d);
                tiles.Add((x, y));
            }
            var i = NearbyPlaces.Nearest(wx, wy, tiles, maxMetres);
            return i < 0 ? null : houses[i];
        }

        // A known need building (seen at the end of a need trip of that category) within the target of home.
        internal Enterable NeedBuildingNear(Tracked t, NeedCategory category, float maxMetres)
        {
            var home = t.Dweller != null ? t.Dweller.Home : null;
            if (category == NeedCategory.Unknown || home == null || !TileOf(home, out var hx, out var hy)) return null;
            var buildings = new List<Enterable>();
            var tiles = new List<(float X, float Y)>();
            foreach (var pair in _needBuildings[(int)category])
            {
                if (pair.Key == null) continue;
                buildings.Add(pair.Key);
                tiles.Add((pair.Value.x, pair.Value.y));
            }
            var i = NearbyPlaces.Nearest(hx, hy, tiles, maxMetres);
            return i < 0 ? null : buildings[i];
        }

        internal static string NameOf(BaseComponent building)
        {
            if (building == null) return "?";
            var name = building.Transform.name;
            var cut = name.IndexOf('(');
            if (cut > 0) name = name.Substring(0, cut);
            cut = name.IndexOf('.');
            if (cut > 0) name = name.Substring(0, cut);
            TileOf(building, out var x, out var y);
            return $"{name.Trim()} ({x},{y})";
        }

        internal static string DistrictOf(Tracked t)
        {
            var d = t.Citizen != null && t.Citizen.HasAssignedDistrict ? t.Citizen.AssignedDistrict : null;
            return d != null ? d.DistrictName : null;
        }


        // City aggregates for the City window and the big map's marks, on the background thread when it is on.
        // Main thread: copies plain rows (log clones, tiles, district names) at most every 2 s when the tracker changed.
        private BackgroundJob<CityResult> _cityJob = new BackgroundJob<CityResult>("city");
        private List<Tracked> _cityRows, _pendingRows;
        private List<Dwelling> _cityHomes, _pendingHomes;
        private int _cityStarted = int.MinValue;
        private float _nextCity;
        internal CityResult City { get; private set; }
        // Changes on every new result, so a window redraws only then.
        internal int CitySerial { get; private set; }
        internal Tracked CityRow(int row) => _cityRows != null && row < _cityRows.Count ? _cityRows[row] : null;
        internal Dwelling CityHome(int home) => _cityHomes != null && home < _cityHomes.Count ? _cityHomes[home] : null;

        internal void RequestCity(string noDistrict)
        {
            if (_cityJob == null) return;   // unloaded
            var begin = _cityJob.Begin();
            TakeCity();
            if (Version != _cityStarted && !_cityJob.Running && Time.unscaledTime >= _nextCity)
            {
                _nextCity = Time.unscaledTime + 2f;
                var ids = new Dictionary<Dwelling, int>();
                var homes = new List<Dwelling>();
                var rows = new List<CityRow>(_all.Count);
                foreach (var t in _all)
                {
                    var home = t.Dweller != null ? t.Dweller.Home : null;
                    var index = -1;
                    if (home != null && !ids.TryGetValue(home, out index)) { ids[home] = index = homes.Count; homes.Add(home); }
                    var row = new CityRow
                    {
                        District = DistrictOf(t) ?? noDistrict,
                        Home = index,
                        Log = t.Log.Clone(),
                        Needs = (NeedInfo[])t.NeedInfos.Clone(),
                    };
                    row.HasHomeTile = TileOf(home, out row.HomeX, out row.HomeY);
                    row.HasWorkTile = TileOf(t.Worker != null ? t.Worker.Workplace : null, out row.WorkX, out row.WorkY);
                    rows.Add(row);
                }
                _pendingRows = new List<Tracked>(_all);
                _pendingHomes = homes;
                var homeCount = homes.Count;
                if (_cityJob.Start(() => CityModel.Compute(rows, homeCount, CityWindow.IdleLimit, CommuteTargetMetres, MinSavedHours), Version))
                {
                    _cityStarted = Version;
                    TakeCity();
                }
            }
            _cityJob.End(begin);
        }

        private void TakeCity()
        {
            if (_cityJob == null || !_cityJob.TryTake(out var result, out _)) return;
            City = result;
            _cityRows = _pendingRows;
            _cityHomes = _pendingHomes;
            CitySerial++;
        }
    }
}
