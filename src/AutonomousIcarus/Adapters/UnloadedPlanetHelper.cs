using System;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Safe main-thread initialization and raw-heightfield checkout for unloaded DSP 0.10.35.29659 planets.
    /// Grounded in verified GameData.GetOrCreateFactory and PlanetFactory.Init bodies:
    /// - GetOrCreateFactory generates an unloaded copy, copies veinPool/veinGroups/vegePool/modData, then releases the copy.
    /// - Therefore planet.data remains null when !planet.loaded and must be checked out via PlanetData.GetUnloadedCopy.
    /// </summary>
    internal static class UnloadedPlanetHelper
    {
        public static bool TryGetOrCreateTargetFactory(
            int targetPlanetId,
            out PlanetData planet,
            out PlanetFactory factory,
            out string error)
        {
            planet = GameMain.data?.galaxy?.PlanetById(targetPlanetId);
            factory = null;

            if (planet == null)
            {
                error = $"Target planet #{targetPlanetId} not found.";
                return false;
            }

            if (planet.type == EPlanetType.Gas)
            {
                error = $"Planet '{planet.displayName}' is a Gas Giant and cannot be built on.";
                return false;
            }

            if (planet.factory != null)
            {
                factory = planet.factory;
            }
            else
            {
                // Acquire veinGroupsLock around initial unloaded factory creation to avoid racing background planet scans.
                if (planet.veinGroupsLock != null)
                {
                    lock (planet.veinGroupsLock)
                    {
                        factory = GameMain.data.GetOrCreateFactory(planet);
                    }
                }
                else
                {
                    factory = GameMain.data.GetOrCreateFactory(planet);
                }
            }

            if (factory == null)
            {
                error = $"Failed to initialize PlanetFactory for '{planet.displayName}'.";
                return false;
            }

            factory.platformSystem?.EnsureReformData();
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Obtains PlanetRawData safely whether the planet is loaded or unloaded.
        /// Callers MUST invoke CommitAndReleaseRawData in a finally block.
        /// </summary>
        public static PlanetRawData CheckoutRawData(PlanetData planet, out PlanetData unloadedCopy)
        {
            unloadedCopy = null;
            if (planet.loaded && planet.data != null)
            {
                return planet.data;
            }

            unloadedCopy = PlanetData.GetUnloadedCopy(planet);
            unloadedCopy.RegenerateRawDataImmediately();

            // Preserve any existing persisted terrain modifications on this unloaded planet.
            if (planet.modData != null && unloadedCopy.data != null)
            {
                byte[] copyMod = unloadedCopy.data.InitModData(planet.modData);
                if (copyMod != null && copyMod != planet.modData && copyMod.Length == planet.modData.Length)
                {
                    Buffer.BlockCopy(planet.modData, 0, copyMod, 0, planet.modData.Length);
                }
            }

            return unloadedCopy.data;
        }

        public static void CommitAndReleaseRawData(PlanetData planet, PlanetData unloadedCopy, bool commitModData)
        {
            if (unloadedCopy == null)
            {
                return;
            }

            try
            {
                if (commitModData && unloadedCopy.data?.modData != null)
                {
                    byte[] src = unloadedCopy.data.modData;
                    if (planet.modData == null || planet.modData.Length != src.Length)
                    {
                        planet.modData = new byte[src.Length];
                    }

                    Buffer.BlockCopy(src, 0, planet.modData, 0, src.Length);
                }
            }
            finally
            {
                PlanetData.ReleaseCopy(unloadedCopy);
            }
        }
    }
}
