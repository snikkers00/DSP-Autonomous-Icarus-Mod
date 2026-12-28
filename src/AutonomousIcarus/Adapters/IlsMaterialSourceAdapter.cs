using System.Collections.Generic;
using System.Linq;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Adapters
{
    public sealed class IlsMaterialSourceAdapter : IMaterialSourceAdapter
    {
        private struct DeductionStep
        {
            public StationComponent Station;
            public int ItemId;
            public int Count;
            public int Inc;
        }

        public static bool IsEligibleHubIls(StationComponent station, int poolIndex)
        {
            // Explicitly exclude Orbital Collectors (isCollector) and Advanced Mining Machines Mk.II (isVeinCollector),
            // because Orbital Collectors also have isStellar == true.
            return station != null
                && station.id == poolIndex
                && station.isStellar
                && !station.isCollector
                && !station.isVeinCollector
                && station.storage != null;
        }

        public bool IsValidSourceHub(int planetId, out string reason)
        {
            PlanetData planet = GameMain.data?.galaxy?.PlanetById(planetId);
            if (planet == null)
            {
                reason = "Source Hub planet does not exist.";
                return false;
            }

            if (planet.type == EPlanetType.Gas)
            {
                reason = "Gas Giants cannot serve as a Source Hub.";
                return false;
            }

            List<StationComponent> stations = GetHubIlsStations(planet);
            if (stations.Count == 0)
            {
                reason = $"No active Interstellar Logistics Stations (ILS) found on {planet.displayName}.";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        public IReadOnlyDictionary<int, int> GetAvailableIlsItems(int hubPlanetId)
        {
            var totals = new Dictionary<int, int>();
            PlanetData planet = GameMain.data?.galaxy?.PlanetById(hubPlanetId);
            if (planet == null || planet.type == EPlanetType.Gas)
            {
                return totals;
            }

            List<StationComponent> stations = GetHubIlsStations(planet);
            for (int s = 0; s < stations.Count; s++)
            {
                StationStore[] storage = stations[s].storage;
                for (int slot = 0; slot < storage.Length; slot++)
                {
                    int itemId = storage[slot].itemId;
                    int count = storage[slot].count;
                    if (itemId <= 0 || count <= 0) continue;

                    totals[itemId] = totals.TryGetValue(itemId, out int cur) ? cur + count : count;
                }
            }

            return totals;
        }

        public DeductionResult TryDeductAtomically(int hubPlanetId, IReadOnlyList<MaterialRequirement> requirements)
        {
            var result = new DeductionResult();
            if (requirements == null || requirements.Count == 0)
            {
                result.Succeeded = true;
                return result;
            }

            PlanetData planet = GameMain.data?.galaxy?.PlanetById(hubPlanetId);
            if (planet == null || planet.type == EPlanetType.Gas)
            {
                result.ErrorMessage = "Source Hub planet is invalid or is a Gas Giant.";
                return result;
            }

            List<StationComponent> stations = GetHubIlsStations(planet);
            if (stations.Count == 0)
            {
                result.ErrorMessage = "No active ILS stations found on Source Hub planet.";
                return result;
            }

            // Phase 1: Main-thread simultaneous 100% pre-check across all hub ILS stations.
            IReadOnlyDictionary<int, int> available = GetAvailableIlsItems(hubPlanetId);
            for (int i = 0; i < requirements.Count; i++)
            {
                MaterialRequirement req = requirements[i];
                if (req.Count <= 0) continue;
                int have = available.TryGetValue(req.ItemId, out int c) ? c : 0;
                if (have < req.Count)
                {
                    result.ErrorMessage = $"Insufficient ILS stock for item #{req.ItemId} ({have}/{req.Count}).";
                    return result;
                }
            }

            // Phase 2: Atomic deduction in deterministic ascending station.id order with lossless rollback log.
            var executed = new List<DeductionStep>();
            var deductedMap = new Dictionary<int, int>();

            for (int i = 0; i < requirements.Count; i++)
            {
                MaterialRequirement req = requirements[i];
                if (req.Count <= 0) continue;

                int remaining = req.Count;
                for (int s = 0; s < stations.Count && remaining > 0; s++)
                {
                    StationComponent st = stations[s];
                    if (!HasSlotForItem(st, req.ItemId, out int slotCount) || slotCount <= 0)
                    {
                        continue;
                    }

                    int takeId = req.ItemId;
                    int takeCount = remaining < slotCount ? remaining : slotCount;
                    st.TakeItem(ref takeId, ref takeCount, out int takenInc);

                    if (takeCount > 0)
                    {
                        executed.Add(new DeductionStep
                        {
                            Station = st,
                            ItemId = req.ItemId,
                            Count = takeCount,
                            Inc = takenInc
                        });

                        deductedMap[req.ItemId] = deductedMap.TryGetValue(req.ItemId, out int prev)
                            ? prev + takeCount
                            : takeCount;

                        remaining -= takeCount;
                    }
                }

                if (remaining > 0)
                {
                    // Defensive rollback: another system mutated a station mid-deduction; restore everything atomically.
                    for (int r = executed.Count - 1; r >= 0; r--)
                    {
                        DeductionStep step = executed[r];
                        step.Station.AddItem(step.ItemId, step.Count, step.Inc);
                    }

                    result.Succeeded = false;
                    result.ErrorMessage = $"Atomic deduction aborted for item #{req.ItemId} ({remaining} short); rolled back.";
                    return result;
                }
            }

            result.Succeeded = true;
            result.DeductedItems = deductedMap
                .OrderBy(kv => kv.Key)
                .Select(kv => new MaterialRequirement(kv.Key, kv.Value))
                .ToList();
            return result;
        }

        public RefundResult RefundToHub(int hubPlanetId, IReadOnlyList<MaterialRequirement> items)
        {
            var result = new RefundResult();
            if (items == null || items.Count == 0)
            {
                return result;
            }

            PlanetData planet = GameMain.data?.galaxy?.PlanetById(hubPlanetId);
            List<StationComponent> stations = (planet != null && planet.type != EPlanetType.Gas)
                ? GetHubIlsStations(planet)
                : new List<StationComponent>();

            for (int i = 0; i < items.Count; i++)
            {
                MaterialRequirement req = items[i];
                if (req.Count <= 0) continue;

                int remaining = req.Count;
                int returned = 0;

                for (int s = 0; s < stations.Count && remaining > 0; s++)
                {
                    StationComponent st = stations[s];
                    if (!HasSlotForItem(st, req.ItemId, out _))
                    {
                        continue;
                    }

                    int added = st.AddItem(req.ItemId, remaining, 0);
                    if (added > 0)
                    {
                        returned += added;
                        remaining -= added;
                    }
                }

                if (returned > 0)
                {
                    result.ReturnedToHub.Add(new MaterialRequirement(req.ItemId, returned));
                }

                if (remaining > 0)
                {
                    // Automatic fallback to Claimable Refund Escrow Buffer when stations are full, reconfigured, or demolished.
                    result.OverflowToEscrow.Add(new MaterialRequirement(req.ItemId, remaining));
                }
            }

            return result;
        }

        public int TryGiveToPlayerInventory(int itemId, int count)
        {
            Player player = GameMain.mainPlayer;
            if (player == null || itemId <= 0 || count <= 0)
            {
                return 0;
            }

            // throwTrash = false so unclaimable overflow stays safely in Escrow rather than littering the ground.
            return player.TryAddItemToPackage(itemId, count, 0, throwTrash: false, objId: 0, trashLife: false);
        }

        private static List<StationComponent> GetHubIlsStations(PlanetData planet)
        {
            var list = new List<StationComponent>();
            PlanetTransport transport = planet?.factory?.transport;
            if (transport == null || transport.stationPool == null)
            {
                return list;
            }

            int cursor = transport.stationCursor;
            for (int i = 1; i < cursor && i < transport.stationPool.Length; i++)
            {
                StationComponent st = transport.stationPool[i];
                if (IsEligibleHubIls(st, i))
                {
                    list.Add(st);
                }
            }

            return list;
        }

        private static bool HasSlotForItem(StationComponent station, int itemId, out int totalCount)
        {
            totalCount = 0;
            bool hasSlot = false;
            StationStore[] storage = station.storage;
            if (storage == null) return false;

            for (int i = 0; i < storage.Length; i++)
            {
                if (storage[i].itemId == itemId)
                {
                    hasSlot = true;
                    totalCount += storage[i].count;
                }
            }

            return hasSlot;
        }
    }
}
