using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using UnityEngine;

namespace AutonomousIcarus.Adapters
{
    /// <summary>
    /// Auto-Foundations (item 1131) & Soil Pile (sandCount) estimator/applier grounded in verified
    /// DSP 0.10.35.29659 ComputeFlattenTerrainReform / FlattenTerrainReform / PlatformSystem internals.
    ///
    /// Key invariants:
    /// - Respects EnableTerrainFlattening config toggle for clean A/B testing on natural vs flattened terrain.
    /// - Keeps raw height modification (modData), visual foundation tiles (PlatformSystem.reformData),
    ///   and building placement on the EXACT same elevation datum:
    ///     * Flattening ON, !planet.levelized -> planet.realRadius + 0.2f (DSP's exact modLevel=3 datum).
    ///     * Flattening ON, planet.levelized  -> snapped levelized plane >= planet.realRadius + 0.2f.
    ///     * Flattening OFF                   -> natural unmodified surface height (QueryModifiedHeight).
    /// - Flattens smoothly across the full pad (no steep unwalkable drop beside miners) while keeping
    ///   veinBuried = false so mineral veins sit flush and exposed right on top of the flattened surface.
    /// - On loaded planets, updates modData via SetHeightMapModLevel, syncs PlatformSystem.reformDataBuffer,
    ///   refreshes dirty visual meshes + heightmap, and marks PlanetPhysics colliders dirty + refreshes colliders.
    /// </summary>
    public sealed class PlatformTerrainReformAdapter : ITerrainReformAdapter
    {
        private const int DefaultFoundationReformType = 1; // Standard foundation tile
        private const float DefaultFade0 = 3f;

        private readonly Func<bool> _isTerrainFlatteningEnabled;

        public PlatformTerrainReformAdapter(Func<bool> isTerrainFlatteningEnabled = null)
        {
            _isTerrainFlatteningEnabled = isTerrainFlatteningEnabled ?? (() => true);
        }

        public bool IsTerrainFlatteningEnabled => _isTerrainFlatteningEnabled();

        public TerrainReformEstimate EstimateReform(
            int targetPlanetId,
            ReservedFootprint footprint,
            TemplateSnapshot snapshot)
        {
            if (footprint == null)
            {
                return Invalid("Footprint is null.");
            }

            if (!_isTerrainFlatteningEnabled())
            {
                return new TerrainReformEstimate
                {
                    IsValid = true,
                    RequiredFoundations = 0,
                    CostSandCount = 0,
                    GetSandCount = 0
                };
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(targetPlanetId, out PlanetData planet, out PlanetFactory factory, out string err))
            {
                return Invalid(err);
            }

            PlanetData tempCopy = null;
            try
            {
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);
                if (rawData == null)
                {
                    return Invalid($"Unable to resolve PlanetRawData for '{planet.displayName}'.");
                }

                CollectFootprintReformTargets(
                    planet,
                    factory,
                    rawData,
                    footprint,
                    snapshot,
                    out Vector3 center,
                    out float radius,
                    out List<Vector3> samplePoints,
                    out List<int> unreformedTileIndices);

                if (samplePoints.Count == 0)
                {
                    return new TerrainReformEstimate
                    {
                        IsValid = true,
                        RequiredFoundations = 0,
                        CostSandCount = 0,
                        GetSandCount = 0
                    };
                }

                ComputeHeightfieldChanges(
                    planet,
                    rawData,
                    samplePoints,
                    center,
                    radius,
                    out Dictionary<int, int> _,
                    out int costSand,
                    out int getSand);

                return new TerrainReformEstimate
                {
                    IsValid = true,
                    RequiredFoundations = unreformedTileIndices.Count,
                    CostSandCount = costSand,
                    GetSandCount = getSand
                };
            }
            catch (Exception ex)
            {
                return Invalid($"Terrain estimation error: {ex.Message}");
            }
            finally
            {
                UnloadedPlanetHelper.CommitAndReleaseRawData(planet, tempCopy, commitModData: false);
            }
        }

