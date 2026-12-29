using System;
using System.Collections.Generic;
using System.Linq;

namespace TimberbornCityHeatMap
{
    // One tracked character as plain data, copied on the main thread for the City job. Home is an index into the
    // snapshot's homes (-1: no home); tiles are map columns, valid only when Has... is true.
    public struct CityRow
    {
        public string District;
        public int Home;
        public bool HasHomeTile, HasWorkTile;
        public int HomeX, HomeY, WorkX, WorkY;
        public CharacterLog Log;
        public NeedInfo[] Needs;
    }

    public struct DistrictLine
    {
        public string Name;
        public int Count, IdleCount;
        public float CommuteHours, CommuteMetres, TravelPerDay, IdlePerDay;
        public List<(string Kind, string Need, int Characters, float SavedHoursPerDay)> Top;
    }

    // What the City window and the big map's home and worst-commute marks show. Rows and homes are indices into the
    // snapshot the job was started from.
    public sealed class CityResult
    {
        public int Rows, Idle;
        public List<(int Row, float Hours, float Metres)> Worst;
        public List<DistrictLine> Districts;
        public List<HomeNeedDistance> Homes;
        public List<HomeNeedDistance> FarFood, FarWater;
        public List<(string Kind, string Need, int Characters, float SavedHoursPerDay)> Top;
        // Per home with a tile: average home-to-work hours of its residents with a commute.
        public List<(int Home, float Hours)> Commutes;
        // Per home: its tile (from its first resident), or HomeX = -1 without one.
        public int[] HomeX, HomeY;
    }

    // Pure: the aggregates once computed on the main thread from the tracker, now from a snapshot on any thread.
    public static class CityModel
    {
        public const int WorstCount = 10, FarCount = 5;

        // Share of the day idle, from the time budget once an hour is sampled, else from moving time by task.
        public static float IdleShare(CharacterLog log) =>
            log.Budget.SampledHours >= 1 ? log.Budget.PerDay(BudgetPart.Idle) / 24f : log.IdleShare;

        public static List<Suggestion> Suggest(CharacterLog log, NeedInfo[] needs, float commuteTargetMetres, float minSavedHours)
        {
            var list = new List<Suggestion>();
            var commute = Suggestions.Commute(log, commuteTargetMetres, minSavedHours);
            if (commute.HasValue) list.Add(commute.Value);
            for (var i = 0; i < needs.Length; i++)
            {
                var need = Suggestions.Need(log, i, needs[i], minSavedHours);
                if (need.HasValue) list.Add(need.Value);
            }
            return list;
        }

        public static CityResult Compute(IReadOnlyList<CityRow> rows, int homeCount, float idleLimit, float commuteTargetMetres, float minSavedHours)
        {
            var r = new CityResult { Rows = rows.Count };
            var suggestions = new List<Suggestion>[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                suggestions[i] = Suggest(rows[i].Log, rows[i].Needs, commuteTargetMetres, minSavedHours);
                if (IdleShare(rows[i].Log) > idleLimit) r.Idle++;
            }

            r.Worst = Enumerable.Range(0, rows.Count).Select(i => (Row: i, A: rows[i].Log.Average(TripKind.HomeToWork)))
                .Where(x => x.A.Count > 0).OrderByDescending(x => x.A.Hours).ThenBy(x => rows[x.Row].Log.Id).Take(WorstCount)
                .Select(x => (x.Row, x.A.Hours, x.A.Metres)).ToList();

            r.Districts = new List<DistrictLine>();
            foreach (var g in Enumerable.Range(0, rows.Count).GroupBy(i => rows[i].District).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var commutes = g.Select(i => rows[i].Log.Average(TripKind.HomeToWork)).Where(a => a.Count > 0).ToList();
                var sampled = g.Where(i => rows[i].Log.Budget.SampledHours >= 1).ToList();
                r.Districts.Add(new DistrictLine
                {
                    Name = g.Key,
                    Count = g.Count(),
                    CommuteHours = commutes.Count == 0 ? 0 : commutes.Average(a => a.Hours),
                    CommuteMetres = commutes.Count == 0 ? 0 : commutes.Average(a => a.Metres),
                    TravelPerDay = sampled.Count == 0 ? 0 : sampled.Average(i => rows[i].Log.Budget.PerDay(BudgetPart.Travelling)),
                    IdlePerDay = sampled.Count == 0 ? 0 : sampled.Average(i => rows[i].Log.Budget.PerDay(BudgetPart.Idle)),
                    IdleCount = g.Count(i => IdleShare(rows[i].Log) > idleLimit),
                    Top = Suggestions.CityTop(g.SelectMany(i => suggestions[i]), 1),
                });
            }

            var residents = new List<(int, CharacterLog)>();
            r.HomeX = new int[homeCount];
            r.HomeY = new int[homeCount];
            for (var h = 0; h < homeCount; h++) r.HomeX[h] = -1;
            var hours = new float[homeCount];
            var counts = new int[homeCount];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Home < 0) continue;
                residents.Add((row.Home, row.Log));
                if (row.HasHomeTile && r.HomeX[row.Home] < 0) { r.HomeX[row.Home] = row.HomeX; r.HomeY[row.Home] = row.HomeY; }
                var a = row.Log.Average(TripKind.HomeToWork);
                if (a.Count == 0) continue;
                hours[row.Home] += a.Hours;
                counts[row.Home]++;
            }
            r.Homes = NearbyPlaces.PerHome(residents);
            r.FarFood = NearbyPlaces.Far(r.Homes, NeedCategory.Food, FarCount);
            r.FarWater = NearbyPlaces.Far(r.Homes, NeedCategory.Water, FarCount);
            r.Commutes = new List<(int, float)>();
            for (var h = 0; h < homeCount; h++)
                if (counts[h] > 0 && r.HomeX[h] >= 0) r.Commutes.Add((h, hours[h] / counts[h]));
            r.Top = Suggestions.CityTop(suggestions.SelectMany(s => s), 5);
            return r;
        }

        // Big map need layer: each home with a tile and its residents' average need-trip metres for one category.
        public static List<(int Home, float Metres)> HomeNeeds(CityResult r, NeedCategory category)
        {
            var list = new List<(int, float)>();
            foreach (var d in r.Homes)
            {
                var m = category == NeedCategory.Food ? d.Food : category == NeedCategory.Water ? d.Water : d.Leisure;
                if (m >= 0 && r.HomeX[d.Home] >= 0) list.Add((d.Home, m));
            }
            return list;
        }
    }
}
