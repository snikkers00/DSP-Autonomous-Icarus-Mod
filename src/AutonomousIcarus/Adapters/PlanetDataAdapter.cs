using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;

namespace AutonomousIcarus.Adapters
{
    public sealed class PlanetDataAdapter : IPlanetDataAdapter
    {
        public IReadOnlyList<PlanetSummary> GetAllPlanets()
        {
            var result = new List<PlanetSummary>();
            GalaxyData galaxy = GameMain.data?.galaxy;
            if (galaxy == null || galaxy.stars == null)
            {
                return result;
            }

            for (int s = 0; s < galaxy.starCount; s++)
            {
                StarData star = galaxy.stars[s];
                if (star == null || star.planets == null) continue;

                for (int p = 0; p < star.planetCount; p++)
                {
                    PlanetData planet = star.planets[p];
                    if (planet == null) continue;
                    result.Add(BuildSummary(planet));
                }
            }

            return result;
        }

        public PlanetSummary GetPlanet(int planetId)
        {
            PlanetData planet = GameMain.data?.galaxy?.PlanetById(planetId);
            return planet == null ? null : BuildSummary(planet);
        }

        public bool IsGasGiant(int planetId)
        {
            PlanetData planet = GameMain.data?.galaxy?.PlanetById(planetId);
            return planet == null || planet.type == EPlanetType.Gas;
        }

        public bool PlanetExists(int planetId)
        {
            return planetId > 0 && GameMain.data?.galaxy?.PlanetById(planetId) != null;
        }

        private static PlanetSummary BuildSummary(PlanetData planet)
        {
            int ilsCount = 0;
            PlanetTransport transport = planet.factory?.transport;
            if (transport != null && transport.stationPool != null)
            {
                int cursor = transport.stationCursor;
                for (int i = 1; i < cursor && i < transport.stationPool.Length; i++)
                {
                    StationComponent st = transport.stationPool[i];
                    if (IlsMaterialSourceAdapter.IsEligibleHubIls(st, i))
                    {
                        ilsCount++;
                    }
                }
            }

            return new PlanetSummary
            {
                PlanetId = planet.id,
                StarId = planet.star != null ? planet.star.id : 0,
                DisplayName = planet.displayName,
                IsGasGiant = planet.type == EPlanetType.Gas,
                HasFactory = planet.factory != null,
                IlsStationCount = ilsCount
            };
        }
    }
}