        public bool TryApplyReform(
            int targetPlanetId,
            ReservedFootprint footprint,
            TemplateSnapshot snapshot,
            long expectedNetSandDelta,
            out string error)
        {
            if (footprint == null)
            {
                error = "Footprint is null.";
                return false;
            }

            if (!_isTerrainFlatteningEnabled())
            {
                error = string.Empty;
                return true;
            }

            if (!UnloadedPlanetHelper.TryGetOrCreateTargetFactory(targetPlanetId, out PlanetData planet, out PlanetFactory factory, out error))
            {
                return false;
            }

            PlanetData tempCopy = null;
            bool shouldCommitModData = false;
            try
            {
                PlanetRawData rawData = UnloadedPlanetHelper.CheckoutRawData(planet, out tempCopy);
                if (rawData == null)
                {
                    error = $"Unable to checkout PlanetRawData for '{planet.displayName}'.";
                    return false;
                }

                CollectFootprintReformTargets(
                    planet,
                    factory,
                    rawData,
                    footprint,
                    snapshot,
                    out Vector3 center,
                    out float radius,
                    out List<Vector3> samplePoints,
                    out List<int> unreformedTileIndices);

                if (samplePoints.Count == 0)
                {
                    error = string.Empty;
                    return true;
                }

                ComputeHeightfieldChanges(
                    planet,
                    rawData,
                    samplePoints,
                    center,
                    radius,
                    out Dictionary<int, int> levelChanges,
                    out _,
                    out _);

                // 1. Write PlatformSystem foundation tiles (pure byte-array write; safe on unloaded planets).
                PlatformSystem platform = factory.platformSystem;
                platform.EnsureReformData();
                for (int i = 0; i < unreformedTileIndices.Count; i++)
                {
                    int idx = unreformedTileIndices[i];
                    if (idx >= 0 && platform.reformData != null && idx < platform.reformData.Length)
                    {
                        if (!platform.IsReformBanned(idx))
                        {
                            platform.SetReformType(idx, DefaultFoundationReformType);
                        }
                    }
                }

                // 2. Apply terrain heightfield modification levels consistently with DSP's modData datum.
                ushort[] heightData = rawData.heightData;
                short baseHeight = (short)Mathf.RoundToInt((planet.realRadius + 0.2f) * 100f);
                bool levelized = planet.levelized;
                int targetPlane = Mathf.RoundToInt((center.magnitude - 0.2f - planet.realRadius) / 1.3333333f);
                int minLevelizedHeight = targetPlane * 133 + baseHeight - 60;

                foreach (KeyValuePair<int, int> kv in levelChanges)
                {
                    if (kv.Value <= 0) continue;

                    ushort h = heightData[kv.Key];
                    if (levelized && h < minLevelizedHeight)
                    {
                        continue;
                    }

                    if (levelized && rawData.GetModLevel(kv.Key) < 3)
                    {
                        rawData.SetModPlane(kv.Key, targetPlane);
                    }

                    if (planet.loaded && tempCopy == null)
                    {
                        planet.SetHeightMapModLevel(kv.Key, kv.Value);
                    }
                    else
                    {
                        rawData.SetModLevel(kv.Key, kv.Value);
                    }
                }

                shouldCommitModData = tempCopy != null;

                // 3. Exposed veins guarantee (veinBuried = false): never bury veins; place unburied veins flush on the new surface.
                EnsureNearbyVeinsRemainExposed(planet, factory, rawData, center, radius + DefaultFade0 + 9f);

                // 4. Refresh GPU reform buffer, visual meshes, heightmap, and PlanetPhysics colliders on loaded planets.
                if (planet.loaded && tempCopy == null)
                {
                    if (platform.reformDataBuffer != null && platform.reformData != null)
                    {
                        platform.reformDataBuffer.SetData(platform.reformData);
                    }

                    bool dirty = planet.UpdateDirtyMeshes();
                    if (GameMain.isRunning && dirty)
                    {
                        factory.RenderLocalPlanetHeightmap();
                    }

                    if (dirty)
                    {
                        PlanetAlgorithm.CalcLandPercent(planet);
                    }

                    if (planet.physics != null)
                    {
                        planet.physics.SetPlanetPhysicsColliderDirty();
                        planet.physics.RefreshColliders();
                    }
                }

                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                shouldCommitModData = false;
                error = $"Failed applying terrain reform: {ex.Message}";
                return false;
            }
            finally
            {
                UnloadedPlanetHelper.CommitAndReleaseRawData(planet, tempCopy, shouldCommitModData);
            }
        }

