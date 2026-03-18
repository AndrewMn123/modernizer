using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.MSBuild;
using Modernizer.Core.Model;
using Modernizer.Core.Util;
using System.Linq; // for simple directory sorting

namespace Modernizer.Core.Load
{
    public static class SolutionLoader
    {
        private static volatile bool _msbuildRegistered;

        private static void EnsureMsbuildRegistered()
        {
            if (_msbuildRegistered) return;
            Environment.SetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS", "1");
            Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");

            // Prefer the dotnet SDK's MSBuild to avoid slow Visual Studio instance discovery.
            try
            {
                var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
                if (string.IsNullOrWhiteSpace(dotnetRoot))
                {
                    var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                    if (!string.IsNullOrWhiteSpace(pf))
                        dotnetRoot = Path.Combine(pf, "dotnet");
                }

                var sdkDir = string.IsNullOrWhiteSpace(dotnetRoot) ? null : Path.Combine(dotnetRoot!, "sdk");
                if (!string.IsNullOrWhiteSpace(sdkDir) && Directory.Exists(sdkDir))
                {
                    var sdkVersions = Directory.GetDirectories(sdkDir)
                                               .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                                               .ToList();
                    foreach (var v in sdkVersions)
                    {
                        var msbuildDll = Path.Combine(v, "MSBuild.dll");
                        if (File.Exists(msbuildDll))
                        {
                            MSBuildLocator.RegisterMSBuildPath(v);
                            _msbuildRegistered = true;
                            Logger.Info($"MSBuild registered from dotnet SDK: {v}");
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"SDK MSBuild probing failed, will fall back: {ex.Message}");
            }

            if (!_msbuildRegistered)
            {
                MSBuildLocator.RegisterDefaults();
                _msbuildRegistered = true;
                Logger.Info("MSBuild registered via defaults (Visual Studio discovery).");
            }

            Logger.Info("MSBuild registered and environment prepared.");
        }

        /// <summary>
        /// Loads a solution with design-time build properties and produces an initial Inventory.
        /// </summary>
        public static async Task<(Inventory inv, MSBuildWorkspace ws, Microsoft.CodeAnalysis.Solution sln)>
            LoadAsync(string slnPath, CancellationToken ct = default)
        {
            EnsureMsbuildRegistered();

            // Design-time properties (avoid real builds; bias warnings for known noisy conditions)
            var props = new Dictionary<string, string>
            {
                ["DesignTimeBuild"] = "true",
                ["BuildProjectReferences"] = "false",
                ["SkipCompilerExecution"] = "true",
                ["ProvideCommandLineArgs"] = "true",
                ["SolutionDir"] = Path.GetDirectoryName(Path.GetFullPath(slnPath)) + Path.DirectorySeparatorChar,

                // Try to keep MSB3270 as warning vs. failure when possible
                ["ResolveAssemblyWarnOrErrorOnTargetArchitectureMismatch"] = "Warning"
            };

            var ws = MSBuildWorkspace.Create(props);
            ws.WorkspaceFailed += (s, e) =>
            {
                var msg = e.Diagnostic.Message ?? string.Empty;
                var isArchMismatch =
                    msg.IndexOf("mismatch between the processor architecture", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("MSB3270", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isArchMismatch)
                {
                    Logger.Warn($"MSBuildWorkspace (arch mismatch): {msg}");
                    ErrorSink.Warn("MSBuildWorkspace", msg);
                    return;
                }

                // Default handling
                Logger.Warn($"MSBuildWorkspace: {e.Diagnostic.Kind} :: {msg}");
                var kind = e.Diagnostic.Kind.ToString(); // Failure | Warning
                ErrorSink.Add("MSBuildWorkspace", kind, msg);
            };

            Logger.Info($"Opening solution: {slnPath}");
            
            // First, scan for unsupported projects (Web Site Projects, etc.)
            var unsupported = SolutionParser.FindUnsupportedProjects(slnPath);
            foreach (var up in unsupported)
            {
                Logger.Warn($"Unsupported project '{up.Name}': {up.Reason}");
                ErrorSink.Add("SolutionParser", "Warning", $"Project '{up.Name}' cannot be scanned: {up.Reason}");
            }

            Microsoft.CodeAnalysis.Solution sln;
            try
            {
                sln = await ws.OpenSolutionAsync(slnPath, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to open solution '{slnPath}': {ex}");
                ErrorSink.Fail("SolutionLoader", $"Failed to open solution: {ex.Message}");
                throw;
            }

            var inv = new Inventory { SolutionPath = Path.GetFullPath(slnPath) };

            // Add unsupported projects to skipped list
            foreach (var up in unsupported)
            {
                inv.SkippedProjects.Add(new SkippedProject
                {
                    Name = up.Name,
                    Path = up.Path,
                    Reason = up.Reason
                });
            }

            foreach (var p in sln.Projects)
            {
                if (ct.IsCancellationRequested) break;

                var info = new ProjectInfo
                {
                    Name = p.Name,
                    FilePath = p.FilePath ?? ""
                };

                if (!string.IsNullOrEmpty(info.FilePath) && File.Exists(info.FilePath))
                {
                    try
                    {
                        var xml = Util.ProjectXml.Read(info.FilePath);

                        // Basic metadata
                        info.TargetFrameworkMoniker = xml.Tfm ?? info.TargetFrameworkMoniker;
                        info.TargetFrameworks = xml.Tfms?.ToList() ?? new List<string>();
                        info.PackageStyle = xml.PackageStyle;
                        info.ReferencesSystemWeb = xml.ReferencesSystemWeb;
                        info.IsWeb = xml.ReferencesSystemWeb;
                        info.UseWpf = xml.UseWpf;
                        info.UseWinForms = xml.UseWinForms;
                        info.IsTest = xml.IsTestProject;

                        // If we still have no TFM(s), leave a breadcrumb so the user knows it was evaluated
                        if ((info.TargetFrameworks == null || info.TargetFrameworks.Count == 0) &&
                            string.IsNullOrWhiteSpace(info.TargetFrameworkMoniker))
                        {
                            Logger.Warn($"TFM unresolved for '{info.Name}' — will appear as '?' in report.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"ProjectXml parse/eval error for '{info.FilePath}': {ex.Message}");
                        ErrorSink.Warn("SolutionLoader",
                            $"ProjectXml parse/eval error: {ex.Message}",
                            project: info.Name,
                            document: Path.GetFileName(info.FilePath));
                        // continue with minimal info
                    }
                }

                // Count source files that Roslyn will actually scan (skip bin/obj etc.)
                var docCount = p.Documents
                    .Count(d => d.SupportsSyntaxTree && !PathFilters.IsGeneratedOrBuildArtifact(d.FilePath));
                info.SourceFileCount = docCount;

                inv.Projects.Add(info);
            }

            Logger.Info($"Loaded {inv.Projects.Count} project(s) from solution.");
            return (inv, ws, sln);
        }
    }
}
