using System;
using System.Collections.Generic;
using System.Linq;

namespace TimberbornCityHeatMap
{
    public struct HomeNeedDistance
    {
        public int Home;
        public int Residents;
        public float Food, Water, Leisure;
    }

    public static class NearbyPlaces
    {
        public static List<HomeNeedDistance> PerHome(IEnumerable<(int Home, CharacterLog Log)> residents)
        {
            var homes = new List<HomeNeedDistance>();
            foreach (var home in residents.GroupBy(r => r.Home))
            {
                float food = 0, water = 0, leisure = 0;
                int foodCount = 0, waterCount = 0, leisureCount = 0;
                foreach (var resident in home)
                    foreach (var trip in resident.Log.Trips())
                    {
                        if (trip.Kind != TripKind.Need) continue;
                        switch (trip.Category)
                        {
                            case NeedCategory.Food: food += trip.Metres; foodCount++; break;
                            case NeedCategory.Water: water += trip.Metres; waterCount++; break;
                            case NeedCategory.Leisure: leisure += trip.Metres; leisureCount++; break;
                        }
                    }
                homes.Add(new HomeNeedDistance
                {
                    Home = home.Key, Residents = home.Count(),
                    Food = foodCount == 0 ? -1f : food / foodCount,
                    Water = waterCount == 0 ? -1f : water / waterCount,
                    Leisure = leisureCount == 0 ? -1f : leisure / leisureCount
                });
            }
            homes.Sort((a, b) => a.Home.CompareTo(b.Home));
            return homes;
        }

        public static List<HomeNeedDistance> Far(IEnumerable<HomeNeedDistance> homes, NeedCategory category, int n)
        {
            if (category != NeedCategory.Food && category != NeedCategory.Water && category != NeedCategory.Leisure)
                return new List<HomeNeedDistance>();
            return homes.Where(h => Distance(h, category) >= 0)
                .OrderByDescending(h => Distance(h, category)).ThenBy(h => h.Home).Take(n).ToList();
        }

        private static float Distance(HomeNeedDistance home, NeedCategory category) =>
            category == NeedCategory.Food ? home.Food : category == NeedCategory.Water ? home.Water : home.Leisure;

        public static int Nearest(float x, float y, IReadOnlyList<(float X, float Y)> candidates, float maxDistance)
        {
            if (candidates == null || maxDistance < 0) return -1;
            var nearest = -1;
            double best = (double)maxDistance * maxDistance;
            for (var i = 0; i < candidates.Count; i++)
            {
                var dx = (double)candidates[i].X - x;
                var dy = (double)candidates[i].Y - y;
                var distance = dx * dx + dy * dy;
                if (distance <= best && (nearest < 0 || distance < best))
                {
                    nearest = i;
                    best = distance;
                }
            }
            return nearest;
        }
    }
}