        /// <summary>
        /// Resolves the exact build surface radius that matches terrain height after (or without) flattening:
        /// - Flattening ON &amp; !levelized: planet.realRadius + 0.2f (DSP's exact modLevel=3 flattened datum).
        /// - Flattening ON &amp; levelized: snapped levelized plane >= planet.realRadius + 0.2f.
        /// - Flattening OFF: actual local modified ground height from rawData.QueryModifiedHeight.
        /// </summary>
        public static float ResolveBuildElevation(PlanetData planet, PlanetRawData rawData, Vector3 anchorDir, bool flatteningEnabled)
        {
            float seaLevel = planet.realRadius + 0.2f;
            Vector3 dir = anchorDir.sqrMagnitude > 1e-6f ? anchorDir.normalized : Vector3.right;

            if (!flatteningEnabled)
            {
                if (rawData == null)
                {
                    return seaLevel;
                }

                return Mathf.Max(seaLevel, rawData.QueryModifiedHeight(dir * planet.realRadius));
            }

            if (!planet.levelized || rawData == null)
            {
                return seaLevel;
            }

            float localHeight = rawData.QueryHeight(dir * planet.realRadius);
            int plane = Mathf.Max(0, Mathf.RoundToInt((localHeight - seaLevel) / 1.3333333f));
            return seaLevel + plane * 1.3333333f;
        }

