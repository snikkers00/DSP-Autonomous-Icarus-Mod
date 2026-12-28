using System;
using System.Collections.Generic;

namespace AutonomousIcarus.Core.Models
{
    public sealed class MaterialRequirement
    {
        public int ItemId { get; set; }
        public int Count { get; set; }

        public MaterialRequirement() { }

        public MaterialRequirement(int itemId, int count)
        {
            ItemId = itemId;
            Count = count;
        }
    }

    public sealed class TemplateDescriptor
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public int BuildingCount { get; set; }
        public int AreaWidth { get; set; }
        public int AreaHeight { get; set; }
        public bool ContainsMk1Miner { get; set; }
        public List<MaterialRequirement> BuildingRequirements { get; set; } = new List<MaterialRequirement>();
        public List<string> ParameterSummary { get; set; } = new List<string>();
    }

    public sealed class TemplateSnapshot
    {
        public string RelativePath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Sha256Hex { get; set; } = string.Empty;
        public byte[] CompressedBase64Payload { get; set; } = Array.Empty<byte>();
        public int BuildingCount { get; set; }
        public int AreaWidth { get; set; }
        public int AreaHeight { get; set; }
        public bool ContainsMk1Miner { get; set; }
        public List<MaterialRequirement> BuildingRequirements { get; set; } = new List<MaterialRequirement>();
    }
}
