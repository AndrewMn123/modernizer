using System.Security.Cryptography;
using System.Text;

namespace Modernizer.Core.Util
{
    public static class Redactor
    {
        public static byte[] GenerateSalt(int bytes = 32)
        {
            var buf = new byte[bytes];
            RandomNumberGenerator.Fill(buf);
            return buf;
        }

        public static string ToHex(byte[] data) => Convert.ToHexString(data);

        public static byte[] ParseHex(string hex)
        {
            hex = hex.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            if (hex.Length % 2 != 0) throw new ArgumentException("salt hex must have even length");
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }

        /// <summary>Deterministic per-run redaction: HMAC-SHA256(salt, path). Returns first 16 hex chars.</summary>
        public static string HashPathDeterministic(string path, byte[] salt)
        {
            using var hmac = new HMACSHA256(salt);
            var bytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(path ?? ""));
            return Convert.ToHexString(bytes)[..16];
        }

        public static void WriteAttestation(string outDir, byte[]? salt, string? toolVersion, string? rulesVersion)
        {
            var path = Path.Combine(outDir, "attest.txt");
            Directory.CreateDirectory(outDir);

            var sb = new StringBuilder();
            sb.AppendLine("Modernizer Attestation");
            sb.AppendLine($"Generated (UTC): {DateTime.UtcNow:O}");
            if (!string.IsNullOrEmpty(toolVersion)) sb.AppendLine($"ToolVersion: {toolVersion}");
            if (!string.IsNullOrEmpty(rulesVersion)) sb.AppendLine($"RulesVersion: {rulesVersion}");
            if (salt is not null) sb.AppendLine($"RedactionSaltHex: {ToHex(salt)}");
            File.WriteAllText(path, sb.ToString());
        }
    }
}
