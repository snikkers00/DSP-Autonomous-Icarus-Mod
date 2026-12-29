using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AutonomousIcarus.Core.Services;

namespace AutonomousIcarus.Core.Models
{
    public struct OutpostBuildingPose
    {
        public int ItemId;
        public float X;
        public float Y;
        public float Z;
        public float YawDeg;
    }

    /// <summary>
    /// Deterministic, serializable plan for an Auto-Mine Outpost (1x Mk.I Miner, 1x ILS,
    /// straight Belt chain, and auto-scaled Wind Turbine power arc). Stored inside
    /// TemplateSnapshot.CompressedBase64Payload so DSPModSave SchemaVersion=1 persists it losslessly.
    /// </summary>
    public sealed class AutoOutpostPlan
    {
        public const string PayloadPrefix = "AUTO_OUTPOST:1;";

        public int TargetPlanetId { get; set; }
        public int VeinTypeId { get; set; }
        public int VeinGroupIndex { get; set; }
        public int OreItemId { get; set; }
        public int BeltItemId { get; set; }
        public int CoveredVeinCount { get; set; }
        public float PlanetWindStrength { get; set; }
        public long IlsChargingEnergyPerTick { get; set; }
        public int IlsInputSlotIndex { get; set; }

        public OutpostBuildingPose Miner { get; set; }
        public OutpostBuildingPose Ils { get; set; }
        public List<OutpostBuildingPose> Belts { get; set; } = new List<OutpostBuildingPose>();
        public List<OutpostBuildingPose> WindTurbines { get; set; } = new List<OutpostBuildingPose>();
        public List<int> CoveredVeinIds { get; set; } = new List<int>();

        public int TotalBuildingCount => 2 + Belts.Count + WindTurbines.Count;

        public string SerializeToText()
        {
            using (var sw = new StringWriter(CultureInfo.InvariantCulture))
            {
                sw.Write(PayloadPrefix);
                sw.WriteLine(string.Join(",",
                    TargetPlanetId,
                    VeinTypeId,
                    VeinGroupIndex,
                    OreItemId,
                    BeltItemId,
                    CoveredVeinCount,
                    PlanetWindStrength.ToString("R", CultureInfo.InvariantCulture),
                    IlsChargingEnergyPerTick,
                    IlsInputSlotIndex));
                WritePose(sw, "M", Miner);
                WritePose(sw, "I", Ils);
                sw.WriteLine($"B:{Belts.Count}");
                for (int i = 0; i < Belts.Count; i++) WritePose(sw, "b", Belts[i]);
                sw.WriteLine($"W:{WindTurbines.Count}");
                for (int i = 0; i < WindTurbines.Count; i++) WritePose(sw, "w", WindTurbines[i]);
                sw.WriteLine("V:" + string.Join(",", CoveredVeinIds));
                return sw.ToString();
            }
        }

        public static bool TryDeserializeFromText(string text, out AutoOutpostPlan plan)
        {
            plan = null;
            if (string.IsNullOrEmpty(text) || !text.StartsWith(PayloadPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                using (var sr = new StringReader(text.Substring(PayloadPrefix.Length)))
                {
                    string headerLine = sr.ReadLine();
                    if (string.IsNullOrEmpty(headerLine)) return false;
                    string[] h = headerLine.Split(',');
                    if (h.Length < 9) return false;

                    var p = new AutoOutpostPlan
                    {
                        TargetPlanetId = int.Parse(h[0], CultureInfo.InvariantCulture),
                        VeinTypeId = int.Parse(h[1], CultureInfo.InvariantCulture),
                        VeinGroupIndex = int.Parse(h[2], CultureInfo.InvariantCulture),
                        OreItemId = int.Parse(h[3], CultureInfo.InvariantCulture),
                        BeltItemId = int.Parse(h[4], CultureInfo.InvariantCulture),
                        CoveredVeinCount = int.Parse(h[5], CultureInfo.InvariantCulture),
                        PlanetWindStrength = float.Parse(h[6], CultureInfo.InvariantCulture),
                        IlsChargingEnergyPerTick = long.Parse(h[7], CultureInfo.InvariantCulture),
                        IlsInputSlotIndex = int.Parse(h[8], CultureInfo.InvariantCulture),
                        Miner = ReadPose(sr.ReadLine(), "M"),
                        Ils = ReadPose(sr.ReadLine(), "I")
                    };

                    string beltHeader = sr.ReadLine();
                    if (beltHeader == null || !beltHeader.StartsWith("B:", StringComparison.Ordinal)) return false;
                    int beltCount = int.Parse(beltHeader.Substring(2), CultureInfo.InvariantCulture);
                    for (int i = 0; i < beltCount; i++) p.Belts.Add(ReadPose(sr.ReadLine(), "b"));

                    string windHeader = sr.ReadLine();
                    if (windHeader == null || !windHeader.StartsWith("W:", StringComparison.Ordinal)) return false;
                    int windCount = int.Parse(windHeader.Substring(2), CultureInfo.InvariantCulture);
                    for (int i = 0; i < windCount; i++) p.WindTurbines.Add(ReadPose(sr.ReadLine(), "w"));

                    string veinLine = sr.ReadLine();
                    if (veinLine != null && veinLine.StartsWith("V:", StringComparison.Ordinal))
                    {
                        string body = veinLine.Substring(2);
                        if (!string.IsNullOrEmpty(body))
                        {
                            string[] parts = body.Split(',');
                            for (int i = 0; i < parts.Length; i++)
                            {
                                p.CoveredVeinIds.Add(int.Parse(parts[i], CultureInfo.InvariantCulture));
                            }
                        }
                    }

                    plan = p;
                    return true;
                }
            }
            catch
            {
                plan = null;
                return false;
            }
        }

        private static void WritePose(TextWriter tw, string tag, OutpostBuildingPose p)
        {
            tw.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0}:{1},{2:R},{3:R},{4:R},{5:R}",
                tag, p.ItemId, p.X, p.Y, p.Z, p.YawDeg));
        }

        private static OutpostBuildingPose ReadPose(string line, string expectedTag)
        {
            if (string.IsNullOrEmpty(line) || !line.StartsWith(expectedTag + ":", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Expected pose tag '{expectedTag}'.");
            }

            string[] parts = line.Substring(expectedTag.Length + 1).Split(',');
            return new OutpostBuildingPose
            {
                ItemId = int.Parse(parts[0], CultureInfo.InvariantCulture),
                X = float.Parse(parts[1], CultureInfo.InvariantCulture),
                Y = float.Parse(parts[2], CultureInfo.InvariantCulture),
                Z = float.Parse(parts[3], CultureInfo.InvariantCulture),
                YawDeg = float.Parse(parts[4], CultureInfo.InvariantCulture)
            };
        }
    }
}
