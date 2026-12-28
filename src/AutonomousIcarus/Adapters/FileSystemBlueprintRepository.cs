using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AutonomousIcarus.Core.Interfaces;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Services;

namespace AutonomousIcarus.Adapters
{
    public sealed class FileSystemBlueprintRepository : IBlueprintRepository
    {
        private const string TemplatesSubfolder = "IcarusTemplates";
        private readonly Action<string> _logWarn;

        public FileSystemBlueprintRepository(Action<string> logWarn = null)
        {
            _logWarn = logWarn ?? (_ => { });
        }

        public string ResolveTemplatesDirectory()
        {
            // Prefer DSP's own GameConfig.blueprintFolder (handles path.txt override, OneDrive, and Proton/Wine).
            string bpRoot = null;
            try
            {
                bpRoot = GameConfig.blueprintFolder;
            }
            catch
            {
                bpRoot = null;
            }

            if (string.IsNullOrWhiteSpace(bpRoot))
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                bpRoot = Path.Combine(docs, "Dyson Sphere Program", "Blueprint");
            }

            return Path.Combine(bpRoot, TemplatesSubfolder);
        }

        public TemplateScanResult ScanTemplates()
        {
            string root = ResolveTemplatesDirectory();
            var result = new TemplateScanResult { RootDirectory = root };

            if (!Directory.Exists(root))
            {
                try
                {
                    Directory.CreateDirectory(root);
                }
                catch (Exception ex)
                {
                    _logWarn($"Failed creating IcarusTemplates directory '{root}': {ex.Message}");
                }

                return result;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(root, "*.txt", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                _logWarn($"Failed scanning IcarusTemplates directory '{root}': {ex.Message}");
                return result;
            }

            var ordered = files
                .Select(full => new
                {
                    FullPath = full,
                    RelativePath = SnapshotCodec.NormalizeRelativePath(root, full)
                })
                .OrderBy(x => x.RelativePath, Comparer<string>.Create(SnapshotCodec.CompareAsciiOrdinal))
                .ToList();

            foreach (var entry in ordered)
            {
                string raw;
                try
                {
                    raw = File.ReadAllText(entry.FullPath, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    string reason = $"read error: {ex.Message}";
                    result.SkippedFiles.Add($"{entry.RelativePath} ({reason})");
                    _logWarn($"Skipped template '{entry.RelativePath}': {reason}");
                    continue;
                }

                // Skip non-blueprint .txt files cleanly and log why so skipped counts are accurate.
                if (!SnapshotCodec.HasBlueprintHeaderPrefix(raw))
                {
                    const string reason = "missing BLUEPRINT: header";
                    result.SkippedFiles.Add($"{entry.RelativePath} ({reason})");
                    _logWarn($"Skipped template '{entry.RelativePath}': {reason}");
                    continue;
                }

                if (!TryParseBlueprintString(raw, out BlueprintData bp, out string parseError))
                {
                    result.SkippedFiles.Add($"{entry.RelativePath} ({parseError})");
                    _logWarn($"Skipped template '{entry.RelativePath}': {parseError}");
                    continue;
                }

                try
                {
                    TemplateDescriptor descriptor = BuildDescriptor(entry.RelativePath, entry.FullPath, bp, out string validationError);
                    if (descriptor == null)
                    {
                        result.SkippedFiles.Add($"{entry.RelativePath} ({validationError})");
                        _logWarn($"Skipped template '{entry.RelativePath}': {validationError}");
                        continue;
                    }

                    result.Templates.Add(descriptor);
                }
                finally
                {
                    bp.Free();
                }
            }

            return result;
        }

        public bool TryCaptureSnapshot(string relativePath, out TemplateSnapshot snapshot, out string error)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                error = "Template relative path is empty.";
                return false;
            }

            string root = ResolveTemplatesDirectory();
            string fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Prevent path traversal outside IcarusTemplates.
            if (!fullPath.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Invalid template path outside IcarusTemplates.";
                return false;
            }

            if (!File.Exists(fullPath))
            {
                error = $"Template file not found: '{relativePath}'.";
                return false;
            }

            string raw;
            try
            {
                raw = File.ReadAllText(fullPath, Encoding.UTF8).Trim();
            }
            catch (Exception ex)
            {
                error = $"Unable to read template file: {ex.Message}";
                return false;
            }

            if (!TryParseBlueprintString(raw, out BlueprintData bp, out string parseError))
            {
                error = parseError;
                return false;
            }

            try
            {
                TemplateDescriptor desc = BuildDescriptor(relativePath, fullPath, bp, out string validationError);
                if (desc == null)
                {
                    error = validationError;
                    return false;
                }

                // Capture immutable compressed snapshot of the exact blueprint string so disk edits/deletes cannot affect queued/in-transit orders.
                snapshot = new TemplateSnapshot
                {
                    RelativePath = desc.RelativePath,
                    DisplayName = desc.DisplayName,
                    Sha256Hex = SnapshotCodec.ComputeSha256Hex(raw),
                    CompressedBase64Payload = SnapshotCodec.CompressUtf8(raw),
                    BuildingCount = desc.BuildingCount,
                    AreaWidth = desc.AreaWidth,
                    AreaHeight = desc.AreaHeight,
                    ContainsMk1Miner = desc.ContainsMk1Miner,
                    BuildingRequirements = desc.BuildingRequirements
                        .Select(m => new MaterialRequirement(m.ItemId, m.Count))
                        .ToList()
                };

                error = string.Empty;
                return true;
            }
            finally
            {
                bp.Free();
            }
        }

