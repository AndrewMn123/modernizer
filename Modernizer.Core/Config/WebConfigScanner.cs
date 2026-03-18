using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Modernizer.Core.Model;
using Modernizer.Core.Util;
using Modernizer.Core.Detect; // for DetectorOptions

namespace Modernizer.Core.Config
{
    public static class WebConfigScanner
    {
        public static IEnumerable<Finding> ScanHandlersAndModules(
            string projectDir,
            string projectName,
            DetectorOptions opt)
        {
            var results = new List<Finding>();

            try
            {
                var cfgs = Directory
                    .GetFiles(projectDir, "web.config", SearchOption.TopDirectoryOnly)
                    .Concat(Directory.GetFiles(projectDir, "app.config", SearchOption.TopDirectoryOnly))
                    .ToArray();

                foreach (var cfg in cfgs)
                {
                    try
                    {
                        // Load with line info preserved
                        var x = XDocument.Load(cfg, LoadOptions.SetLineInfo);
                        if (x.Root == null) continue;

                        string fileForFinding = opt.RedactPaths
                            ? (opt.Salt is not null ? Redactor.HashPathDeterministic(cfg, opt.Salt) : Sha256Short(cfg))
                            : cfg;

                        // system.web
                        var systemWeb = x.Root.Element("system.web");
                        if (systemWeb != null)
                        {
                            var httpHandlers = systemWeb.Element("httpHandlers");
                            if (httpHandlers != null)
                            {
                                foreach (var add in httpHandlers.Elements("add"))
                                    results.Add(MakeFindingHandler(projectName, fileForFinding, add, opt));
                            }

                            var httpModules = systemWeb.Element("httpModules");
                            if (httpModules != null)
                            {
                                foreach (var add in httpModules.Elements("add"))
                                    results.Add(MakeFindingModule(projectName, fileForFinding, add, opt));
                            }
                        }

                        // system.webServer
                        var systemWebServer = x.Root.Element("system.webServer");
                        if (systemWebServer != null)
                        {
                            var handlers = systemWebServer.Element("handlers");
                            if (handlers != null)
                            {
                                foreach (var add in handlers.Elements("add"))
                                    results.Add(MakeFindingHandler(projectName, fileForFinding, add, opt));
                            }

                            var modules = systemWebServer.Element("modules");
                            if (modules != null)
                            {
                                foreach (var add in modules.Elements("add"))
                                    results.Add(MakeFindingModule(projectName, fileForFinding, add, opt));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"WebConfigScanner parse error in '{projectName}' ({cfg}): {ex.Message}");
                        ErrorSink.Add("WebConfigScanner", "Warning", $"Parse error: {ex.Message}", project: projectName, document: Path.GetFileName(cfg));
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"WebConfigScanner IO error in '{projectName}': {ex.Message}");
                ErrorSink.Add("WebConfigScanner", "Warning", $"IO error: {ex.Message}", project: projectName);
            }

            return results;
        }

        /// <summary>
        /// Get line number from XElement if line info is available.
        /// </summary>
        private static int GetLineNumber(XElement element)
        {
            if (element is IXmlLineInfo lineInfo && lineInfo.HasLineInfo())
                return lineInfo.LineNumber;
            return 0;
        }

        private static Finding MakeFindingHandler(string projectName, string file, XElement add, DetectorOptions opt)
        {
            var name = Attr(add, "name");
            var path = Attr(add, "path");
            var verb = Attr(add, "verb");
            var type = Attr(add, "type");
            var pre = Attr(add, "preCondition");

            var snippet = opt.StripSnippets ? "" :
                $"name={name}; path={path}; verb={verb}; type={type}; preCondition={pre}";

            const string ruleId = "HTTP_HANDLER_CONFIG";
            var ruleInfo = RuleMetadata.Get(ruleId);

            return new Finding
            {
                Id = ruleId,
                Project = projectName,
                File = file,
                Line = GetLineNumber(add),
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "info"
                },
                Snippet = snippet,
                EffortHours = ruleInfo?.EffortHours ?? 4,
                Category = ruleInfo?.Category ?? "ASP.NET",
                MigrationPath = ruleInfo?.MigrationPath ?? "Convert to middleware or minimal API endpoint."
            };
        }

        private static Finding MakeFindingModule(string projectName, string file, XElement add, DetectorOptions opt)
        {
            var name = Attr(add, "name");
            var type = Attr(add, "type");
            var pre = Attr(add, "preCondition");

            var snippet = opt.StripSnippets ? "" :
                $"name={name}; type={type}; preCondition={pre}";

            const string ruleId = "HTTP_MODULE_CONFIG";
            var ruleInfo = RuleMetadata.Get(ruleId);

            return new Finding
            {
                Id = ruleId,
                Project = projectName,
                File = file,
                Line = GetLineNumber(add),
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "info"
                },
                Snippet = snippet,
                EffortHours = ruleInfo?.EffortHours ?? 4,
                Category = ruleInfo?.Category ?? "ASP.NET",
                MigrationPath = ruleInfo?.MigrationPath ?? "Rewrite as middleware class with InvokeAsync method."
            };
        }

