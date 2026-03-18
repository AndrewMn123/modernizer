using System.IO.Enumeration;

namespace Modernizer.Core.Util
{
    public static class Glob
    {
        public static List<string> ParseCsv(string csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return new List<string>();
            return csv
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().Trim('"', '\''))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Consistent behavior across OSes: compare lower-cased name & patterns
        public static bool IsIncluded(string name, IReadOnlyList<string> includes, IReadOnlyList<string> excludes)
        {
            var n = name.ToLowerInvariant();
            bool matchInclude = includes.Count == 0 || includes.Any(p => FileSystemName.MatchesSimpleExpression(p.ToLowerInvariant(), n));
            bool matchExclude = excludes.Any(p => FileSystemName.MatchesSimpleExpression(p.ToLowerInvariant(), n));
            return matchInclude && !matchExclude;
        }
    }
}