        private static bool TryParseBlueprintString(string raw, out BlueprintData bp, out string error)
        {
            bp = BlueprintData.CreateNew();
            string trimmed = raw.Trim();

            BlueprintDataIOError sigErr = bp.CheckSignature(trimmed);
            if (sigErr != BlueprintDataIOError.OK)
            {
                bp.Free();
                bp = null;
                error = $"Invalid blueprint signature ({sigErr}).";
                return false;
            }

            BlueprintDataIOError loadErr = bp.FromBase64String(trimmed);
            if (loadErr != BlueprintDataIOError.OK || !bp.isValid)
            {
                bp.Free();
                bp = null;
                error = $"Blueprint decode failed ({loadErr}).";
                return false;
            }

            bp.DataRepair();
            error = string.Empty;
            return true;
        }

        private static TemplateDescriptor BuildDescriptor(string relativePath, string fullPath, BlueprintData bp, out string error)
        {
            if (bp.buildings == null || bp.buildings.Length == 0)
            {
                error = "Blueprint has no buildings.";
                return null;
            }

            var reqMap = new Dictionary<int, int>();
            bool hasMk1Miner = false;
            var paramHints = new HashSet<string>();

            for (int i = 0; i < bp.buildings.Length; i++)
            {
                BlueprintBuilding b = bp.buildings[i];
                if (b == null || b.index < 0) continue;

                int itemId = b.itemId;
                ItemProto proto = LDB.items?.Select(itemId);
                if (proto == null)
                {
                    error = $"Unknown or missing ItemProto ID {itemId}.";
                    return null;
                }

                if (itemId == ItemProto.kVeinMinerId)
                {
                    hasMk1Miner = true;
                }

                reqMap[itemId] = reqMap.TryGetValue(itemId, out int cur) ? cur + 1 : 1;

                if (b.recipeId > 0)
                {
                    paramHints.Add($"Recipe #{b.recipeId}");
                }

                if (b.filterId > 0)
                {
                    paramHints.Add($"Filter #{b.filterId}");
                }

                if (b.parameters != null && b.parameters.Length > 0)
                {
                    paramHints.Add("Custom building parameters");
                }
            }

            int width = Math.Max(1, bp.dragBoxSize_x);
            int height = Math.Max(1, bp.dragBoxSize_y);
            if (bp.areas != null && bp.primaryAreaIdx >= 0 && bp.primaryAreaIdx < bp.areas.Length && bp.areas[bp.primaryAreaIdx] != null)
            {
                width = Math.Max(width, bp.areas[bp.primaryAreaIdx].width);
                height = Math.Max(height, bp.areas[bp.primaryAreaIdx].height);
            }

            string displayName = string.IsNullOrWhiteSpace(bp.shortDesc)
                ? Path.GetFileNameWithoutExtension(relativePath)
                : bp.shortDesc.Trim();

            error = string.Empty;
            return new TemplateDescriptor
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                DisplayName = displayName,
                BuildingCount = bp.buildings.Length,
                AreaWidth = width,
                AreaHeight = height,
                ContainsMk1Miner = hasMk1Miner,
                BuildingRequirements = reqMap
                    .OrderBy(kv => kv.Key)
                    .Select(kv => new MaterialRequirement(kv.Key, kv.Value))
                    .ToList(),
                ParameterSummary = paramHints.OrderBy(s => s, StringComparer.Ordinal).Take(6).ToList()
            };
        }
    }
}