        private static void CollectFootprintReformTargets(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            ReservedFootprint footprint,
            TemplateSnapshot snapshot,
            out Vector3 center,
            out float radius,
            out List<Vector3> samplePoints,
            out List<int> unreformedTileIndices)
        {
            samplePoints = new List<Vector3>();
            unreformedTileIndices = new List<int>();

            Vector3 rawAnchor = new Vector3(footprint.AnchorX, footprint.AnchorY, footprint.AnchorZ);
            Vector3 anchorDir = rawAnchor.sqrMagnitude > 1f ? rawAnchor.normalized : Vector3.right;
            float surfaceRadius = ResolveBuildElevation(planet, rawData, anchorDir, flatteningEnabled: true);
            center = anchorDir * surfaceRadius;

            int widthGrids = Math.Max(4, snapshot?.AreaWidth ?? 8);
            int heightGrids = Math.Max(4, snapshot?.AreaHeight ?? 8);

            // 1 DSP building grid ~ 1.25m; step every 2.5m to cover every reform tile cleanly without gaps.
            float halfW = widthGrids * 0.65f + 2.0f;
            float halfH = heightGrids * 0.65f + 2.0f;
            radius = Mathf.Sqrt(halfW * halfW + halfH * halfH);

            Quaternion frame = Maths.SphericalRotation(center, footprint.AnchorYawDeg);
            Vector3 right = frame * Vector3.right;
            Vector3 forward = frame * Vector3.forward;

            PlatformSystem platform = factory.platformSystem;
            platform.EnsureReformData();
            var seenIndices = new HashSet<int>();

            const float stepMeters = 2.5f;
            for (float x = -halfW; x <= halfW; x += stepMeters)
            {
                for (float z = -halfH; z <= halfH; z += stepMeters)
                {
                    Vector3 p = (center + right * x + forward * z).normalized * surfaceRadius;

                    // Flatten continuously across the entire pad (matches vanilla FlattenTerrainReform with veinBuried=false)
                    // so there is never a steep unwalkable drop beside miners; veins stay exposed on the flattened surface.
                    samplePoints.Add(p);

                    int reformIdx = platform.GetReformIndexForPosition(p);
                    if (reformIdx >= 0 && platform.reformData != null && reformIdx < platform.reformData.Length)
                    {
                        if (seenIndices.Add(reformIdx) && !platform.IsReformBanned(reformIdx))
                        {
                            int curType = platform.GetReformType(reformIdx);
                            if (!platform.IsTerrainReformed(curType))
                            {
                                unreformedTileIndices.Add(reformIdx);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Exact port of DSP 0.10.35.29659 PlanetFactory.ComputeFlattenTerrainReform operating on a supplied PlanetRawData.
        /// </summary>
        private static void ComputeHeightfieldChanges(
            PlanetData planet,
            PlanetRawData data,
            List<Vector3> points,
            Vector3 center,
            float radius,
            out Dictionary<int, int> levelChanges,
            out int costSandCount,
            out int getSandCount)
        {
            levelChanges = new Dictionary<int, int>();
            costSandCount = 0;
            getSandCount = 0;

            Quaternion q = Maths.SphericalRotation(center, 22.5f);
            float realRadius = planet.realRadius;
            float targetElevation = center.magnitude;
            int targetHeightInt = Mathf.RoundToInt(targetElevation * 100f);
            Vector3[] vertices = data.vertices;
            ushort[] heightData = data.heightData;

            float centerDelta = ((float)(int)heightData[data.QueryIndex(center)] - targetElevation * 100f) * 0.01f * 2f;
            float fade0 = DefaultFade0 + Mathf.Min(9f, Mathf.Abs(centerDelta));
            float outerRadius = radius + fade0;
            float outerRadiusSqr = outerRadius * outerRadius;
            float vertexSpacing = realRadius * Mathf.PI / (planet.precision * 2f);
            int searchSteps = Mathf.CeilToInt(outerRadius * 1.414f / vertexSpacing * 1.5f + 0.5f);

            Vector3[] probeCenters =
            {
                center,
                center + q * (new Vector3(0f, 0f, 1.414f) * outerRadius),
                center + q * (new Vector3(0f, 0f, -1.414f) * outerRadius),
                center + q * (new Vector3(1.414f, 0f, 0f) * outerRadius),
                center + q * (new Vector3(-1.414f, 0f, 0f) * outerRadius),
                center + q * (new Vector3(1f, 0f, 1f) * outerRadius),
                center + q * (new Vector3(-1f, 0f, -1f) * outerRadius),
                center + q * (new Vector3(1f, 0f, -1f) * outerRadius),
                center + q * (new Vector3(-1f, 0f, 1f) * outerRadius)
            };

            int stride = data.stride;
            int dataLength = data.dataLength;
            const float coreSqrDist = 8f;
            float fade0Sqr = fade0 * fade0;
            int pointsCount = points.Count;

            for (int pIdx = 0; pIdx < probeCenters.Length; pIdx++)
            {
                int baseIdx = data.QueryIndex(probeCenters[pIdx]);
                for (int j = -searchSteps; j <= searchSteps; j++)
                {
                    int rowIdx = baseIdx + j * stride;
                    if (rowIdx < 0 || rowIdx >= dataLength) continue;

                    for (int k = -searchSteps; k <= searchSteps; k++)
                    {
                        int vIdx = rowIdx + k;
                        if ((uint)vIdx >= (uint)dataLength) continue;

                        Vector3 vPos;
                        vPos.x = vertices[vIdx].x * realRadius;
                        vPos.y = vertices[vIdx].y * realRadius;
                        vPos.z = vertices[vIdx].z * realRadius;

                        float dx = vPos.x - center.x;
                        float dy = vPos.y - center.y;
                        float dz = vPos.z - center.z;
                        if (dx * dx + dy * dy + dz * dz >= outerRadiusSqr || levelChanges.ContainsKey(vIdx))
                        {
                            continue;
                        }

                        float minSqrDist = float.PositiveInfinity;
                        for (int l = 0; l < pointsCount; l++)
                        {
                            float px = points[l].x - vPos.x;
                            float py = points[l].y - vPos.y;
                            float pz = points[l].z - vPos.z;
                            float sqr = px * px + py * py + pz * pz;
                            if (sqr < minSqrDist) minSqrDist = sqr;
                        }

                        int currentLevel = data.GetModLevel(vIdx);
                        int desiredLevel;
                        if (minSqrDist <= coreSqrDist)
                        {
                            desiredLevel = 3;
                        }
                        else
                        {
                            float excess = minSqrDist - coreSqrDist;
                            if (excess > fade0Sqr) continue;

                            float ratio = excess / fade0Sqr;
                            if (ratio <= 0.1111111f) desiredLevel = 2;
                            else if (ratio <= 0.4444444f) desiredLevel = 1;
                            else if (ratio < 1f) desiredLevel = 0;
                            else continue;
                        }

                        int levelDiff = desiredLevel - currentLevel;
                        if (desiredLevel >= currentLevel && levelDiff != 0)
                        {
                            levelChanges[vIdx] = desiredLevel;
                            int heightDelta = targetHeightInt - heightData[vIdx];
                            if (heightDelta < 0)
                            {
                                getSandCount -= Mathf.FloorToInt(levelDiff * heightDelta * (2f / 3f));
                            }
                            else
                            {
                                costSandCount += Mathf.FloorToInt(levelDiff * heightDelta * 0.3333333f);
                            }
                        }
                    }
                }
            }
        }

        private static void EnsureNearbyVeinsRemainExposed(
            PlanetData planet,
            PlanetFactory factory,
            PlanetRawData rawData,
            Vector3 center,
            float areaRadius)
        {
            if (factory.veinPool == null) return;

            float sqrRadius = areaRadius * areaRadius;
            float buriedThreshold = planet.realRadius - 45f;

            for (int v = 1; v < factory.veinCursor && v < factory.veinPool.Length; v++)
            {
                VeinData vd = factory.veinPool[v];
                if (vd.id != v || vd.amount <= 0) continue;

                float mag = vd.pos.magnitude;
                // Do not unbury veins that were already manually buried by the player earlier.
                if (mag < buriedThreshold) continue;

                Vector3 surfacePos = vd.pos.normalized * planet.realRadius;
                if ((surfacePos - center).sqrMagnitude > sqrRadius) continue;

                float newHeight = rawData.QueryModifiedHeight(vd.pos) - 0.13f;
                if (Mathf.Abs(newHeight - mag) > 0.05f)
                {
                    Vector3 newPos = vd.pos.normalized * newHeight;
                    factory.veinPool[v].pos = newPos;

                    // Keep loaded-planet vein collider & visual model synced if stamped on the active planet.
                    if (planet.loaded && planet.physics != null && vd.colliderId > 0)
                    {
                        int chunkIdx = vd.colliderId >> 20;
                        int poolIdx = vd.colliderId & 0xFFFFF;
                        if (chunkIdx >= 0 && chunkIdx < planet.physics.colChunks.Length &&
                            planet.physics.colChunks[chunkIdx] != null &&
                            poolIdx >= 0 && poolIdx < planet.physics.colChunks[chunkIdx].colliderPool.Length)
                        {
                            planet.physics.colChunks[chunkIdx].colliderPool[poolIdx].pos = newPos.normalized * (newHeight + 0.4f);
                        }

                        if (GameMain.gpuiManager != null && vd.modelId > 0)
                        {
                            GameMain.gpuiManager.AlterModel(vd.modelIndex, vd.modelId, v, newPos, setBuffer: true);
                        }
                    }
                }
            }
        }

        private static TerrainReformEstimate Invalid(string msg)
        {
            return new TerrainReformEstimate
            {
                IsValid = false,
                ErrorMessage = msg
            };
        }
    }
}
