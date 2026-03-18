using Modernizer.Core.Model;
using System.Text;
using System.Linq;
using System.Collections.Generic;

public static class ReportBuilder
{
    // Severity priority for sorting (higher = more severe = should appear first)
    private static int SeverityPriority(string severity) => severity switch
    {
        "high" => 3,
        "medium" => 2,
        "info" => 1,
        _ => 0
    };

    // DTO for timing coming from Program.cs
    public sealed class ProjectTiming
    {
        public string Project { get; set; } = "";
        public long DurationMs { get; set; }
        public int Findings { get; set; }
    }

    // Back-compat
    public static string Build(Inventory inv, List<Finding> findings, bool redacted)
        => Build(inv, findings, redacted, filtersSummary: null, scannedProjects: null, errorsCount: 0, timings: null);

    public static string Build(Inventory inv, List<Finding> findings, bool redacted, string? filtersSummary)
        => Build(inv, findings, redacted, filtersSummary, scannedProjects: null, errorsCount: 0, timings: null);

    // Preferred overload with filters, scanned set, errors count, and timings
    public static string Build(
        Inventory inv,
        List<Finding> findings,
        bool redacted,
        string? filtersSummary,
        IEnumerable<string>? scannedProjects,
        int errorsCount = 0,
        IEnumerable<ProjectTiming>? timings = null)
    {
        var scannedSet = scannedProjects != null
            ? new HashSet<string>(scannedProjects)
            : new HashSet<string>(findings.Select(f => f.Project));

        var timingList = timings?.ToList() ?? new List<ProjectTiming>();

        var byDetector = findings
            .GroupBy(f => f.Id)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Id)
            .ToList();

        var scannedCount = inv.Projects.Count(p => scannedSet.Contains(p.Name));
        var skippedCount = inv.Projects.Count - scannedCount;

        // Calculate effort using the new diminishing returns model
        var effortSummary = EffortCalculator.CalculateTotalEffort(findings);