        private static string Attr(XElement e, string name) => (string?)e.Attribute(name) ?? "";

        private static string Sha256Short(string input)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(bytes)[..16];
        }

        /// <summary>
        /// Scans a project directory for Web Forms files (.aspx, .ascx, .master) 
        /// and generates findings for each file. These represent the actual UI layer
        /// files that require rewrite, complementing the code-behind detection.
        /// </summary>
        public static IEnumerable<Finding> ScanWebFormsFiles(
            string projectDir,
            string projectName,
            DetectorOptions opt)
        {
            var results = new List<Finding>();

            try
            {
                // Scan for .aspx files (Web Forms pages)
                var aspxFiles = Directory
                    .GetFiles(projectDir, "*.aspx", SearchOption.AllDirectories)
                    .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f))
                    .ToList();

                foreach (var file in aspxFiles)
                {
                    results.Add(MakeWebFormsFileFinding("WEBFORMS_ASPX_FILE", projectName, file, opt,
                        "ASPX Page File", "Web Forms .aspx page requires complete rewrite to Razor Pages, MVC, or Blazor."));
                }

                // Scan for .aspx.cs code-behind files
                var codeBehindFiles = Directory
                    .GetFiles(projectDir, "*.aspx.cs", SearchOption.AllDirectories)
                    .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f))
                    .ToList();

                foreach (var file in codeBehindFiles)
                {
                    results.Add(MakeWebFormsFileFinding("WEBFORMS_CODEBEHIND", projectName, file, opt,
                        "ASPX Code-Behind", "Web Forms code-behind requires complete rewrite to Razor Pages, MVC, or Blazor."));
                }

                // Scan for .ascx files (User Controls)
                var ascxFiles = Directory
                    .GetFiles(projectDir, "*.ascx", SearchOption.AllDirectories)
                    .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f))
                    .ToList();

                foreach (var file in ascxFiles)
                {
                    results.Add(MakeWebFormsFileFinding("WEBFORMS_ASCX_FILE", projectName, file, opt,
                        "ASCX User Control", "Web Forms .ascx user control requires rewrite to Razor partial view, View Component, or Blazor component."));
                }

                // Scan for .master files (Master Pages)
                var masterFiles = Directory
                    .GetFiles(projectDir, "*.master", SearchOption.AllDirectories)
                    .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f))
                    .ToList();

                foreach (var file in masterFiles)
                {
                    results.Add(MakeWebFormsFileFinding("WEBFORMS_MASTER_FILE", projectName, file, opt,
                        "Master Page File", "Web Forms .master page requires rewrite to Razor Layout (_Layout.cshtml)."));
                }

                Logger.Info($"WebConfigScanner found {aspxFiles.Count} .aspx, {codeBehindFiles.Count} code-behind, {ascxFiles.Count} .ascx, {masterFiles.Count} .master files in {projectName}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"WebConfigScanner.ScanWebFormsFiles IO error in '{projectName}': {ex.Message}");
                ErrorSink.Add("WebConfigScanner", "Warning", $"Web Forms file scan error: {ex.Message}", project: projectName);
            }

            return results;
        }

        /// <summary>
        /// Scans Razor view files (.cshtml) for legacy helper patterns that need migration.
        /// </summary>
        public static IEnumerable<Finding> ScanRazorFiles(
            string projectDir,
            string projectName,
            DetectorOptions opt)
        {
            var results = new List<Finding>();

            try
            {
                var cshtmlFiles = Directory
                    .GetFiles(projectDir, "*.cshtml", SearchOption.AllDirectories)
                    .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f))
                    .ToList();

                foreach (var file in cshtmlFiles)
                {
                    try
                    {
                        var content = File.ReadAllText(file);
                        var lines = content.Split('\n');
                        
                        string fileForFinding = opt.RedactPaths
                            ? (opt.Salt is not null ? Redactor.HashPathDeterministic(file, opt.Salt) : Sha256Short(file))
                            : file;

                        for (int i = 0; i < lines.Length; i++)
                        {
                            var line = lines[i];
                            var lineNum = i + 1;

                            // @Styles.Render
                            if (line.Contains("@Styles.Render") || line.Contains("Styles.Render("))
                            {
                                results.Add(MakeRazorFinding("RAZOR_STYLES_RENDER", projectName, fileForFinding, lineNum, 
                                    line.Trim(), opt));
                            }

                            // @Scripts.Render
                            if (line.Contains("@Scripts.Render") || line.Contains("Scripts.Render("))
                            {
                                results.Add(MakeRazorFinding("RAZOR_SCRIPTS_RENDER", projectName, fileForFinding, lineNum,
                                    line.Trim(), opt));
                            }

                            // @Html.Action or @Html.RenderAction
                            if (line.Contains("@Html.Action") || line.Contains("Html.Action(") ||
                                line.Contains("@Html.RenderAction") || line.Contains("Html.RenderAction("))
                            {
                                results.Add(MakeRazorFinding("MVC_HTML_ACTION", projectName, fileForFinding, lineNum,
                                    line.Trim(), opt));
                            }

                            // @Html.AntiForgeryToken
                            if (line.Contains("@Html.AntiForgeryToken"))
                            {
                                results.Add(MakeRazorFinding("RAZOR_ANTIFORGERYTOKEN", projectName, fileForFinding, lineNum,
                                    line.Trim(), opt));
                            }

                            // @RenderSection (informational)
                            if (line.Contains("@RenderSection"))
                            {
                                results.Add(MakeRazorFinding("RAZOR_SECTION", projectName, fileForFinding, lineNum,
                                    line.Trim(), opt));
                            }

                            // Common @Html helpers that benefit from Tag Helper migration
                            if (line.Contains("@Html.BeginForm") || line.Contains("@Html.ActionLink") ||
                                line.Contains("@Html.TextBoxFor") || line.Contains("@Html.DropDownListFor") ||
                                line.Contains("@Html.EditorFor") || line.Contains("@Html.ValidationMessageFor"))
                            {
                                results.Add(MakeRazorFinding("RAZOR_HTML_HELPERS", projectName, fileForFinding, lineNum,
                                    line.Trim(), opt));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Error scanning Razor file {file}: {ex.Message}");
                    }
                }

                if (cshtmlFiles.Count > 0)
                    Logger.Info($"WebConfigScanner scanned {cshtmlFiles.Count} .cshtml files in {projectName}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"WebConfigScanner.ScanRazorFiles IO error in '{projectName}': {ex.Message}");
                ErrorSink.Add("WebConfigScanner", "Warning", $"Razor file scan error: {ex.Message}", project: projectName);
            }

            return results;
        }

        private static Finding MakeRazorFinding(
            string ruleId,
            string projectName,
            string filePath,
            int lineNumber,
            string snippet,
            DetectorOptions opt)
        {
            var ruleInfo = RuleMetadata.Get(ruleId);

            return new Finding
            {
                Id = ruleId,
                Project = projectName,
                File = filePath,
                Line = lineNumber,
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "medium"
                },
                Snippet = opt.StripSnippets ? "" : (snippet.Length > 120 ? snippet.Substring(0, 117) + "..." : snippet),
                EffortHours = ruleInfo?.EffortHours ?? 1,
                Category = ruleInfo?.Category ?? "Razor",
                MigrationPath = ruleInfo?.MigrationPath ?? "Update for ASP.NET Core Razor syntax."
            };
        }

        private static Finding MakeWebFormsFileFinding(
            string ruleId,
            string projectName,
            string filePath,
            DetectorOptions opt,
            string defaultName,
            string defaultMigrationPath)
        {
            string fileForFinding = opt.RedactPaths
                ? (opt.Salt is not null ? Redactor.HashPathDeterministic(filePath, opt.Salt) : Sha256Short(filePath))
                : filePath;

            var ruleInfo = RuleMetadata.Get(ruleId);

            return new Finding
            {
                Id = ruleId,
                Project = projectName,
                File = fileForFinding,
                Line = 1, // File-level finding, use line 1
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "high" // Default to high for Web Forms files
                },
                Snippet = opt.StripSnippets ? "" : Path.GetFileName(filePath),
                EffortHours = ruleInfo?.EffortHours ?? 0,
                Category = ruleInfo?.Category ?? "Web Forms",
                MigrationPath = ruleInfo?.MigrationPath ?? defaultMigrationPath
            };
        }
    }
}
