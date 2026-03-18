using System.Collections.Concurrent;
using System.Text;

namespace Modernizer.Core.Util
{
    public static class Logger
    {
        private static readonly ConcurrentQueue<string> _lines = new();
        private const int MaxLines = 50_000;
        private static readonly DateTime _start = DateTime.UtcNow;

        private static string Timestamp() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'");

        private static void Enq(string level, string msg)
        {
            _lines.Enqueue($"{Timestamp()} {level} {msg}");
            while (_lines.Count > MaxLines) _lines.TryDequeue(out _);
        }

        public static void Info(string msg) => Enq("[INFO ]", msg);
        public static void Warn(string msg) => Enq("[WARN ]", msg);
        public static void Error(string msg) => Enq("[ERROR]", msg);

        public static void FlushTo(string filePath)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine($"Modernizer scan started (UTC): {_start:O}");
            foreach (var line in _lines)
                sb.AppendLine(line);
            sb.AppendLine($"Modernizer scan ended (UTC): {DateTime.UtcNow:O}");
            File.WriteAllText(filePath, sb.ToString());
        }
    }
}
