using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TimberbornCityHeatMap
{
    public enum BudgetPart { Working, Travelling, Idle, Sleeping, Other }

    public sealed class TimeBudget
    {
        public const int MaxNeeds = 8;
        public float[] PartHours { get; } = new float[5];
        public float SampledHours { get; private set; }
        public float[] BelowWarningHours { get; } = new float[MaxNeeds];

        public void Sample(BudgetPart part, float hours, bool[] belowWarning)
        {
            if (hours <= 0 || float.IsNaN(hours)) return;
            PartHours[(int)part] += hours;
            SampledHours += hours;
            if (belowWarning == null) return;
            for (var i = 0; i < belowWarning.Length && i < MaxNeeds; i++)
                if (belowWarning[i]) BelowWarningHours[i] += hours;
        }

        public TimeBudget Clone()
        {
            var c = new TimeBudget { SampledHours = SampledHours };
            Array.Copy(PartHours, c.PartHours, PartHours.Length);
            Array.Copy(BelowWarningHours, c.BelowWarningHours, BelowWarningHours.Length);
            return c;
        }

        public float PerDay(BudgetPart p) => SampledHours < 1 ? 0 : PartHours[(int)p] / SampledHours * 24f;
        public float BelowWarningPerDay(int need) => SampledHours < 1 ? 0 : BelowWarningHours[need] / SampledHours * 24f;
    }

    public struct NeedInfo
    {
        public string Id, Name;
        public float DailyDelta, Maximum, HoursWarningThreshold;
        public float PointsPerHour => Math.Abs(DailyDelta) / 24f;
        public float WarningPoints => PointsPerHour * HoursWarningThreshold;
        public float HoursFullToWarning => PointsPerHour <= 0 ? 0 : Math.Max(0, (Maximum - WarningPoints) / PointsPerHour);
        public float RefillsPerDay => HoursFullToWarning <= 0 ? 0 : 24f / HoursFullToWarning;

        // Same test as the game's Need.IsBelowWarningThreshold: points at or below |DailyDelta|/24 x HoursWarningThreshold.
        public bool IsBelowWarning(float points) => points <= WarningPoints;

        // Needs that run down and hurt when low: a warning threshold above 0 (mod needs), or the game marks them
        // critical (stock hunger and thirst have threshold 0; their hurt point is 0 points). Critical needs first, so
        // the cap never drops them. The cap only bounds the per-character budget arrays; few needs pass the filter.
        public static NeedInfo[] WarningNeeds(IEnumerable<(NeedInfo Need, bool Critical)> all, int max)
        {
            var kept = all.Where(n => n.Need.DailyDelta < 0 && (n.Critical || n.Need.HoursWarningThreshold > 0)).ToList();
            return kept.Where(n => n.Critical).Concat(kept.Where(n => !n.Critical)).Take(max).Select(n => n.Need).ToArray();
        }
    }

    public struct Suggestion
    {
        public string Kind, Need;
        public float SavedHoursPerDay, NowHours, NowMetres, TargetMetres, CloserMetres;
        public int CharacterId;
    }

    public static class Suggestions
    {
        public static float MetresPerHour(CharacterLog log)
        {
            float metres = 0, hours = 0;
            foreach (var trip in log.Trips())
            {
                if (!(trip.Hours > 0)) continue;
                metres += trip.Metres;
                hours += trip.Hours;
            }
            return hours > 0 ? metres / hours : 0;
        }

        public static Suggestion? Commute(CharacterLog log, float targetMetres, float minSavedHours)
        {
            var outward = log.Average(TripKind.HomeToWork);
            var inward = log.Average(TripKind.WorkToHome);
            if (outward.Count == 0 && inward.Count == 0) return null;
            if (outward.Count == 0) outward = inward;
            if (inward.Count == 0) inward = outward;
            var speed = MetresPerHour(log);
            if (speed <= 0 || outward.Metres <= targetMetres) return null;
            var nowHours = outward.Hours + inward.Hours;
            var saved = nowHours - 2f * targetMetres / speed;
            if (saved < minSavedHours) return null;
            return new Suggestion
            {
                Kind = "commute", CharacterId = log.Id, NowHours = nowHours,
                NowMetres = outward.Metres, TargetMetres = targetMetres,
                CloserMetres = outward.Metres - targetMetres, SavedHoursPerDay = saved
            };
        }

        public static Suggestion? Need(CharacterLog log, int needIndex, NeedInfo need, float minHours)
        {
            var belowPerDay = log.Budget.BelowWarningPerDay(needIndex);
            var refills = need.RefillsPerDay;
            if (belowPerDay < minHours || refills <= 0) return null;
            // Only trips tagged with this need's category count: an untagged trip says nothing about this need.
            var category = NeedCategories.Of(need.Id);
            int count = 0;
            float hours = 0, metres = 0;
            foreach (var t in log.Trips())
                if (t.Kind == TripKind.Need && category != NeedCategory.Unknown && t.Category == category) { count++; hours += t.Hours; metres += t.Metres; }
            var speed = MetresPerHour(log);
            if (count == 0 || speed <= 0) return null;
            var trip = (Hours: hours / count, Metres: metres / count);
            // The time a closer building can save is at most the travel to it that was measured (trips x refills a day).
            var saved = Math.Min(belowPerDay, trip.Hours * refills);
            if (saved < minHours) return null;
            var closer = Math.Min(trip.Metres, saved / refills * speed);
            return new Suggestion
            {
                Kind = "need:" + need.Id, Need = need.Name, CharacterId = log.Id,
                NowHours = trip.Hours, NowMetres = trip.Metres, CloserMetres = closer,
                TargetMetres = trip.Metres - closer, SavedHoursPerDay = saved
            };
        }

        public static List<(string Kind, string Need, int Characters, float SavedHoursPerDay)> CityTop(IEnumerable<Suggestion> all, int n)
        {
            return all.GroupBy(s => s.Kind)
                .Select(g => (Kind: g.Key, Need: g.First().Need, Characters: g.Count(), SavedHoursPerDay: g.Sum(s => s.SavedHoursPerDay)))
                .OrderByDescending(s => s.SavedHoursPerDay).ThenBy(s => s.Kind, StringComparer.Ordinal)
                .Take(n).ToList();
        }

        public static string Text(Suggestion s)
        {
            return s.Kind == "commute"
                ? string.Format(CultureInfo.InvariantCulture,
                    "Estimate from recorded trips: commute takes {0:0.0} h a day ({1:0} m each way). A home within {2:0} m of work would free {3:0.0} h a day.",
                    s.NowHours, s.NowMetres, s.TargetMetres, s.SavedHoursPerDay)
                : string.Format(CultureInfo.InvariantCulture,
                    "Estimate from recorded trips: below the {0} warning {1:0.0} h a day. Need trips take {2:0.0} h ({3:0} m); {4:0} m closer ({5:0} m) would meet it before the warning.",
                    s.Need, s.SavedHoursPerDay, s.NowHours, s.NowMetres, s.CloserMetres, s.TargetMetres);
        }
    }
}
