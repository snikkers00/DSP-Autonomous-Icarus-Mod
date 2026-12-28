using System;
using System.Collections.Generic;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Core.Services
{
    public struct SphericalBox
    {
        public float StartLongitudeRad;
        public float EndLongitudeRad;
        public float StartLatitudeRad;
        public float EndLatitudeRad;

        public SphericalBox(float startLng, float endLng, float startLat, float endLat)
        {
            StartLongitudeRad = startLng;
            EndLongitudeRad = endLng;
            StartLatitudeRad = Math.Min(startLat, endLat);
            EndLatitudeRad = Math.Max(startLat, endLat);
        }
    }

    /// <summary>
    /// Pure-C# spherical grid & footprint overlap math for Phase 1 open-grid and mining placement.
    /// Accounts for longitude wraparound across +/-PI and polar latitude exclusion.
    /// </summary>
    public static class AnchorGeometryMath
    {
        public const float Pi = 3.141592653589793f;
        public const float TwoPi = 6.283185307179586f;
        public const float DefaultMaxBuildLatitudeDeg = 65f;
        public const float DefaultMaxBuildLatitudeRad = DefaultMaxBuildLatitudeDeg * Pi / 180f;

        public static float NormalizeLongitudeRad(float lngRad)
        {
            float v = lngRad % TwoPi;
            if (v <= -Pi) v += TwoPi;
            if (v > Pi) v -= TwoPi;
            return v;
        }

        public static bool IsWithinNonPolarBand(float startLatRad, float endLatRad, float maxAbsLatRad = DefaultMaxBuildLatitudeRad)
        {
            float minLat = Math.Min(startLatRad, endLatRad);
            float maxLat = Math.Max(startLatRad, endLatRad);
            return minLat >= -maxAbsLatRad && maxLat <= maxAbsLatRad;
        }

        public static SphericalBox FromCenterAndAngularSize(float centerLngRad, float centerLatRad, float lngWidthRad, float latHeightRad)
        {
            float halfW = Math.Max(0.0001f, Math.Abs(lngWidthRad) * 0.5f);
            float halfH = Math.Max(0.0001f, Math.Abs(latHeightRad) * 0.5f);

            // Clamp longitude span to at most full circumference
            if (halfW >= Pi)
            {
                return new SphericalBox(-Pi, Pi, centerLatRad - halfH, centerLatRad + halfH);
            }

            float startLng = NormalizeLongitudeRad(centerLngRad - halfW);
            float endLng = NormalizeLongitudeRad(centerLngRad + halfW);
            return new SphericalBox(startLng, endLng, centerLatRad - halfH, centerLatRad + halfH);
        }

        public static bool BoxesOverlap(SphericalBox a, SphericalBox b)
        {
            // Latitude intervals must overlap strictly
            if (a.EndLatitudeRad <= b.StartLatitudeRad || b.EndLatitudeRad <= a.StartLatitudeRad)
            {
                return false;
            }

            return LongitudeIntervalsOverlap(a.StartLongitudeRad, a.EndLongitudeRad, b.StartLongitudeRad, b.EndLongitudeRad);
        }

        public static bool LongitudeIntervalsOverlap(float aStart, float aEnd, float bStart, float bEnd)
        {
            // Split any interval crossing the +/-PI antimeridian into two non-wrapping intervals in [-PI, PI].
            SplitLongitudeInterval(aStart, aEnd, out float a1Start, out float a1End, out bool aWraps, out float a2Start, out float a2End);
            SplitLongitudeInterval(bStart, bEnd, out float b1Start, out float b1End, out bool bWraps, out float b2Start, out float b2End);

            if (RangesOverlap(a1Start, a1End, b1Start, b1End)) return true;
            if (bWraps && RangesOverlap(a1Start, a1End, b2Start, b2End)) return true;
            if (aWraps && RangesOverlap(a2Start, a2End, b1Start, b1End)) return true;
            if (aWraps && bWraps && RangesOverlap(a2Start, a2End, b2Start, b2End)) return true;

            return false;
        }

        public static bool OverlapsAnyReserved(
            SphericalBox candidate,
            int targetPlanetId,
            IReadOnlyList<ReservedFootprint> activeFootprints)
        {
            if (activeFootprints == null || activeFootprints.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < activeFootprints.Count; i++)
            {
                ReservedFootprint fp = activeFootprints[i];
                if (fp == null || fp.TargetPlanetId != targetPlanetId)
                {
                    continue;
                }

                var reservedBox = new SphericalBox(
                    fp.StartLongitudeRad,
                    fp.EndLongitudeRad,
                    fp.StartLatitudeRad,
                    fp.EndLatitudeRad);

                if (BoxesOverlap(candidate, reservedBox))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Computes how many compressed longitude slots exist around a latitude ring for a given template width.
        /// Mirrors DSP's tropic east-west compression where longitude segment count shrinks as |lat| increases.
        /// </summary>
        public static int ComputeSlotsInLatitudeRing(int longitudeGridCountAtLat, int templateWidthGrids, int paddingGrids)
        {
            int effectiveWidth = Math.Max(1, templateWidthGrids + Math.Max(0, paddingGrids));
            if (longitudeGridCountAtLat < effectiveWidth)
            {
                return 0;
            }

            return longitudeGridCountAtLat / effectiveWidth;
        }

        /// <summary>
        /// Evaluates whether a player's Soil Pile balance can safely absorb a net Soil Pile delta without going negative.
        /// netSandDelta = costSand - getSand (>0 spent, <0 gained).
        /// </summary>
        public static bool HasSufficientSoilPile(long currentSandCount, long costSandCount, long getSandCount, out long projectedSandCount)
        {
            long netDelta = costSandCount - getSandCount;
            projectedSandCount = currentSandCount - netDelta;
            return projectedSandCount >= 0;
        }

        private static void SplitLongitudeInterval(
            float start,
            float end,
            out float s1,
            out float e1,
            out bool wraps,
            out float s2,
            out float e2)
        {
            // Special case: full circle
            if (Math.Abs(end - start) >= TwoPi - 1e-4f)
            {
                s1 = -Pi;
                e1 = Pi;
                wraps = false;
                s2 = 0f;
                e2 = 0f;
                return;
            }

            float ns = NormalizeLongitudeRad(start);
            float ne = NormalizeLongitudeRad(end);

            if (ns <= ne)
            {
                s1 = ns;
                e1 = ne;
                wraps = false;
                s2 = 0f;
                e2 = 0f;
            }
            else
            {
                // Wraps across +/-PI: [ns, PI] U [-PI, ne]
                s1 = ns;
                e1 = Pi;
                wraps = true;
                s2 = -Pi;
                e2 = ne;
            }
        }

        private static bool RangesOverlap(float s1, float e1, float s2, float e2)
        {
            return s1 < e2 && s2 < e1;
        }
    }
}
