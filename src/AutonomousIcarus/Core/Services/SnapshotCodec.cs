using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace AutonomousIcarus.Core.Services
{
    public static class SnapshotCodec
    {
        public const string BlueprintHeaderPrefix = "BLUEPRINT:";

        public static bool HasBlueprintHeaderPrefix(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return false;
            }

            return rawText.TrimStart().StartsWith(BlueprintHeaderPrefix, StringComparison.Ordinal);
        }

        public static byte[] CompressUtf8(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gz.Write(utf8, 0, utf8.Length);
                }

                return ms.ToArray();
            }
        }

        public static string DecompressUtf8(byte[] compressed)
        {
            if (compressed == null || compressed.Length == 0)
            {
                return string.Empty;
            }

            using (var input = new MemoryStream(compressed))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gz.CopyTo(output);
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }

        public static string ComputeSha256Hex(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(utf8);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }

                return sb.ToString();
            }
        }

        public static bool VerifySnapshotIntegrity(byte[] compressedPayload, string expectedSha256Hex, out string decodedText)
        {
            decodedText = string.Empty;
            if (compressedPayload == null || compressedPayload.Length == 0)
            {
                return false;
            }

            try
            {
                decodedText = DecompressUtf8(compressedPayload);
                if (string.IsNullOrEmpty(expectedSha256Hex))
                {
                    return HasBlueprintHeaderPrefix(decodedText);
                }

                string actual = ComputeSha256Hex(decodedText);
                return string.Equals(actual, expectedSha256Hex, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                decodedText = string.Empty;
                return false;
            }
        }

        public static string NormalizeRelativePath(string rootDir, string fullPath)
        {
            string normRoot = Path.GetFullPath(rootDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normFull = Path.GetFullPath(fullPath);

            if (normFull.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                normFull.StartsWith(normRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string rel = normFull.Substring(normRoot.Length + 1);
                return rel.Replace('\\', '/');
            }

            return Path.GetFileName(normFull);
        }

        public static int CompareAsciiOrdinal(string a, string b)
        {
            return string.CompareOrdinal(a ?? string.Empty, b ?? string.Empty);
        }
    }
}
