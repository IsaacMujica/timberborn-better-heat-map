using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TimberbornCityHeatMap
{
    public enum Place { None, Home, Work, Other }
    public enum TripKind : byte { HomeToWork, WorkToHome, Need }
    public enum NeedCategory : byte { Unknown, Food, Water, Leisure }

    public static class NeedRise
    {
        // Ids of every need that runs down (daily delta below 0), in game order, with no warning or count limit.
        public static string[] Decaying(IEnumerable<(string Id, float DailyDelta)> specs)
        {
            var ids = new List<string>();
            foreach (var (id, delta) in specs) if (delta < 0 && !string.IsNullOrEmpty(id)) ids.Add(id);
            return ids.ToArray();
        }

        // Index of the need whose points rose most from `before` to `after`, or -1 when none rose.
        public static int MostRisen(float[] before, float[] after)
        {
            var best = -1;
            var rise = 0f;
            for (var i = 0; i < Math.Min(before.Length, after.Length); i++)
            {
                var d = after[i] - before[i];
                if (d > rise) { rise = d; best = i; }
            }
            return best;
        }
    }

    public static class NeedCategories
    {
        public static NeedCategory Of(string needId)
        {
            if (string.IsNullOrEmpty(needId)) return NeedCategory.Unknown;
            if (needId.IndexOf("Hunger", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Food", StringComparison.OrdinalIgnoreCase) >= 0) return NeedCategory.Food;
            if (needId.IndexOf("Thirst", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0) return NeedCategory.Water;
            if (needId.IndexOf("Sleep", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Shelter", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Injur", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Contamin", StringComparison.OrdinalIgnoreCase) >= 0
                || needId.IndexOf("Bad", StringComparison.OrdinalIgnoreCase) >= 0) return NeedCategory.Unknown;
            return NeedCategory.Leisure;
        }
    }

    public struct Trip
    {
        public TripKind Kind;
        public NeedCategory Category;
        public float StartHour, Hours, Metres;
        public short FromX, FromY, ToX, ToY;
    }

    public sealed class CharacterLog
    {
        public const int TripCapacity = 16;
        private static readonly int WorkGroup = TaskGroups.Classify("ProduceWorkplaceBehavior");
        private static readonly int IdleGroup = TaskGroups.Classify("WanderRootBehavior");
        private static readonly IReadOnlyDictionary<string, int> EmptyDebuffs =
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>());

        private readonly Trip[] _trips = new Trip[TripCapacity];
        private int _tripCount, _nextTrip;
        private int? _lastWorkDay;
        private Place _from;
        private float _startHour, _startMetres;
        private short _fromX, _fromY;
        private Dictionary<string, int> _atWork, _onTheWay;

        public int Id { get; }
        public TimeBudget Budget { get; } = new TimeBudget();
        public string Name { get; set; }
        public float[] TaskSeconds { get; } = new float[TaskGroups.Count];
        public float WalkMetres { get; private set; }
        public float ZiplineMetres { get; private set; }
        public float TotalMetres => WalkMetres + ZiplineMetres;
        public int Workdays { get; private set; }
        public bool OnTheWay => _from != Place.None;
        public IReadOnlyDictionary<string, int> DebuffsAtWork => _atWork ?? EmptyDebuffs;
        public IReadOnlyDictionary<string, int> DebuffsOnTheWay => _onTheWay ?? EmptyDebuffs;

        public CharacterLog(int id, string name)
        {
            Id = id;
            Name = name;
        }

        // A copy for background jobs: the main thread keeps writing the original.
        public CharacterLog Clone() => new CharacterLog(this);

        private CharacterLog(CharacterLog o)
        {
            Id = o.Id;
            Name = o.Name;
            Budget = o.Budget.Clone();
            Array.Copy(o._trips, _trips, TripCapacity);
            Array.Copy(o.TaskSeconds, TaskSeconds, TaskSeconds.Length);
            _tripCount = o._tripCount;
            _nextTrip = o._nextTrip;
            _lastWorkDay = o._lastWorkDay;
            _from = o._from;
            _startHour = o._startHour;
            _startMetres = o._startMetres;
            _fromX = o._fromX;
            _fromY = o._fromY;
            if (o._atWork != null) _atWork = new Dictionary<string, int>(o._atWork);
            if (o._onTheWay != null) _onTheWay = new Dictionary<string, int>(o._onTheWay);
            WalkMetres = o.WalkMetres;
            ZiplineMetres = o.ZiplineMetres;
            Workdays = o.Workdays;
        }

        public void AddMove(int group, float seconds, float metres, bool zipline, int day)
        {
            if (float.IsNaN(seconds) || seconds < 0) seconds = 0;
            if (float.IsNaN(metres) || metres < 0) metres = 0;
            if (group >= 0 && group < TaskSeconds.Length) TaskSeconds[group] += seconds;
            if (zipline) ZiplineMetres += metres;
            else WalkMetres += metres;
            if (group == WorkGroup && _lastWorkDay != day)
            {
                Workdays++;
                _lastWorkDay = day;
            }
        }

        public void Exit(Place from, float hour, int x, int y)
        {
            if (from != Place.Home && from != Place.Work && from != Place.Other) return;
            _from = from;
            _startHour = hour;
            _startMetres = TotalMetres;
            _fromX = (short)x;
            _fromY = (short)y;
        }

        public void Enter(Place to, float hour, int x, int y)
        {
            if (!OnTheWay) return;
            TripKind? kind = null;
            if (_from == Place.Home && to == Place.Work) kind = TripKind.HomeToWork;
            else if (_from == Place.Work && to == Place.Home) kind = TripKind.WorkToHome;
            else if ((_from == Place.Home || _from == Place.Work) && to == Place.Other) kind = TripKind.Need;
            if (kind.HasValue)
            {
                _trips[_nextTrip] = new Trip
                {
                    Kind = kind.Value, StartHour = _startHour,
                    Hours = Math.Max(0, hour - _startHour), Metres = TotalMetres - _startMetres,
                    FromX = _fromX, FromY = _fromY, ToX = (short)x, ToY = (short)y
                };
                _nextTrip = (_nextTrip + 1) % TripCapacity;
                if (_tripCount < TripCapacity) _tripCount++;
            }
            _from = Place.None;
        }

        public bool LastNeedTripUntagged
        {
            get
            {
                if (_tripCount == 0) return false;
                var last = _trips[(_nextTrip - 1 + TripCapacity) % TripCapacity];
                return last.Kind == TripKind.Need && last.Category == NeedCategory.Unknown;
            }
        }

        public void TagLastNeedTrip(NeedCategory category)
        {
            if (_tripCount == 0) return;
            var index = (_nextTrip - 1 + TripCapacity) % TripCapacity;
            if (_trips[index].Kind == TripKind.Need && _trips[index].Category == NeedCategory.Unknown)
                _trips[index].Category = category;
        }

        public IReadOnlyList<Trip> Trips()
        {
            var trips = new List<Trip>(_tripCount);
            for (var i = 0; i < _tripCount; i++)
                trips.Add(_trips[(_nextTrip - 1 - i + TripCapacity) % TripCapacity]);
            return trips;
        }

        public (int Count, float Hours, float Metres) Average(TripKind kind)
        {
            var count = 0;
            float hours = 0, metres = 0;
            for (var i = 0; i < _tripCount; i++)
            {
                var trip = _trips[i];
                if (trip.Kind != kind) continue;
                count++;
                hours += trip.Hours;
                metres += trip.Metres;
            }
            return count == 0 ? (0, 0f, 0f) : (count, hours / count, metres / count);
        }

        public (int Count, float Hours, float Metres) Average(TripKind kind, NeedCategory category)
        {
            var count = 0;
            float hours = 0, metres = 0;
            for (var i = 0; i < _tripCount; i++)
            {
                var trip = _trips[i];
                if (trip.Kind != kind || trip.Category != category) continue;
                count++;
                hours += trip.Hours;
                metres += trip.Metres;
            }
            return count == 0 ? (0, 0f, 0f) : (count, hours / count, metres / count);
        }

        public void Debuff(string name, bool atWork)
        {
            if (string.IsNullOrEmpty(name)) return;
            Dictionary<string, int> counts;
            if (atWork) counts = _atWork ?? (_atWork = new Dictionary<string, int>());
            else if (OnTheWay) counts = _onTheWay ?? (_onTheWay = new Dictionary<string, int>());
            else return;
            counts.TryGetValue(name, out var count);
            counts[name] = count + 1;
        }

        internal float TotalTaskSeconds
        {
            get
            {
                float total = 0;
                foreach (var seconds in TaskSeconds) total += seconds;
                return total;
            }
        }

        public float IdleShare => TotalTaskSeconds > 0 ? TaskSeconds[IdleGroup] / TotalTaskSeconds : 0;
    }

    public sealed class CharacterLogs
    {
        private readonly Dictionary<int, CharacterLog> _logs = new Dictionary<int, CharacterLog>();
        public int Count => _logs.Count;
        public IEnumerable<CharacterLog> All => _logs.Values;

        public CharacterLog GetOrAdd(int id, string name)
        {
            if (!_logs.TryGetValue(id, out var log))
            {
                log = new CharacterLog(id, name);
                _logs.Add(id, log);
            }
            return log;
        }

        public bool TryGet(int id, out CharacterLog log) => _logs.TryGetValue(id, out log);
        public void Remove(int id) => _logs.Remove(id);
        public void Clear() => _logs.Clear();

        public List<CharacterLog> WorstCommutes(int n)
        {
            var logs = new List<CharacterLog>();
            if (n <= 0) return logs;
            foreach (var log in All)
                if (log.Average(TripKind.HomeToWork).Count > 0) logs.Add(log);
            logs.Sort((a, b) =>
            {
                var order = b.Average(TripKind.HomeToWork).Hours.CompareTo(a.Average(TripKind.HomeToWork).Hours);
                return order != 0 ? order : a.Id.CompareTo(b.Id);
            });
            if (logs.Count > n) logs.RemoveRange(n, logs.Count - n);
            return logs;
        }

        public int IdleOver(float share)
        {
            var count = 0;
            foreach (var log in All)
                if (log.TotalTaskSeconds > 0 && log.IdleShare > share) count++;
            return count;
        }
    }
}
