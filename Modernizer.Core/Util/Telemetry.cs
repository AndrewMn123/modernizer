using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Modernizer.Core.Util
{
    public static class Telemetry
    {
        public sealed class ProjectResult
        {
            [JsonPropertyName("project")] public string Project { get; init; } = "";
            [JsonPropertyName("duration_ms")] public long DurationMs { get; init; }
            [JsonPropertyName("findings")] public int Findings { get; init; }
        }

        private static readonly ConcurrentBag<ProjectResult> _results = new();
        private static int _completed;
        private static int _total;

        public static void Init(int totalProjects)
        {
            _total = Math.Max(0, totalProjects);
            _completed = 0;
            while (_results.TryTake(out _)) { }
        }

        public static void Add(string project, long durationMs, int findings)
        {
            _results.Add(new ProjectResult { Project = project, DurationMs = durationMs, Findings = findings });
            System.Threading.Interlocked.Increment(ref _completed);
        }

        public static (int completed, int total) Progress => (_completed, _total);

        public static ProjectResult[] Snapshot() => _results.ToArray();

        public static void FlushTo(string path)
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
            File.WriteAllText(path, JsonSerializer.Serialize(Snapshot(), options));
        }
    }
}
