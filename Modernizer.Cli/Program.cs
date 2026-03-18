using Microsoft.CodeAnalysis.MSBuild;
using Modernizer.Core.Config;
using Modernizer.Core.Detect;
using Modernizer.Core.Load;
using Modernizer.Core.Model;
using Modernizer.Core.Util;
using Newtonsoft.Json;

// Usage / args
if (args.Length < 2 || args[0] != "analyze")
{
    Console.WriteLine("Usage: modernizer analyze <path-to-sln> " +
                      "[--out <dir>] [--redact-paths] [--strip-snippets] " +
                      "[--include <csv-globs>] [--exclude <csv-globs>] " +
                      "[--max-degree <n>] [--timeout-seconds <n>] " +
                      "[--max-doc-lines <n>] [--max-doc-bytes <n>] [--max-docs-per-project <n>] " +
                      "[--salt-hex <HEX>] [--json-only] [--report-scanned-only]");
    Console.WriteLine();
    Console.WriteLine("Examples:");
    Console.WriteLine("  modernizer analyze My.sln --include \"*Web*\" --exclude \"*Tests*\"");
    Console.WriteLine("  modernizer analyze My.sln --max-degree 4 --timeout-seconds 120");
    Console.WriteLine("  modernizer analyze My.sln --redact-paths --salt-hex 0F0E0D...");
    return;
}

var slnPath = args[1];
var outDir = ".\\out";
var redact = args.Contains("--redact-paths");
var strip = args.Contains("--strip-snippets");
var jsonOnly = args.Contains("--json-only");
var reportScannedOnly = args.Contains("--report-scanned-only");

int? maxDegree = null;
TimeSpan? perProjectTimeout = null;
string includeCsv = "";
string excludeCsv = "";
int? maxDocLines = null;
int? maxDocBytes = null;
int? maxDocsPerProject = null;
string? saltHex = null;

// Parse args
for (int i = 2; i < args.Length; i++)
{
    if (args[i] == "--out" && i + 1 < args.Length) { outDir = args[i + 1]; i++; }
    else if (args[i] == "--redact-paths") { redact = true; }
    else if (args[i] == "--strip-snippets") { strip = true; }
    else if (args[i] == "--include" && i + 1 < args.Length) { includeCsv = args[i + 1]; i++; }
    else if (args[i] == "--exclude" && i + 1 < args.Length) { excludeCsv = args[i + 1]; i++; }
    else if (args[i] == "--max-degree" && i + 1 < args.Length && int.TryParse(args[i + 1], out var md)) { maxDegree = md; i++; }
    else if (args[i] == "--timeout-seconds" && i + 1 < args.Length && int.TryParse(args[i + 1], out var sec)) { perProjectTimeout = TimeSpan.FromSeconds(sec); i++; }
    else if (args[i] == "--max-doc-lines" && i + 1 < args.Length && int.TryParse(args[i + 1], out var mdl)) { maxDocLines = mdl; i++; }
    else if (args[i] == "--max-doc-bytes" && i + 1 < args.Length && int.TryParse(args[i + 1], out var mdb)) { maxDocBytes = mdb; i++; }
    else if (args[i] == "--max-docs-per-project" && i + 1 < args.Length && int.TryParse(args[i + 1], out var mdpp)) { maxDocsPerProject = mdpp; i++; }
    else if (args[i] == "--salt-hex" && i + 1 < args.Length) { saltHex = args[i + 1]; i++; }
    else if (args[i] == "--json-only") { jsonOnly = true; }
    else if (args[i] == "--report-scanned-only") { reportScannedOnly = true; }
}

var logDir = Path.Combine(outDir, "logs");
Directory.CreateDirectory(outDir);
Directory.CreateDirectory(logDir);

// Graceful cancellation (Ctrl+C)
var globalCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    globalCts.Cancel();
    Console.Error.WriteLine("\nCancel requested… finishing current tasks.");
};

// Per-run redaction salt
byte[]? salt = null;
if (redact)
{
    if (!string.IsNullOrWhiteSpace(saltHex))
    {
        try
        {
            salt = Redactor.ParseHex(saltHex);
        }
        catch (Exception ex)
        {
            ErrorSink.Add("Program", "Warning", $"Invalid --salt-hex: {ex.Message}");
            salt = Redactor.GenerateSalt();
        }
    }
    else
    {
        salt = Redactor.GenerateSalt();
    }
    var toolVersion = typeof(Program).Assembly.GetName().Version?.ToString();
    var rulesVersion = "v1"; // bump when rule packs version
    Redactor.WriteAttestation(outDir, salt, toolVersion, rulesVersion);
}

