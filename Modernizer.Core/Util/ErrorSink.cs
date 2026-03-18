using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Modernizer.Core.Util
{
    public static class ErrorSink
    {
        public sealed class ErrorEntry
        {
            [JsonPropertyName("ts")] public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O");
            [JsonPropertyName("source")] public string Source { get; init; } = "";
            [JsonPropertyName("project")] public string? Project { get; init; }
            [JsonPropertyName("document")] public string? Document { get; init; }
            [JsonPropertyName("kind")] public string Kind { get; init; } = "Warning"; // Warning | Failure | Info
            [JsonPropertyName("message")] public string Message { get; init; } = "";
        }

        private static readonly ConcurrentBag<ErrorEntry> _entries = new();
        private static int _warnings;
        private static int _failures;
        private static int _infos;

        public static int Count => _entries.Count;

        public static (int warnings, int failures) Counts() => (_warnings, _failures);

        public static void Add(string source, string kind, string message, string? project = null, string? document = null)
        {
            var entry = new ErrorEntry
            {
                Source = source,
                Kind = string.IsNullOrWhiteSpace(kind) ? "Warning" : kind,
                Message = message ?? "",
                Project = project,
                Document = document
            };
            _entries.Add(entry);

            switch (entry.Kind)
            {
                case "Failure": System.Threading.Interlocked.Increment(ref _failures); break;
                case "Info": System.Threading.Interlocked.Increment(ref _infos); break;
                default: System.Threading.Interlocked.Increment(ref _warnings); break;
            }
        }

        // Convenience helpers
        public static void Warn(string source, string message, string? project = null, string? document = null)
            => Add(source, "Warning", message, project, document);
        public static void Fail(string source, string message, string? project = null, string? document = null)
            => Add(source, "Failure", message, project, document);
        public static void Info(string source, string message, string? project = null, string? document = null)
            => Add(source, "Info", message, project, document);

        /// <summary>
        /// Flush errors to JSON file, optionally redacting paths.
        /// </summary>
        public static void FlushTo(string path, bool redactPaths = false, byte[]? salt = null)
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);

            var entries = _entries.ToArray();
            
            if (redactPaths)
            {
                entries = entries.Select(e => RedactEntry(e, salt)).ToArray();
            }

            File.WriteAllText(path, JsonSerializer.Serialize(entries, opts));
        }

        private static ErrorEntry RedactEntry(ErrorEntry entry, byte[]? salt)
        {
            return new ErrorEntry
            {
                TimestampUtc = entry.TimestampUtc,
                Source = entry.Source,
                Kind = entry.Kind,
                Project = entry.Project, // Keep project name (not a full path)
                Document = RedactPath(entry.Document),
                Message = RedactPathsInMessage(entry.Message)
            };
        }

        private static string? RedactPath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            
            // Keep just the filename, redact the directory
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName)) return "[REDACTED]";
            
            return $"[REDACTED]\\{fileName}";
        }

        // Regex to match Windows and Unix paths in messages
        private static readonly Regex PathPattern = new(
            @"([A-Za-z]:\\[^\s""'<>|*?\r\n]+|/(?:usr|home|var|tmp|opt|etc|mnt)[^\s""'<>|*?\r\n]*)",
            RegexOptions.Compiled);

        private static string RedactPathsInMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return message;

            return PathPattern.Replace(message, match =>
            {
                var path = match.Value;
                var fileName = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(fileName)) return "[REDACTED]";
                return $"[REDACTED]\\{fileName}";
            });
        }
    }
}
