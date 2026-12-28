using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AutonomousIcarus.Core.Services;
using Xunit;

namespace AutonomousIcarus.Tests
{
    public sealed class SnapshotCodecTests
    {
        [Fact]
        public void CompressDecompress_AndVerifySha256_RoundTripsCleanly()
        {
            string raw = "BLUEPRINT:0,10,0,0,0,0,0,0,638000000000000000,0.10.35.29659,WindSmelter,Desc\"H4sIAAAAAAAACw==\"1234567890ABCDEF";
            byte[] compressed = SnapshotCodec.CompressUtf8(raw);
            string hash = SnapshotCodec.ComputeSha256Hex(raw);

            Assert.True(SnapshotCodec.HasBlueprintHeaderPrefix(raw));
            Assert.True(SnapshotCodec.VerifySnapshotIntegrity(compressed, hash, out string decoded));
            Assert.Equal(raw, decoded);

            // Tampered hash must fail integrity check
            Assert.False(SnapshotCodec.VerifySnapshotIntegrity(compressed, "0000", out _));
        }

        [Fact]
        public void HasBlueprintHeaderPrefix_RejectsNonBlueprintTextFiles()
        {
            Assert.False(SnapshotCodec.HasBlueprintHeaderPrefix("Just a notes.txt file"));
            Assert.False(SnapshotCodec.HasBlueprintHeaderPrefix("   "));
            Assert.False(SnapshotCodec.HasBlueprintHeaderPrefix(null));
            Assert.True(SnapshotCodec.HasBlueprintHeaderPrefix("  BLUEPRINT:0,1,2"));
        }

        [Fact]
        public void RelativePaths_SortByStrictAsciiOrdinal()
        {
            string root = Path.Combine(Path.GetTempPath(), "IcarusTemplatesTest");
            var paths = new[]
            {
                Path.Combine(root, "b_folder", "z.txt"),
                Path.Combine(root, "A_folder", "01.txt"),
                Path.Combine(root, "a_folder", "02.txt"),
                Path.Combine(root, "01_root.txt")
            };

            List<string> sorted = paths
                .Select(p => SnapshotCodec.NormalizeRelativePath(root, p))
                .OrderBy(p => p, Comparer<string>.Create(SnapshotCodec.CompareAsciiOrdinal))
                .ToList();

            Assert.Equal(new[] { "01_root.txt", "A_folder/01.txt", "a_folder/02.txt", "b_folder/z.txt" }, sorted);
        }
    }
}