Logger.Info($"Args: {string.Join(" ", args)}");
Logger.Info($"OutDir={Path.GetFullPath(outDir)}  RedactPaths={redact}  StripSnippets={strip}");

MSBuildWorkspace? ws = null;
try
{
    Console.WriteLine($"Loading solution: {slnPath}");
    var (inv, wsCreated, sln) = await SolutionLoader.LoadAsync(slnPath, globalCts.Token);
    ws = wsCreated;

    // Build include/exclude lists and filter projects by name
    List<string> includes = Glob.ParseCsv(includeCsv);
    List<string> excludes = Glob.ParseCsv(excludeCsv);

    var allProjects = sln.Projects.ToList();
    var filteredProjects = allProjects
        .Where(p => Glob.IsIncluded(p.Name, includes, excludes))
        .ToList();

    Logger.Info($"Filtering: include=({string.Join(",", includes)}), exclude=({string.Join(",", excludes)})");
    Logger.Info($"Projects total={allProjects.Count}, filtered={filteredProjects.Count}");
    Console.WriteLine($"Scanning {filteredProjects.Count} project(s) (of {allProjects.Count})...");

    // Initialize telemetry with the number of projects we'll actually scan
    Telemetry.Init(filteredProjects.Count);

    var detOpt = new DetectorOptions
    {
        RedactPaths = redact,
        StripSnippets = strip,
        Salt = salt,
        MaxDocLines = maxDocLines,
        MaxDocBytes = maxDocBytes,
        MaxDocsPerProject = maxDocsPerProject
    };

    Console.WriteLine("Scanning WCF (web.config/app.config)...");
    foreach (var p in filteredProjects)
    {
        var projDir = Path.GetDirectoryName(p.FilePath!)!;
        WcfConfigParser.ScanProjectForWcf(projDir, p.Name, inv);
    }

    Console.WriteLine("Scanning web.config for HttpHandlers/HttpModules...");
    var configFindings = new List<Finding>();
    foreach (var p in filteredProjects)
    {
        var dir = Path.GetDirectoryName(p.FilePath!)!;
        configFindings.AddRange(WebConfigScanner.ScanHandlersAndModules(dir, p.Name, detOpt));
        // Scan for Web Forms files (.aspx, .ascx, .master)
        configFindings.AddRange(WebConfigScanner.ScanWebFormsFiles(dir, p.Name, detOpt));
        // Scan Razor files (.cshtml) for legacy helpers
        configFindings.AddRange(WebConfigScanner.ScanRazorFiles(dir, p.Name, detOpt));
    }

    List<Finding> findings = new();

    if (filteredProjects.Count > 0)
    {
        // Live progress spinner while detectors run
        Console.WriteLine("Running code detectors...");
        var progressCts = new CancellationTokenSource();
        var progressTask = Task.Run(async () =>
        {
            var spinner = new[] { '|', '/', '-', '\\' }; int si = 0;
            while (!progressCts.IsCancellationRequested)
            {
                var (done, total) = Telemetry.Progress;
                Console.Write($"\rScanning projects: {done}/{total} {spinner[si++ % spinner.Length]}   ");
                await Task.Delay(125);
            }
        }, CancellationToken.None);

        findings = await Detectors.RunAsync(
            filteredProjects, inv, detOpt,
            maxDegree, perProjectTimeout, globalCts.Token);

        // stop spinner
        progressCts.Cancel();
        await progressTask;

        // Final repaint to total/total (e.g., 100/100)
        var (done, total) = Telemetry.Progress;
        Console.Write($"\rScanning projects: {total}/{total} ✓   ");
        Console.WriteLine();
    }
    else
    {
        Console.WriteLine("No projects matched the filters. Skipping code detectors.");
    }

    // Merge config findings
    findings.AddRange(configFindings);

    // Scan Web Site Projects (folder-based scanning for legacy projects without .csproj)
    var webSiteProjects = SolutionParser.FindWebSiteProjects(slnPath);
    if (webSiteProjects.Count > 0)
    {
        Console.WriteLine($"Scanning {webSiteProjects.Count} Web Site Project(s)...");
        foreach (var webSite in webSiteProjects)
        {
            if (globalCts.Token.IsCancellationRequested) break;
            
            // Apply include/exclude filters to Web Site Projects too
            if (!Glob.IsIncluded(webSite.Name, includes, excludes))
            {
                Logger.Info($"Web Site Project '{webSite.Name}' excluded by filters");
                continue;
            }

            var webSiteFindings = await WebSiteScanner.ScanAsync(webSite, inv, detOpt, globalCts.Token);
            findings.AddRange(webSiteFindings);
            
            // Also scan web.config, Web Forms files, and Razor files in Web Site folders
            findings.AddRange(WebConfigScanner.ScanHandlersAndModules(webSite.FolderPath, webSite.Name, detOpt));
            findings.AddRange(WebConfigScanner.ScanWebFormsFiles(webSite.FolderPath, webSite.Name, detOpt));
            findings.AddRange(WebConfigScanner.ScanRazorFiles(webSite.FolderPath, webSite.Name, detOpt));
            WcfConfigParser.ScanProjectForWcf(webSite.FolderPath, webSite.Name, inv);
        }
    }

    Console.WriteLine("Writing JSON artifacts...");
    File.WriteAllText(Path.Combine(outDir, "inventory.json"), JsonConvert.SerializeObject(inv, Formatting.Indented));
    File.WriteAllText(Path.Combine(outDir, "findings.json"), JsonConvert.SerializeObject(findings, Formatting.Indented));

    // Write errors.json (graceful fallback info, with optional redaction)
    var errorsPath = Path.Combine(outDir, "errors.json");
    ErrorSink.FlushTo(errorsPath, redactPaths: redact, salt: salt);
    var errorsCount = ErrorSink.Count;

    // Write telemetry.json (per-project durations/findings)
    Telemetry.FlushTo(Path.Combine(outDir, "telemetry.json"));

    // Build timings DTOs for the report
    var timingDtos = Telemetry.Snapshot()
        .Select(t => new ReportBuilder.ProjectTiming
        {
            Project = t.Project,
            DurationMs = t.DurationMs,
            Findings = t.Findings
        })
        .ToList();

    // Build the complete list of scanned projects (regular + Web Site Projects)
    var scannedProjectNames = filteredProjects.Select(p => p.Name).ToList();
    foreach (var wsp in webSiteProjects)
    {
        if (Glob.IsIncluded(wsp.Name, includes, excludes))
            scannedProjectNames.Add(wsp.Name);
    }

    // Optional: restrict report to scanned projects only
    Inventory invForReport = inv;
    if (reportScannedOnly)
    {
        var scannedSet = new HashSet<string>(scannedProjectNames);
        invForReport = new Inventory
        {
            SolutionPath = inv.SolutionPath,
            Projects = inv.Projects.Where(p => scannedSet.Contains(p.Name)).ToList(),
            WcfServices = inv.WcfServices.Where(w => scannedSet.Contains(w.ProjectName)).ToList(),
            SkippedProjects = inv.SkippedProjects
        };
    }

    // Report (unless json-only)
    if (!jsonOnly)
    {
        var totalProjectCount = allProjects.Count + webSiteProjects.Count;
        var filtersSummary = $"include=({string.Join(",", includes)}) " +
                             $"exclude=({string.Join(",", excludes)}) " +
                             $"scanned={scannedProjectNames.Count}/{totalProjectCount}";

        File.WriteAllText(
            Path.Combine(outDir, "report.html"),
            ReportBuilder.Build(
                invForReport,
                findings,
                redacted: redact,
                filtersSummary: filtersSummary,
                scannedProjects: scannedProjectNames,
                errorsCount: errorsCount,
                timings: timingDtos));
    }

    // Exit code for CI (simple version: non-zero if any issues)
    if (errorsCount > 0) Environment.ExitCode = 1;

    Console.WriteLine($"Done. See {Path.GetFullPath(outDir)}");

    // Dispose workspace to free MSBuild nodes/handles
    try { ws?.Dispose(); } catch { /* ignore */ }
}
catch (Exception ex)
{
    Logger.Error($"Unhandled: {ex}");
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    Environment.ExitCode = Environment.ExitCode == 0 ? 3 : Environment.ExitCode;
}
finally
{
    var logPath = Path.Combine(logDir, "scan.txt");
    Logger.FlushTo(logPath);
    Console.WriteLine($"Log written to {logPath}");
}
