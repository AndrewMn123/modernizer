using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Evaluation;

namespace Modernizer.Core.Util
{
    public sealed class ProjectXmlInfo
    {
        public string? Tfm { get; init; }
        public IEnumerable<string>? Tfms { get; init; }
        public string PackageStyle { get; init; } = "Unknown"; // PackageReference | packages.config | None | Unknown
        public bool ReferencesSystemWeb { get; init; }
        public bool UseWpf { get; init; }
        public bool UseWinForms { get; init; }
        public bool IsTestProject { get; init; }
    }

    public static class ProjectXml
    {
        public static ProjectXmlInfo Read(string csprojPath)
        {
            // 1) Raw XML parse (fast path, made namespace-agnostic)
            var x = XDocument.Load(csprojPath, LoadOptions.PreserveWhitespace);
            var root = x.Root ?? new XElement("Project");

            string? tfm = null;
            var tfms = new List<string>();

            // SDK-style
            var tfmSingle = Desc(root, "TargetFramework")?.Value?.Trim();
            var tfmMulti = Desc(root, "TargetFrameworks")?.Value?.Trim();

            if (!string.IsNullOrWhiteSpace(tfmSingle))
            {
                tfm = tfmSingle;
                tfms.Add(tfmSingle);
            }
            if (!string.IsNullOrWhiteSpace(tfmMulti))
            {
                foreach (var part in tfmMulti.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    tfms.Add(part);
            }

            // Legacy: <TargetFrameworkVersion>v4.x[.y]
            if (string.IsNullOrWhiteSpace(tfm) && tfms.Count == 0)
            {
                var legacy = Desc(root, "TargetFrameworkVersion")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(legacy))
                {
                    var mapped = NormalizeFrameworkVersionToTfm(legacy);
                    if (mapped != "?") { tfm = mapped; tfms.Add(mapped); }
                }
            }

            // Legacy: <TargetFrameworkMoniker>. e.g. ".NETFramework,Version=v4.8.1"
            if (string.IsNullOrWhiteSpace(tfm) && tfms.Count == 0)
            {
                var moniker = Desc(root, "TargetFrameworkMoniker")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(moniker))
                {
                    var m = Regex.Match(moniker, @"Version\s*=\s*v?(?<ver>[\d\.]+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var mapped = NormalizeFrameworkVersionToTfm(m.Groups["ver"].Value);
                        if (mapped != "?") { tfm = mapped; tfms.Add(mapped); }
                    }
                }
            }

            // References (for flags) — namespace-agnostic now
            var references = Descs(root, "Reference")
                .Select(r => (string?)r.Attribute("Include") ?? "")
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            // Package style
            var hasPackageReference = Descs(root, "PackageReference").Any();
            var hasPackagesConfig = File.Exists(Path.Combine(Path.GetDirectoryName(csprojPath) ?? "", "packages.config"));
            var packageStyle = hasPackageReference ? "PackageReference" :
                               hasPackagesConfig ? "packages.config" :
                               "None";

            // System.Web?
            bool referencesSystemWeb = references.Any(r =>
                r.Equals("System.Web", StringComparison.OrdinalIgnoreCase) ||
                r.StartsWith("System.Web.", StringComparison.OrdinalIgnoreCase));