        var sb = new StringBuilder();
        sb.Append(@"<!doctype html><html><head>
<meta charset=""utf-8""/>
<title>.NET Migration Assessment Report</title>
<style>
 body{font-family:Segoe UI,Arial,sans-serif;margin:20px; color:#1f2937;}
 h1,h2{margin-bottom:8px}
 table{border-collapse:collapse;width:100%;margin:10px 0;}
 th,td{border:1px solid #e5e7eb;padding:6px 8px;font-size:13px;vertical-align:top;}
 thead th{background:#f3f4f6;text-align:left;position:sticky;top:0;}
 .chip{display:inline-block;padding:2px 6px;border-radius:8px;background:#eef}
 .badge{display:inline-block;padding:2px 6px;border-radius:10px;margin-right:4px;font-size:12px;}
 .b-wpf{background:#e0f2fe;color:#075985;}
 .b-winforms{background:#ede9fe;color:#5b21b6;}
 .b-test{background:#dcfce7;color:#065f46;}
 .b-systemweb{background:#fee2e2;color:#991b1b;}
 .b-scanned{background:#dcfce7;color:#166534;}
 .b-skipped{background:#fee2e2;color:#991b1b;}
 .muted{color:#6b7280}
 .small{font-size:12px}
 .sticky{position:sticky;top:0;background:#fff;padding:8px 0;margin-bottom:8px;border-bottom:1px solid #e5e7eb;}
 a{color:#2563eb;text-decoration:none}
 a:hover{text-decoration:underline}
 .nav a{margin-right:10px}
 .barwrap{background:#f3f4f6;border:1px solid #e5e7eb; height:16px; width:420px;}
 .bar{background:#93c5fd; height:100%;}
 .count{font-variant-numeric:tabular-nums;}
 details{margin:8px 0;}
 summary{cursor:pointer; user-select:none;}
 .row{display:flex;flex-wrap:wrap;gap:24px;margin:12px 0;}
 .card{border:1px solid #e5e7eb;border-radius:8px;padding:12px}
 .effort-breakdown{font-size:11px;color:#6b7280;margin-top:4px;}
</style>
</head><body>
");

        // Header + nav
        var solutionName = System.IO.Path.GetFileNameWithoutExtension(inv.SolutionPath);
        sb.Append($"<div class='sticky'><h1>.NET Migration Assessment Report</h1>");
        sb.Append($"<div style='font-size: 16px; color: #4b5563; margin-bottom: 8px;'>{Escape(solutionName)}</div>");
        sb.Append("<div class='nav small muted'>");
        sb.Append("<a href='#executive'>Executive Summary</a>");
        sb.Append("<a href='#summary'>Summary</a>");
        sb.Append("<a href='#charts'>Charts</a>");
        sb.Append("<a href='#detectors'>Detector Summary</a>");
        sb.Append("<a href='#topoffenders'>Top Offenders</a>");
        sb.Append("<a href='#metrics'>Run Metrics</a>");
        sb.Append("<a href='#projects'>Projects</a>");
        sb.Append("<a href='#wcfmap'>WCF Map</a>");
        sb.Append("<a href='#findings'>Findings</a>");
        sb.Append("</div></div>");

        var solDisplay = redacted ? System.IO.Path.GetFileName(inv.SolutionPath) : inv.SolutionPath;
        sb.Append($"<div class='muted'>Solution: {Escape(solDisplay)} · Generated (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z</div>");

        // Quick links to artifacts
        sb.Append("<div class='muted'>");
        sb.Append($"Redaction: {(redacted ? "On" : "Off")} · ");
        sb.Append("<a href='logs/scan.txt'>logs/scan.txt</a> · ");
        sb.Append("<a href='inventory.json'>inventory.json</a> · ");
        sb.Append("<a href='findings.json'>findings.json</a> · ");
        sb.Append("<a href='telemetry.json'>telemetry.json</a>");
        if (redacted)
        {
            sb.Append(" · <a href='attest.txt'>attest.txt</a>");
        }
        sb.Append($" · <a href='errors.json'>errors.json</a> ({errorsCount} issues)");
        sb.Append("</div>");

        if (!string.IsNullOrWhiteSpace(filtersSummary))
            sb.Append($"<div class='muted small'>Filters applied: {Escape(filtersSummary!)}</div>");

        // ===== EXECUTIVE SUMMARY (Effort Estimation) =====
        sb.Append("<h2 id='executive'>Executive Summary</h2>");

        var highSeverityCount = findings.Count(f => f.Severity == "high");
        var highSeverityPct = findings.Count > 0 ? (int)Math.Round(100.0 * highSeverityCount / findings.Count) : 0;
        var projectsWithFindings = findings.Select(f => f.Project).Distinct().Count();
        
        // Calculate rewrite-required vs migratable findings
        var rewriteRequiredIds = new HashSet<string>(effortSummary.RewriteRequiredRules.Keys, StringComparer.OrdinalIgnoreCase);
        var rewriteRequiredFindings = findings.Count(f => rewriteRequiredIds.Contains(f.Id));
        var migratableFindings = findings.Count - rewriteRequiredFindings;
        var migratableHighSeverity = findings.Count(f => f.Severity == "high" && !rewriteRequiredIds.Contains(f.Id));

        // Format effort estimates (layered model)
        var baseHours = (int)Math.Round(effortSummary.BaseHours);
        var lowHours = (int)Math.Round(effortSummary.LowEstimate);
        var highHours = (int)Math.Round(effortSummary.HighEstimate);
        var highRiskHours = (int)Math.Round(effortSummary.HighRiskHours);
        var projectBaselineHours = (int)Math.Round(effortSummary.ProjectBaselineHours);
        var projectsWithMigratable = effortSummary.ProjectsWithMigratableFindings;
        var ruleHours = baseHours - projectBaselineHours;

        // Build conditional subtitles based on whether there are rewrite items
        var totalSubtitle = rewriteRequiredFindings > 0 
            ? $"{migratableFindings:N0} migratable · {rewriteRequiredFindings:N0} rewrite"
            : "";
        var effortSubtitle = rewriteRequiredFindings > 0 
            ? $"excludes {rewriteRequiredFindings:N0} rewrite items"
            : "";
        var highSeveritySubtitle = rewriteRequiredFindings > 0 
            ? $"{migratableHighSeverity:N0} in estimate"
            : "";

        sb.Append($@"
<div style='background: linear-gradient(135deg, #1e3a5f 0%, #2d5a87 100%); color: white; border-radius: 12px; padding: 24px; margin: 16px 0;'>
  <div style='display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 20px;'>
    <div style='text-align: center;'>
      <div style='font-size: 14px; opacity: 0.8; margin-bottom: 4px;'>Total Findings</div>
      <div style='font-size: 36px; font-weight: bold;'>{findings.Count:N0}</div>
      {(string.IsNullOrEmpty(totalSubtitle) ? "" : $"<div style='font-size: 12px; opacity: 0.7; margin-top: 4px;'>{totalSubtitle}</div>")}
    </div>
    <div style='text-align: center;'>
      <div style='font-size: 14px; opacity: 0.8; margin-bottom: 4px;'>Expected Effort</div>
      <div style='font-size: 36px; font-weight: bold;'>{lowHours:N0} - {highHours:N0} hrs</div>
      {(string.IsNullOrEmpty(effortSubtitle) ? "" : $"<div style='font-size: 12px; opacity: 0.7; margin-top: 4px;'>{effortSubtitle}</div>")}
    </div>
    <div style='text-align: center;'>
      <div style='font-size: 14px; opacity: 0.8; margin-bottom: 4px;'>High Severity</div>
      <div style='font-size: 36px; font-weight: bold;'>{highSeverityCount:N0} <span style='font-size: 18px; opacity: 0.8;'>({highSeverityPct}%)</span></div>
      {(string.IsNullOrEmpty(highSeveritySubtitle) ? "" : $"<div style='font-size: 12px; opacity: 0.7; margin-top: 4px;'>{highSeveritySubtitle}</div>")}
    </div>
    <div style='text-align: center;'>
      <div style='font-size: 14px; opacity: 0.8; margin-bottom: 4px;'>Projects Affected</div>
      <div style='font-size: 36px; font-weight: bold;'>{projectsWithFindings:N0} / {inv.Projects.Count:N0}</div>
    </div>
  </div>
</div>");

        // Combined Effort Estimate section (breakdown + methodology in collapsible details)
        sb.Append($@"
<div style='background: #fefce8; border: 1px solid #eab308; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #854d0e; margin-bottom: 12px;'>📈 Effort Estimate</div>
  <table style='width: 100%; border-collapse: collapse; font-size: 14px;'>
    <tr style='border-bottom: 1px solid #fde047;'>
      <th style='text-align: left; padding: 8px 12px; color: #713f12;'>Estimate Type</th>
      <th style='text-align: right; padding: 8px 12px; color: #713f12;'>Hours</th>
      <th style='text-align: left; padding: 8px 12px; color: #713f12;'>Description</th>
    </tr>
    <tr style='border-bottom: 1px solid #fef08a;'>
      <td style='padding: 8px 12px;'>Base (Code Changes + Project Setup)</td>
      <td style='padding: 8px 12px; text-align: right; font-family: monospace;'>{baseHours:N0}h</td>
      <td style='padding: 8px 12px; color: #854d0e;'>
        Rule-level transformations: {ruleHours:N0}h + Project setup: {projectBaselineHours:N0}h ({projectsWithMigratable} projects × 3h)
      </td>
    </tr>
    <tr style='border-bottom: 1px solid #fef08a; background: #fef9c3;'>
      <td style='padding: 8px 12px; font-weight: 600;'>Expected (×1.5)</td>
      <td style='padding: 8px 12px; text-align: right; font-family: monospace; font-weight: bold;'>{lowHours:N0} - {highHours:N0}h</td>
      <td style='padding: 8px 12px; color: #854d0e;'>Includes integration, testing, and normal friction</td>
    </tr>
    <tr>
      <td style='padding: 8px 12px;'>High-Risk (×2.0)</td>
      <td style='padding: 8px 12px; text-align: right; font-family: monospace;'>{highRiskHours:N0}h</td>
      <td style='padding: 8px 12px; color: #854d0e;'>For brittle systems with poor tests or tribal knowledge</td>
    </tr>
  </table>
  
  <details style='margin-top: 12px;'>
    <summary style='cursor: pointer; color: #854d0e; font-size: 13px;'>How are these estimates calculated?</summary>
    <div style='margin-top: 12px; padding: 12px; background: #fef9c3; border-radius: 6px; font-size: 13px; color: #713f12;'>
      <div style='margin-bottom: 8px;'><b>Layer 1: Code Transformation (Base)</b> — First occurrence of each pattern requires analysis and design. Subsequent occurrences benefit from established solutions (diminishing returns). Additionally, each project with findings includes a 3h baseline for SDK-style conversion, NuGet updates, Program.cs/Startup.cs setup, DI registration, build, and smoke test.</div>
      <div style='margin-bottom: 8px;'><b>Layer 2: Integration Overhead (×1.5)</b> — Real migrations include investigation, edge cases, build failures, cross-project coupling, and regression testing.</div>
      <div><b>Layer 3: Risk Adjustment</b> — Expected (×1.5) for normal legacy; High-Risk (×2.0) for brittle systems with poor tests or tribal knowledge.</div>
    </div>
  </details>
  
  <div style='font-size: 12px; color: #92400e; margin-top: 12px; font-style: italic;'>
    Estimates represent implementation effort only. Business-driven scope changes, external dependencies, and deployment/rollout are excluded.
  </div>
</div>");

        // Warning: Rewrite Required - Excluded from Estimate (moved up, before other warnings)
        if (effortSummary.RewriteRequiredRules.Count > 0)
        {
            var rewriteProjects = findings
                .Where(f => effortSummary.RewriteRequiredRules.ContainsKey(f.Id))
                .Select(f => f.Project)
                .Distinct()
                .ToList();
            
            sb.Append($@"
<div style='background: #fef2f2; border: 2px solid #ef4444; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #dc2626; margin-bottom: 8px; font-size: 16px;'>
    ⚠️ EXCLUDED FROM ESTIMATE — Rewrite Required
  </div>
  <div style='color: #991b1b; font-size: 14px; margin-bottom: 12px;'>
    The following <b>{effortSummary.RewriteRequiredCount:N0} patterns</b> across <b>{rewriteProjects.Count} project(s)</b> 
    cannot be incrementally migrated to .NET Core. They require a <b>complete rewrite</b> and are 
    <b>excluded from the effort estimates above</b>.
  </div>
  
  <table style='width: 100%; border-collapse: collapse; font-size: 13px; margin-bottom: 12px;'>
    <tr style='border-bottom: 2px solid #fecaca; background: #fee2e2;'>
      <th style='text-align: left; padding: 8px 10px; color: #991b1b;'>Pattern</th>
      <th style='text-align: right; padding: 8px 10px; color: #991b1b;'>Count</th>
      <th style='text-align: left; padding: 8px 10px; color: #991b1b;'>Affected Projects</th>
    </tr>");

            foreach (var kv in effortSummary.RewriteRequiredRules.OrderByDescending(x => x.Value.Occurrences))
            {
                var ruleInfo = RuleMetadata.Get(kv.Key);
                var ruleName = ruleInfo?.Name ?? kv.Key;
                var affectedProjects = findings
                    .Where(f => f.Id == kv.Key)
                    .Select(f => f.Project)
                    .Distinct()
                    .Take(5) // Limit display
                    .ToList();
                var projectsDisplay = string.Join(", ", affectedProjects);
                if (findings.Where(f => f.Id == kv.Key).Select(f => f.Project).Distinct().Count() > 5)
                    projectsDisplay += ", ...";
                    
                sb.Append($@"
    <tr style='border-bottom: 1px solid #fecaca;'>
      <td style='padding: 8px 10px;'><span class='chip'>{Escape(ruleName)}</span></td>
      <td style='padding: 8px 10px; text-align: right; font-weight: bold;'>{kv.Value.Occurrences:N0}</td>
      <td style='padding: 8px 10px; color: #7f1d1d; font-size: 12px;'>{Escape(projectsDisplay)}</td>
    </tr>");
            }
            
            sb.Append($@"
  </table>
  
  <div style='background: #fee2e2; border-radius: 6px; padding: 12px; margin-bottom: 12px;'>
    <div style='font-weight: 600; color: #991b1b; margin-bottom: 8px;'>Why are these excluded?</div>
    <div style='color: #7f1d1d; font-size: 13px;'>
      ASP.NET Web Forms (.aspx, ViewState, code-behind, custom controls) and similar patterns 
      have <b>no direct migration path</b> to ASP.NET Core. They must be rewritten using:
    </div>
    <ul style='margin: 8px 0 0 20px; padding: 0; color: #7f1d1d; font-size: 13px;'>
      <li><b>Blazor</b> — Component-based model, closest to Web Forms paradigm</li>
      <li><b>Razor Pages</b> — Page-based model, simpler than MVC</li>
      <li><b>MVC with Razor views</b> — Full MVC pattern</li>
    </ul>
  </div>
  
  <div style='color: #7f1d1d; font-size: 13px; font-style: italic;'>
    💡 Rewrite effort depends heavily on page complexity and target technology. 
    Contact us for a detailed rewrite assessment.
  </div>
</div>");
        }

        // Warning: Predominantly WebForms solution
        // When rewrite findings outnumber migratable findings 5:1 or more, the migration estimate
        // covers only a small fraction of the actual work. Flag this prominently.
        if (rewriteRequiredFindings > 0 && (migratableFindings == 0 || (double)rewriteRequiredFindings / migratableFindings >= 5.0))
        {
            var rewritePct = findings.Count > 0 ? (int)Math.Round(100.0 * rewriteRequiredFindings / findings.Count) : 0;
            sb.Append($@"
<div style='background: #fdf2f8; border: 2px solid #db2777; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #9d174d; margin-bottom: 8px; font-size: 16px;'>
    ⚠️ Predominantly WebForms Solution
  </div>
  <div style='color: #831843; font-size: 14px;'>
    <b>{rewriteRequiredFindings:N0}</b> of <b>{findings.Count:N0}</b> findings (<b>{rewritePct}%</b>) require
    a full rewrite. The <b>{lowHours:N0}–{highHours:N0} hour</b> migration estimate covers only the
    remaining <b>{migratableFindings:N0}</b> findings. In practice, much of this work may be absorbed
    into the broader rewrite effort.
  </div>
</div>");
        }

        // Warning: Skipped projects
        if (inv.SkippedProjects.Count > 0)
        {
            sb.Append(@"
<div style='background: #fef2f2; border: 1px solid #ef4444; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #dc2626; margin-bottom: 8px;'>⚠️ Incomplete Scan - Some Projects Could Not Be Analyzed</div>
  <div style='color: #991b1b; font-size: 14px; margin-bottom: 12px;'>
    The following projects were skipped. <b>Actual migration effort may be higher</b> than the estimates shown above.
  </div>
  <table style='width: 100%; border-collapse: collapse; font-size: 13px;'>
    <tr style='border-bottom: 1px solid #fecaca;'>
      <th style='text-align: left; padding: 6px 10px; color: #991b1b;'>Project</th>
      <th style='text-align: left; padding: 6px 10px; color: #991b1b;'>Reason</th>
    </tr>");
            foreach (var sp in inv.SkippedProjects)
            {
                sb.Append($@"
    <tr style='border-bottom: 1px solid #fecaca;'>
      <td style='padding: 6px 10px; font-weight: 500;'>{Escape(sp.Name)}</td>
      <td style='padding: 6px 10px;'>{Escape(sp.Reason)}</td>
    </tr>");
            }
            sb.Append(@"
  </table>
</div>");
        }

        // How to use this report
        sb.Append(@"
<div style='background: #f0f9ff; border: 1px solid #0ea5e9; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #0369a1; margin-bottom: 8px;'>📊 How to Use This Report</div>
  <div style='display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 16px; font-size: 14px; color: #0c4a6e;'>
    <div>
      <div style='font-weight: 600; margin-bottom: 4px;'>If you're migrating incrementally:</div>
      <div>The effort estimates show approximate hours to update each pattern to .NET Core equivalents while preserving your existing architecture.</div>
    </div>
    <div>
      <div style='font-weight: 600; margin-bottom: 4px;'>If you're planning a full rewrite:</div>
      <div>Use the findings count and categories to understand technical debt scope. Higher counts = more legacy complexity to replace. This data helps justify rewrite budgets.</div>
    </div>
  </div>
</div>");

        // Top Blockers by Category
        var topCategories = effortSummary.ByCategory
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .ToList();

        if (topCategories.Count > 0)
        {
            sb.Append(@"
<div style='background: #fef3c7; border: 1px solid #f59e0b; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #92400e; margin-bottom: 12px;'>⚠️ TOP MIGRATION BLOCKERS</div>
  <table style='width: 100%; border-collapse: collapse;'>
    <tr style='border-bottom: 1px solid #fcd34d;'>
      <th style='text-align: left; padding: 8px 12px; color: #78350f;'>Category</th>
      <th style='text-align: right; padding: 8px 12px; color: #78350f;'>Findings</th>
      <th style='text-align: right; padding: 8px 12px; color: #78350f;'>Est. Hours</th>
      <th style='text-align: left; padding: 8px 12px; color: #78350f;'>Primary Pattern</th>
    </tr>");
            foreach (var cat in topCategories)
            {
                var categoryFindings = findings.Where(f => f.Category == cat.Key).ToList();
                var count = categoryFindings.Count;
                if (count == 0)
                {
                    // Synthetic category (e.g., "Project Setup") — no individual findings
                    sb.Append($@"
    <tr style='border-bottom: 1px solid #fde68a;'>
      <td style='padding: 8px 12px; font-weight: 500;'>{Escape(cat.Key)}</td>
      <td style='padding: 8px 12px; text-align: right;'>—</td>
      <td style='padding: 8px 12px; text-align: right; font-weight: bold;'>~{cat.Value:N0}</td>
      <td style='padding: 8px 12px; color: #78350f;'>Per-project baseline (csproj, NuGet, DI, build)</td>
    </tr>");
                    continue;
                }
                var topRule = categoryFindings
                    .GroupBy(f => f.Id)
                    .OrderByDescending(g => g.Count())
                    .First().Key;
                var ruleInfo = RuleMetadata.Get(topRule);
                var ruleName = ruleInfo?.Name ?? topRule;
                sb.Append($@"
    <tr style='border-bottom: 1px solid #fde68a;'>
      <td style='padding: 8px 12px; font-weight: 500;'>{Escape(cat.Key)}</td>
      <td style='padding: 8px 12px; text-align: right;'>{count:N0}</td>
      <td style='padding: 8px 12px; text-align: right; font-weight: bold;'>~{cat.Value:N0}</td>
      <td style='padding: 8px 12px; color: #78350f;'>{Escape(ruleName)}</td>
    </tr>");
            }
            sb.Append(@"
  </table>
</div>");
        }

        // Migration Guidance Quick Reference (with detailed breakdown)
        var topRules = effortSummary.ByRule
            .OrderByDescending(kv => kv.Value.TotalHours)
            .Take(5)
            .ToList();

        if (topRules.Count > 0)
        {
            sb.Append(@"
<div style='background: #ecfdf5; border: 1px solid #10b981; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #065f46; margin-bottom: 12px;'>📋 MIGRATION GUIDANCE (Top Issues by Effort)</div>");
            foreach (var kv in topRules)
            {
                var ruleId = kv.Key;
                var breakdown = kv.Value;
                var ruleInfo = RuleMetadata.Get(ruleId);
                if (ruleInfo != null)
                {
                    // Build scope indicator
                    var scopeNote = ruleInfo.EffortScope switch
                    {
                        EffortScope.File => $" across {breakdown.EffectiveCount} files",
                        EffortScope.Project => $" across {breakdown.EffectiveCount} projects",
                        EffortScope.Solution => " (solution-wide)",
                        _ => ""
                    };
                    
                    // Build breakdown detail - handle special cases
                    string breakdownDetail;
                    if (ruleId.Equals("WCF_OPERATION_CONTRACT", StringComparison.OrdinalIgnoreCase))
                    {
                        // WCF OperationContract has special amortized calculation
                        breakdownDetail = $"Amortized: 0.25h per operation, capped at 8h per service ({breakdown.EffectiveCount} services)";
                    }
                    else if (breakdown.FirstInstanceHours == 0 && breakdown.IncrementalHours > 0)
                    {
                        // Rules where effort is included in a parent rule
                        breakdownDetail = $"Incremental only: {breakdown.IncrementalHours:N1}h (setup included in parent rule)";
                    }
                    else if (breakdown.FirstInstanceHours > 0 && breakdown.IncrementalHours > 0)
                    {
                        breakdownDetail = $"First: {breakdown.FirstInstanceHours:N1}h + Incremental: {breakdown.IncrementalHours:N1}h";
                    }
                    else if (breakdown.FirstInstanceHours > 0)
                    {
                        breakdownDetail = $"First instance: {breakdown.FirstInstanceHours:N1}h";
                    }
                    else
                    {
                        breakdownDetail = $"Total: {breakdown.TotalHours:N1}h";
                    }
                    
                    sb.Append($@"
  <div style='background: white; border-radius: 6px; padding: 12px; margin-bottom: 8px;'>
    <div style='display: flex; justify-content: space-between; align-items: center;'>
      <span style='font-weight: 600; color: #065f46;'>{Escape(ruleInfo.Name)}</span>
      <span style='background: #d1fae5; color: #065f46; padding: 2px 8px; border-radius: 4px; font-size: 12px;'>{breakdown.Occurrences} occurrences{scopeNote} · ~{breakdown.TotalHours:N0} hrs</span>
    </div>
    <div style='color: #047857; font-size: 13px; margin-top: 4px;'>→ {Escape(ruleInfo.MigrationPath)}</div>
    <div class='effort-breakdown'>💡 {breakdownDetail}</div>
  </div>");
                }
            }
            sb.Append("</div>");
        }

        // ===== Summary =====
        sb.Append("<h2 id='summary'>Summary</h2>");
        var sysWeb = inv.Projects.Count(p => p.ReferencesSystemWeb);
        sb.Append($"<p>Projects: <b>{inv.Projects.Count}</b> · With System.Web: <b class='count'>{sysWeb}</b> · Scanned: <b class='count'>{scannedCount}</b> · Findings: <b class='count'>{findings.Count}</b></p>");

        // ===== Charts =====
        sb.Append("<h2 id='charts'>Charts</h2>");
        sb.Append("<div class='row'>");
        sb.Append("<div class='card'><div class='small muted'>Findings by Category</div>");
        var catHist = findings.GroupBy(f => f.Category)
            .Select(g => (label: g.Key, value: g.Count()))
            .OrderByDescending(x => x.value)
            .ToList();
        sb.Append(BarChartH(catHist, 340));
        sb.Append("</div>");
        sb.Append("<div class='card'><div class='small muted'>Findings by Severity</div>");
        var sevHist = findings.GroupBy(f => f.Severity)
            .Select(g => (label: g.Key, value: g.Count()))
            .OrderByDescending(x => SeverityPriority(x.label))
            .ToList();
        sb.Append(BarChartH(sevHist, 340));
        sb.Append("</div>");
        sb.Append("<div class='card'><div class='small muted'>Projects Scanned vs Skipped</div>");
        sb.Append(Donut(scannedCount, skippedCount, 50, "Scanned", "Skipped"));
        sb.Append("</div>");
        sb.Append("</div>");

        // Effort by Category chart
        sb.Append("<div class='row'>");
        sb.Append("<div class='card'><div class='small muted'>Estimated Hours by Category</div>");
        var effortHist = effortSummary.ByCategory
            .Select(kv => (label: kv.Key, value: (int)Math.Round(kv.Value)))
            .OrderByDescending(x => x.value)
            .ToList();
        sb.Append(BarChartH(effortHist, 340));
        sb.Append("</div>");
        sb.Append("</div>");

        // ===== Detector Summary =====
        sb.Append("<h2 id='detectors'>Detector Summary</h2>");
        sb.Append("<div class='card'>");
        sb.Append("<table><tr><th>Rule ID</th><th>Name</th><th>Category</th><th>Occurrences</th><th>Effective</th><th>Est. Hours</th><th>Breakdown</th></tr>");
        foreach (var det in effortSummary.ByRule.OrderByDescending(kv => kv.Value.TotalHours))
        {
            var ruleInfo = RuleMetadata.Get(det.Key);
            var breakdown = det.Value;
            
            // Special display for WCF_OPERATION_CONTRACT - amortized at service level
            string breakdownText;
            string effectiveDisplay;
            if (det.Key.Equals("WCF_OPERATION_CONTRACT", StringComparison.OrdinalIgnoreCase))
            {
                effectiveDisplay = $"{breakdown.EffectiveCount} svc";
                breakdownText = "Amortized at service level (0.25h/op, 8h cap/svc)";
            }
            else if (breakdown.EffectiveCount == 0)
            {
                effectiveDisplay = "0";
                breakdownText = "Fully covered by specific rules";
            }
            else if (breakdown.EffectiveCount == 1)
            {
                effectiveDisplay = breakdown.EffectiveCount.ToString();
                breakdownText = breakdown.FirstInstanceHours > 0 
                    ? "First instance only" 
                    : "Single occurrence";
            }
            else if (breakdown.FirstInstanceHours == 0 && breakdown.IncrementalHours > 0)
            {
                // Rules where setup is included in a parent rule (rare)
                effectiveDisplay = breakdown.EffectiveCount.ToString();
                breakdownText = $"Incremental only: {breakdown.EffectiveCount} × {ruleInfo?.IncrementalHours ?? 0:N2}h";
            }
            else
            {
                effectiveDisplay = breakdown.EffectiveCount.ToString();
                breakdownText = $"First: {breakdown.FirstInstanceHours:N1}h + {breakdown.EffectiveCount - 1} × incr";
            }
            
            sb.Append($"<tr>");
            sb.Append($"<td><span class='chip'>{Escape(det.Key)}</span></td>");
            sb.Append($"<td>{Escape(ruleInfo?.Name ?? det.Key)}</td>");
            sb.Append($"<td>{Escape(ruleInfo?.Category ?? "")}</td>");
            sb.Append($"<td class='count'>{breakdown.Occurrences}</td>");
            sb.Append($"<td class='count'>{effectiveDisplay}</td>");
            sb.Append($"<td class='count'><b>{breakdown.TotalHours:N1}h</b></td>");
            sb.Append($"<td class='small muted'>{breakdownText}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table></div>");

        // High-Volume Warnings — flag rules where volume may indicate underestimated complexity
        {
            var volumeWarnings = GenerateVolumeWarnings(effortSummary, findings);
            if (volumeWarnings.Count > 0)
            {
                sb.Append(@"
<div style='background: #fffbeb; border: 1px solid #f59e0b; border-radius: 8px; padding: 16px; margin: 16px 0;'>
  <div style='font-weight: bold; color: #92400e; margin-bottom: 12px;'>⚠️ High-Volume Patterns — Review Recommended</div>
  <div style='color: #78350f; font-size: 13px; margin-bottom: 12px;'>
    The following patterns appear at unusually high volume. Effort estimates use diminishing returns 
    modeling, but high concentrations may indicate deeper architectural dependencies that 
    warrant closer review during migration planning.
  </div>");
                foreach (var warning in volumeWarnings)
                {
                    sb.Append($@"
  <div style='background: white; border-radius: 6px; padding: 10px 12px; margin-bottom: 8px; border-left: 3px solid #f59e0b;'>
    <div style='font-weight: 600; color: #92400e;'>{Escape(warning.RuleName)} — {warning.EffectiveCount} {Escape(warning.ScopeLabel)}</div>
    <div style='color: #78350f; font-size: 13px; margin-top: 4px;'>{Escape(warning.Message)}</div>
  </div>");
                }
                sb.Append("</div>");
            }
        }

        // Rewrite-Required Rules (excluded from effort calculation)
        if (effortSummary.RewriteRequiredRules.Count > 0)
        {
            sb.Append("<div class='card' style='margin-top: 12px; border: 2px solid #ef4444;'>");
            sb.Append("<div style='background: #fef2f2; margin: -12px -12px 12px -12px; padding: 10px 12px; border-radius: 6px 6px 0 0;'>");
            sb.Append("<span style='color: #dc2626; font-weight: bold;'>⚠️ Rewrite Required — Excluded from Estimate</span>");
            sb.Append("</div>");
            sb.Append("<table><tr><th>Rule ID</th><th>Name</th><th>Category</th><th>Occurrences</th><th>Est. Hours</th><th>Note</th></tr>");
            foreach (var det in effortSummary.RewriteRequiredRules.OrderByDescending(kv => kv.Value.Occurrences))
            {
                var ruleInfo = RuleMetadata.Get(det.Key);
                var breakdown = det.Value;
                
                sb.Append($"<tr style='background: #fef2f2;'>");
                sb.Append($"<td><span class='chip' style='background: #fee2e2;'>{Escape(det.Key)}</span></td>");
                sb.Append($"<td>{Escape(ruleInfo?.Name ?? det.Key)}</td>");
                sb.Append($"<td>{Escape(ruleInfo?.Category ?? "")}</td>");
                sb.Append($"<td class='count'>{breakdown.Occurrences}</td>");
                sb.Append($"<td class='count' style='color: #991b1b;'>—</td>");
                sb.Append($"<td class='small' style='color: #991b1b;'>Requires rewrite</td>");
                sb.Append("</tr>");
            }
            sb.Append("</table></div>");
        }

        // ===== Top Offenders =====
        sb.Append("<h2 id='topoffenders'>Top Offenders by Findings</h2>");
        var topProjects = findings.GroupBy(f => f.Project)
            .Select(g => new { Project = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .Take(10)
            .ToList();
        if (topProjects.Count > 0)
        {
            var maxCount = topProjects.Max(p => p.Count);
            sb.Append("<div class='card'><table><tr><th>Project</th><th>Findings</th><th>Bar</th></tr>");
            foreach (var p in topProjects)
            {
                var width = maxCount > 0 ? (int)Math.Round(420.0 * p.Count / maxCount) : 0;
                sb.Append("<tr>");
                sb.Append($"<td>{Escape(p.Project)}</td>");
                sb.Append($"<td class='count'>{p.Count}</td>");
                sb.Append($"<td><div class='barwrap'><div class='bar' style='width:{width}px'></div></div></td>");
                sb.Append("</tr>");
            }
            sb.Append("</table></div>");
        }

        // ===== Run Metrics (timings) =====
        if (timingList.Count > 0)
        {
            var totalMs = timingList.Sum(t => t.DurationMs);
            var avgMs = (int)Math.Round(timingList.Average(t => t.DurationMs));
            var slowest = timingList.OrderByDescending(t => t.DurationMs).Take(8).ToList();
            var maxMs = slowest.First().DurationMs;

            sb.Append("<h2 id='metrics'>Run Metrics</h2>");
            sb.Append($"<p>Total scan time (projects): <b class='count'>{totalMs:n0} ms</b> · Avg per project: <b class='count'>{avgMs:n0} ms</b></p>");

            sb.Append("<div class='card'><div class='small muted'>Slowest projects</div>");
            sb.Append("<table><tr><th>Project</th><th>Duration (ms)</th><th>Bar</th><th>Findings</th></tr>");
            foreach (var t in slowest)
            {
                var width = maxMs > 0 ? (int)Math.Round(420.0 * t.DurationMs / maxMs) : 0;
                sb.Append("<tr>");
                sb.Append($"<td>{Escape(t.Project)}</td>");
                sb.Append($"<td class='count'>{t.DurationMs:n0}</td>");
                sb.Append($"<td><div class='barwrap'><div class='bar' style='width:{width}px'></div></div></td>");
                sb.Append($"<td class='count'>{t.Findings}</td>");
                sb.Append("</tr>");
            }
            sb.Append("</table></div>");
        }

        // ===== Projects =====
        sb.Append("<h2 id='projects'>Projects</h2><table><tr><th>Name</th><th>Path</th><th>TFMs</th><th>Flags</th><th>Scan</th><th>Refs System.Web</th><th>Files</th><th>Packages</th></tr>");
        foreach (var p in inv.Projects
                 .OrderByDescending(x => scannedSet.Contains(x.Name))
                 .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var tfms = (p.TargetFrameworks != null && p.TargetFrameworks.Count > 0)
                ? string.Join(";", p.TargetFrameworks)
                : (p.TargetFrameworkMoniker ?? "?");

            var flags = new StringBuilder();
            if (p.UseWpf) flags.Append("<span class='badge b-wpf'>WPF</span>");
            if (p.UseWinForms) flags.Append("<span class='badge b-winforms'>WinForms</span>");
            if (p.IsTest) flags.Append("<span class='badge b-test'>Tests</span>");
            if (p.ReferencesSystemWeb) flags.Append("<span class='badge b-systemweb'>System.Web</span>");

            var scanned = scannedSet.Contains(p.Name);
            var scanBadge = scanned
                ? "<span class='badge b-scanned'>scanned</span>"
                : "<span class='badge b-skipped'>skipped</span>";

            var displayPath = redacted
                ? System.IO.Path.GetFileName(p.FilePath)
                : p.FilePath;

            sb.Append("<tr>");
            sb.Append($"<td>{Escape(p.Name)}</td>");
            sb.Append($"<td>{Escape(displayPath)}</td>");
            sb.Append($"<td>{Escape(tfms)}</td>");
            sb.Append($"<td>{flags}</td>");
            sb.Append($"<td>{scanBadge}</td>");
            sb.Append($"<td>{(p.ReferencesSystemWeb ? "Yes" : "No")}</td>");
            sb.Append($"<td class='count'>{p.SourceFileCount}</td>");
            sb.Append($"<td>{Escape(p.PackageStyle)}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table>");

        // ===== WCF Map =====
        if (inv.WcfServices.Count > 0)
        {
            var allBindings = inv.WcfServices
                .SelectMany(s => s.Endpoints.Select(e => e.Binding))
                .Where(b => !string.IsNullOrWhiteSpace(b))
                .ToList();

            sb.Append("<h2 id='wcfmap'>WCF Map</h2>");

            if (allBindings.Count > 0)
            {
                var hist = allBindings
                    .GroupBy(b => b)
                    .Select(g => new { Binding = g.Key, Count = g.Count() })
                    .OrderByDescending(x => x.Count)
                    .ThenBy(x => x.Binding)
                    .ToList();
                var max = hist.Max(x => x.Count);

                sb.Append("<h3>Bindings Histogram</h3>");
                sb.Append("<table><tr><th>Binding</th><th>Count</th><th>Bar</th></tr>");
                foreach (var h in hist)
                {
                    var width = max > 0 ? (int)Math.Round(420.0 * h.Count / max) : 0;
                    sb.Append("<tr>");
                    sb.Append($"<td>{Escape(h.Binding)}</td>");
                    sb.Append($"<td class='count'>{h.Count}</td>");
                    sb.Append($"<td><div class='barwrap'><div class='bar' style='width:{width}px'></div></div></td>");
                    sb.Append("</tr>");
                }
                sb.Append("</table>");
            }

            sb.Append("<h3>Services & Endpoints</h3>");
            sb.Append("<table><tr><th>Project</th><th>Config</th><th>Bindings</th><th>Behaviors</th><th>Endpoints</th></tr>");
            foreach (var s in inv.WcfServices)
            {
                var cfgDisplay = redacted
                    ? (string.IsNullOrEmpty(s.ConfigPath) ? "" : System.IO.Path.GetFileName(s.ConfigPath))
                    : (s.ConfigPath ?? "");
                var eps = string.Join("<br/>", s.Endpoints.Select(e => $"{Escape(e.Contract)} · {Escape(e.Binding)} · {Escape(e.Address)}"));
                sb.Append($"<tr><td>{Escape(s.ProjectName)}</td><td>{Escape(cfgDisplay)}</td><td>{Escape(string.Join(", ", s.Bindings))}</td><td>{Escape(string.Join(", ", s.Behaviors))}</td><td>{eps}</td></tr>");
            }
            sb.Append("</table>");
        }

        // ===== Findings =====
        sb.Append("<h2 id='findings'>Findings</h2>");
        sb.Append("<div class='small muted' style='margin-bottom: 8px;'>");
        sb.Append("Severity legend: <b>high</b> = migration blockers, <b>medium</b> = config/runtime concerns. ");
        sb.Append("<span style='background: #fef2f2; padding: 2px 6px; border-radius: 4px; border: 1px solid #fecaca;'>Highlighted rows</span> require rewrite and are excluded from effort estimate.");
        sb.Append("</div>");
        sb.Append("<table><tr><th>ID</th><th>Category</th><th>Project</th><th>File</th><th>Line</th><th>Severity</th><th>Status</th></tr>");
        foreach (var f in findings
            .OrderByDescending(f => SeverityPriority(f.Severity))
            .ThenBy(f => rewriteRequiredIds.Contains(f.Id) ? 0 : 1) // Rewrite items first within severity
            .ThenBy(f => f.Project)
            .ThenBy(f => f.Id)
            .ThenBy(f => f.Line))
        {
            var isRewriteRequired = rewriteRequiredIds.Contains(f.Id);
            var severityColor = f.Severity == "high" ? "#dc2626" : (f.Severity == "medium" ? "#d97706" : "#6b7280");
            var rowStyle = isRewriteRequired ? "background: #fef2f2;" : "";
            var statusBadge = isRewriteRequired 
                ? "<span style='background: #fee2e2; color: #991b1b; padding: 2px 6px; border-radius: 4px; font-size: 11px;'>Rewrite</span>"
                : "<span style='background: #dcfce7; color: #166534; padding: 2px 6px; border-radius: 4px; font-size: 11px;'>Migrate</span>";
            
            sb.Append($"<tr style='{rowStyle}'>");
            sb.Append($"<td><span class='chip'>{Escape(f.Id)}</span></td>");
            sb.Append($"<td>{Escape(f.Category)}</td>");
            sb.Append($"<td>{Escape(f.Project)}</td>");
            sb.Append($"<td>{Escape(f.File)}</td>");
            sb.Append($"<td class='count'>{f.Line}</td>");
            sb.Append($"<td style='color:{severityColor};font-weight:500;'>{Escape(f.Severity)}</td>");
            sb.Append($"<td>{statusBadge}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table>");

        // Transparency / scope disclaimer
        sb.Append(@"
<div style='margin-top: 32px; padding: 12px 16px; border-top: 1px solid #e5e7eb; color: #6b7280; font-size: 12px;'>
  <b>Scope:</b> This assessment covers API migration patterns. Not covered: third-party NuGet package compatibility, database schema changes, CI/CD pipeline migration, WebForms page rewrite estimation.
</div>");

        sb.Append("</body></html>");
        return sb.ToString();
    }

    // --- Volume Warning System ---

    private sealed class VolumeWarning
    {
        public required string RuleName { get; init; }
        public required int EffectiveCount { get; init; }
        public required string ScopeLabel { get; init; }
        public required string Message { get; init; }
    }

    /// <summary>
    /// Generate warnings for rules with unusually high volume that may indicate 
    /// underestimated complexity. Uses per-rule custom messages where available,
    /// with a generic fallback for any high-volume rule.
    /// </summary>
    private static List<VolumeWarning> GenerateVolumeWarnings(EffortSummary effort, List<Finding> findings)
    {
        var warnings = new List<VolumeWarning>();

        // Per-rule custom warnings: (ruleId, threshold, customMessage)
        // These capture domain knowledge about when high volume changes the nature of the work.
        var customWarnings = new Dictionary<string, (int threshold, string message)>(StringComparer.OrdinalIgnoreCase)
        {
            ["SYSTEM_DRAWING"] = (20,
                "High volume of System.Drawing usage suggests heavy image processing. " +
                "Estimate assumes straightforward API mapping (Image.FromFile, Bitmap, Save). " +
                "If this solution uses complex GDI+ rendering (Graphics, DrawString, GraphicsPath, " +
                "custom transforms), the migration to ImageSharp/SkiaSharp may require significantly " +
                "more effort as APIs do not map 1:1."),

            ["REMOTING_MARSHAL"] = (3,
                "MarshalByRefObject can indicate either .NET Remoting (network IPC) or AppDomain " +
                "isolation (plugin systems). The estimate assumes full remoting replacement (gRPC/HTTP). " +
                "If this codebase uses MarshalByRefObject for AppDomain module isolation, the actual " +
                "migration may be simpler — removing inheritance and AppDomain boundaries rather than " +
                "building new communication layers."),

            ["WCF_SERVICE_CONTRACT"] = (15,
                "Large number of WCF services detected. WCF migration dominates the overall estimate. " +
                "Consider a phased approach: migrate high-traffic services first, use CoreWCF as a bridge " +
                "for lower-priority services, and evaluate whether gRPC or REST is the right target per service."),

            ["HTTP_HANDLER"] = (15,
                "High handler count may indicate a request routing architecture built on handlers. " +
                "Consider whether these should become middleware, minimal API endpoints, or controller " +
                "actions — the right choice affects the migration approach for the entire set."),

            ["BINARY_FORMATTER"] = (5,
                "Multiple BinaryFormatter usages suggest serialized data may be persisted (files, databases, " +
                "caches). Beyond code changes, you may need a data migration strategy for existing serialized data."),

            ["CFG_CUSTOM_SECTION"] = (10,
                "Many custom ConfigurationSection/Element classes suggest a complex configuration architecture. " +
                "Consider a systematic migration to the Options pattern with a shared base approach rather " +
                "than converting each section individually."),

            ["OWIN_MIDDLEWARE"] = (5,
                "Multiple OWIN middleware registrations detected. Review the OWIN pipeline order carefully — " +
                "ASP.NET Core middleware ordering differs from OWIN, and incorrect order can cause auth/CORS failures."),
        };

        foreach (var kv in effort.ByRule.OrderByDescending(x => x.Value.TotalHours))
        {
            var ruleId = kv.Key;
            var breakdown = kv.Value;
            var ruleInfo = RuleMetadata.Get(ruleId);
            if (ruleInfo == null) continue;

            int effectiveCount = breakdown.EffectiveCount;
            bool triggered = false;
            string message;

            if (customWarnings.TryGetValue(ruleId, out var custom))
            {
                // Custom threshold + message for known high-impact rules
                if (effectiveCount >= custom.threshold)
                {
                    triggered = true;
                    message = custom.message;
                }
                else continue;
            }
            else
            {
                // Generic threshold: 30+ effective instances for any rule
                if (effectiveCount >= 30)
                {
                    triggered = true;
                    message = $"High volume detected ({effectiveCount} effective instances). " +
                              "Estimate uses diminishing returns modeling, but review whether the " +
                              "migration pattern is truly repetitive or if edge cases increase per-instance effort.";
                }
                else continue;
            }

            if (triggered)
            {
                var scopeLabel = ruleInfo.EffortScope switch
                {
                    EffortScope.File => "files",
                    EffortScope.Project => "projects",
                    EffortScope.Solution => "solution-wide",
                    _ => "instances"
                };

                warnings.Add(new VolumeWarning
                {
                    RuleName = ruleInfo.Name,
                    EffectiveCount = effectiveCount,
                    ScopeLabel = scopeLabel,
                    Message = message
                });
            }
        }

        return warnings;
    }

    // --- Tiny SVG helpers (pure string, no JS) ---

    private static string BarChartH(List<(string label, int value)> items, int width)
    {
        if (items.Count == 0) return "<div class='small muted'>No data</div>";
        var max = items.Max(i => i.value);
        var sb = new StringBuilder();
        sb.Append("<table>");
        foreach (var (label, val) in items)
        {
            var w = max > 0 ? (int)Math.Round(width * (double)val / max) : 0;
            sb.Append("<tr>");
            sb.Append($"<td style='width:180px'>{System.Net.WebUtility.HtmlEncode(label)}</td>");
            sb.Append($"<td class='count' style='width:60px'>{val}</td>");
            sb.Append($"<td><div class='barwrap'><div class='bar' style='width:{w}px'></div></div></td>");
            sb.Append("</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    private static string Donut(int a, int b, int r, string aLabel, string bLabel)
    {
        var total = Math.Max(1, a + b);
        var aPct = (double)a / total;
        var bPct = 1.0 - aPct;
        var c = r + 10;
        var svg = $@"
<svg width='{c * 2}' height='{c * 2}' viewBox='0 0 {c * 2} {c * 2}'>
  <circle cx='{c}' cy='{c}' r='{r}' fill='none' stroke='#93c5fd' stroke-width='20'
          stroke-dasharray='{aPct * 2 * Math.PI * r * 0.999:0.##} {2 * Math.PI * r:0.##}'
          transform='rotate(-90 {c} {c})'/>
  <circle cx='{c}' cy='{c}' r='{r}' fill='none' stroke='#e5e7eb' stroke-width='20'
          stroke-dasharray='{(1 - aPct) * 2 * Math.PI * r * 0.999:0.##} {2 * Math.PI * r:0.##}'
          transform='rotate({-90 + (aPct * 360)} {c} {c})'/>
</svg>
<div class='small muted'>{aLabel}: {a} · {bLabel}: {b}</div>";
        return svg;
    }

    private static string Escape(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
}