            // UI tech detection (precise)
            var hasWpfAssemblies = references.Any(r =>
                r.StartsWith("PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
                r.StartsWith("PresentationCore", StringComparison.OrdinalIgnoreCase) ||
                r.StartsWith("WindowsBase", StringComparison.OrdinalIgnoreCase));
            var hasWinFormsAssemblies = references.Any(r =>
                r.StartsWith("System.Windows.Forms", StringComparison.OrdinalIgnoreCase));

            var useWpf = AsBool(Desc(root, "UseWPF")?.Value) || hasWpfAssemblies;
            var useWinForms = AsBool(Desc(root, "UseWindowsForms")?.Value) || hasWinFormsAssemblies;

            // 2) Fallback: MSBuild evaluation (handles imported props/conditions)
            if (string.IsNullOrWhiteSpace(tfm) && tfms.Count == 0)
            {
                try
                {
                    using var pc = new ProjectCollection();
                    var globals = new Dictionary<string, string>
                    {
                        ["DesignTimeBuild"] = "true",
                        ["BuildProjectReferences"] = "false",
                        ["SkipCompilerExecution"] = "true",
                        ["ProvideCommandLineArgs"] = "true"
                    };
                    var proj = new Microsoft.Build.Evaluation.Project(csprojPath, globals, toolsVersion: null, pc);

                    var evalTfms = (proj.GetPropertyValue("TargetFrameworks") ?? "").Trim();
                    var evalTfm = (proj.GetPropertyValue("TargetFramework") ?? "").Trim();
                    var evalLegacy = (proj.GetPropertyValue("TargetFrameworkVersion") ?? "").Trim();     // "v4.8.1"
                    var evalMono = (proj.GetPropertyValue("TargetFrameworkMoniker") ?? "").Trim();     // ".NETFramework,Version=v4.8.1"

                    if (!string.IsNullOrWhiteSpace(evalTfms))
                        tfms.AddRange(evalTfms.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    if (!string.IsNullOrWhiteSpace(evalTfm))
                        tfms.Add(evalTfm);

                    if (tfms.Count == 0 && !string.IsNullOrWhiteSpace(evalLegacy))
                    {
                        var mapped = NormalizeFrameworkVersionToTfm(evalLegacy);
                        if (mapped != "?") tfms.Add(mapped);
                    }

                    if (tfms.Count == 0 && !string.IsNullOrWhiteSpace(evalMono))
                    {
                        var m = Regex.Match(evalMono, @"Version\s*=\s*v?(?<ver>[\d\.]+)", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            var mapped = NormalizeFrameworkVersionToTfm(m.Groups["ver"].Value);
                            if (mapped != "?") tfms.Add(mapped);
                        }
                    }

                    // Refine flags with evaluated references if available
                    var items = proj.GetItems("Reference");
                    if (items.Count > 0)
                    {
                        var evalRefs = items
                            .Select(i => i.EvaluatedInclude ?? "")
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .ToList();

                        referencesSystemWeb = referencesSystemWeb || evalRefs.Any(r =>
                            r.Equals("System.Web", StringComparison.OrdinalIgnoreCase) ||
                            r.StartsWith("System.Web.", StringComparison.OrdinalIgnoreCase));

                        hasWpfAssemblies = hasWpfAssemblies || evalRefs.Any(r =>
                            r.StartsWith("PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
                            r.StartsWith("PresentationCore", StringComparison.OrdinalIgnoreCase) ||
                            r.StartsWith("WindowsBase", StringComparison.OrdinalIgnoreCase));

                        hasWinFormsAssemblies = hasWinFormsAssemblies || evalRefs.Any(r =>
                            r.StartsWith("System.Windows.Forms", StringComparison.OrdinalIgnoreCase));
                    }

                    var evalUseWpf = proj.GetPropertyValue("UseWPF");
                    var evalUseWinForms = proj.GetPropertyValue("UseWindowsForms");
                    if (!string.IsNullOrWhiteSpace(evalUseWpf))
                        useWpf = useWpf || AsBool(evalUseWpf);
                    if (!string.IsNullOrWhiteSpace(evalUseWinForms))
                        useWinForms = useWinForms || AsBool(evalUseWinForms);

                    if (packageStyle == "None")
                    {
                        if (proj.GetItems("PackageReference").Any()) packageStyle = "PackageReference";
                        else if (File.Exists(Path.Combine(Path.GetDirectoryName(csprojPath) ?? "", "packages.config")))
                            packageStyle = "packages.config";
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"MSBuild evaluation failed for '{csprojPath}': {ex.Message}");
                    ErrorSink.Warn("ProjectXml", $"MSBuild evaluation failed: {ex.Message}",
                        project: Path.GetFileNameWithoutExtension(csprojPath),
                        document: Path.GetFileName(csprojPath));
                }
            }

            // Normalize TFMs
            var tfmsNorm = tfms
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(NormalizeTfmToken)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (tfmsNorm.Count == 0) tfmsNorm.Add("?"); // never return empty
            tfm ??= tfmsNorm.FirstOrDefault();

            // Test project?
            bool isTest = AsBool(Desc(root, "IsTestProject")?.Value)
                          || references.Any(r =>
                                 r.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
                                 r.StartsWith("nunit", StringComparison.OrdinalIgnoreCase) ||
                                 r.StartsWith("Microsoft.VisualStudio.QualityTools", StringComparison.OrdinalIgnoreCase) ||
                                 r.StartsWith("Microsoft.TestTools", StringComparison.OrdinalIgnoreCase) ||
                                 r.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase));

            return new ProjectXmlInfo
            {
                Tfm = tfm,
                Tfms = tfmsNorm,
                PackageStyle = packageStyle,
                ReferencesSystemWeb = referencesSystemWeb,
                UseWpf = useWpf || hasWpfAssemblies,
                UseWinForms = useWinForms || hasWinFormsAssemblies,
                IsTestProject = isTest
            };
        }

        // Namespace-agnostic single descendant by LocalName
        private static XElement? Desc(XElement root, string localName)
            => root.Descendants().FirstOrDefault(e =>
                   e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

        // Namespace-agnostic sequence
        private static IEnumerable<XElement> Descs(XElement root, string localName)
            => root.Descendants().Where(e =>
                   e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

        private static bool AsBool(string? s)
            => !string.IsNullOrWhiteSpace(s) &&
               (s.Equals("true", StringComparison.OrdinalIgnoreCase)
                 || s.Equals("1", StringComparison.OrdinalIgnoreCase));

        // Maps SDK tokens (already fine) and also normalizes legacy "net4X[YY]" guesses
        private static string NormalizeTfmToken(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "?";
            s = s.Trim();

            // Already SDK-style: net6.0, net7.0, netstandard2.0, net48, net481, etc.
            if (Regex.IsMatch(s, @"^(net\d+(\.\d+)?|netstandard\d+(\.\d+)?|netcoreapp\d+(\.\d+)?)$", RegexOptions.IgnoreCase))
                return s.ToLowerInvariant();

            // Legacy "v4.8.1" → net481, "4.8" → net48
            var mapped = NormalizeFrameworkVersionToTfm(s);
            if (mapped != "?") return mapped;

            return s; // last resort, keep as-is
        }

        // Accepts "v4.8.1" or "4.8.1" and returns "net481" (or "?" if unknown)
        private static string NormalizeFrameworkVersionToTfm(string versionOrVprefixed)
        {
            var s = (versionOrVprefixed ?? "").Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["2.0"] = "net20",
                ["3.0"] = "net30",
                ["3.5"] = "net35",
                ["4.0"] = "net40",
                ["4.5"] = "net45",
                ["4.5.1"] = "net451",
                ["4.5.2"] = "net452",
                ["4.6"] = "net46",
                ["4.6.1"] = "net461",
                ["4.6.2"] = "net462",
                ["4.7"] = "net47",
                ["4.7.1"] = "net471",
                ["4.7.2"] = "net472",
                ["4.8"] = "net48",
                ["4.8.1"] = "net481"
            };

            if (map.TryGetValue(s, out var tfm)) return tfm;

            // Best-effort: any 4.x.y → "net4xy"
            if (s.StartsWith("4.", StringComparison.Ordinal))
                return "net4" + s.Substring(2).Replace(".", "");

            return "?";
        }
    }
}
