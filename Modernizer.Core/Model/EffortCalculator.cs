namespace Modernizer.Core.Model;

/// <summary>
/// Detailed breakdown of effort calculation for a single rule.
/// </summary>
public sealed class RuleEffortBreakdown
{
    /// <summary>Rule ID (e.g., "WEB_HTTP_CONTEXT_CURRENT")</summary>
    public required string RuleId { get; init; }
    
    /// <summary>Total raw occurrences found</summary>
    public required int Occurrences { get; init; }
    
    /// <summary>Effective count after applying scope (file/project/solution deduplication)</summary>
    public required int EffectiveCount { get; init; }
    
    /// <summary>Total calculated hours for this rule</summary>
    public required decimal TotalHours { get; init; }
    
    /// <summary>Hours attributed to the first instance (learning + setup)</summary>
    public required decimal FirstInstanceHours { get; init; }
    
    /// <summary>Hours attributed to incremental instances</summary>
    public required decimal IncrementalHours { get; init; }
    
    /// <summary>Breakdown by tier for transparency</summary>
    public required TierBreakdown Tiers { get; init; }
}

/// <summary>
/// Breakdown of hours by tier (for reporting transparency).
/// </summary>
public sealed class TierBreakdown
{
    /// <summary>Tier 1: instances 2-5 at full incremental rate</summary>
    public decimal Tier1Hours { get; init; }
    
    /// <summary>Count of instances in Tier 1</summary>
    public int Tier1Count { get; init; }
    
    /// <summary>Tier 2: instances 6-20 at reduced rate</summary>
    public decimal Tier2Hours { get; init; }
    
    /// <summary>Count of instances in Tier 2</summary>
    public int Tier2Count { get; init; }
    
    /// <summary>Tier 3: instances 21+ at minimal rate</summary>
    public decimal Tier3Hours { get; init; }
    
    /// <summary>Count of instances in Tier 3</summary>
    public int Tier3Count { get; init; }
}

/// <summary>
/// Summary of effort calculation across all rules.
/// Uses a layered model:
/// - Layer 1: Pure transformation cost (rule-level)
/// - Layer 2: Solution-level friction multiplier
/// - Layer 3: Risk bands (base, expected, high-risk)
/// </summary>
public sealed class EffortSummary
{
    /// <summary>Base transformation hours (pure rule-level cost, no friction)</summary>
    public required decimal BaseHours { get; init; }
    
    /// <summary>Expected hours with normal friction (BaseHours × 1.5)</summary>
    public required decimal ExpectedHours { get; init; }
    
    /// <summary>High-risk hours for complex/brittle systems (BaseHours × 2.0)</summary>
    public required decimal HighRiskHours { get; init; }
    
    /// <summary>Lower bound of expected estimate range (ExpectedHours × 0.90)</summary>
    public required decimal LowEstimate { get; init; }
    
    /// <summary>Upper bound of expected estimate range (ExpectedHours × 1.10)</summary>
    public required decimal HighEstimate { get; init; }
    
    /// <summary>Breakdown by individual rule (only rules included in effort calculation)</summary>
    public required Dictionary<string, RuleEffortBreakdown> ByRule { get; init; }
    
    /// <summary>Breakdown by category (only categories with effort)</summary>
    public required Dictionary<string, decimal> ByCategory { get; init; }
    
    /// <summary>
    /// Findings for rules that require a complete rewrite (Web Forms, etc.).
    /// These are excluded from effort calculations but tracked for reporting.
    /// Key: RuleId, Value: breakdown with occurrence counts (TotalHours = 0)
    /// </summary>
    public required Dictionary<string, RuleEffortBreakdown> RewriteRequiredRules { get; init; }
    
    /// <summary>Total count of findings that require rewrite (excluded from effort)</summary>
    public int RewriteRequiredCount => RewriteRequiredRules.Values.Sum(b => b.Occurrences);
    
    /// <summary>Per-project baseline overhead (csproj conversion, NuGet, Program.cs, DI, build, smoke test)</summary>
    public required decimal ProjectBaselineHours { get; init; }
    
    /// <summary>Number of projects that have migratable findings (and thus need project-level setup)</summary>
    public required int ProjectsWithMigratableFindings { get; init; }
    
    // Legacy property for backward compatibility
    [Obsolete("Use ExpectedHours for the recommended estimate")]
    public decimal TotalHours => ExpectedHours;
}

/// <summary>
/// Calculates migration effort using a diminishing returns model.
/// 
/// Model: First instance takes longer (learning + setup), subsequent instances are faster.
/// 
/// Total = FirstInstanceHours + Tiered(IncrementalHours × remaining)
/// 
/// Tiers:
/// - Tier 1 (instances 2-5): Full incremental rate
/// - Tier 2 (instances 6-20): Reduced rate based on complexity
/// - Tier 3 (instances 21+): Minimal marginal cost
/// </summary>
public static class EffortCalculator
{
    /// <summary>
    /// Calculate effort for a single rule given occurrence counts.
    /// </summary>
    /// <param name="ruleId">The rule ID</param>
    /// <param name="occurrences">Total raw occurrences</param>
    /// <param name="uniqueFiles">Number of unique files containing this rule</param>
    /// <param name="uniqueProjects">Number of unique projects containing this rule</param>
    /// <returns>Detailed breakdown of effort for this rule</returns>
    public static RuleEffortBreakdown CalculateRuleEffort(
        string ruleId,
        int occurrences,
        int uniqueFiles,
        int uniqueProjects)
    {
        var rule = RuleMetadata.Get(ruleId);
        
        // Use defaults if rule not found
        decimal firstHours = rule?.FirstInstanceHours ?? 1m;
        decimal incrHours = rule?.IncrementalHours ?? 0.5m;
        var complexity = rule?.Complexity ?? RuleComplexity.Moderate;
        var scope = rule?.EffortScope ?? EffortScope.Instance;
        
        // Determine effective count based on scope
        int effectiveCount = scope switch
        {
            EffortScope.File => uniqueFiles,
            EffortScope.Project => uniqueProjects,
            EffortScope.Solution => 1,
            _ => occurrences
        };
        
        // Handle edge cases
        if (effectiveCount == 0)
        {
            return new RuleEffortBreakdown
            {
                RuleId = ruleId,
                Occurrences = occurrences,
                EffectiveCount = 0,
                TotalHours = 0m,
                FirstInstanceHours = 0m,
                IncrementalHours = 0m,
                Tiers = new TierBreakdown()
            };
        }
        
        if (effectiveCount == 1)
        {
            return new RuleEffortBreakdown
            {
                RuleId = ruleId,
                Occurrences = occurrences,
                EffectiveCount = 1,
                TotalHours = firstHours,
                FirstInstanceHours = firstHours,
                IncrementalHours = 0m,
                Tiers = new TierBreakdown()
            };
        }
        
        // Calculate tiered incremental effort
        int remaining = effectiveCount - 1;
        
        // Tier 1: instances 2-5 (full incremental rate)
        int tier1Count = Math.Min(remaining, 4);
        decimal tier1Hours = tier1Count * incrHours;
        remaining -= tier1Count;
        
        // Tier 2: instances 6-20 (reduced rate based on complexity)
        decimal tier2Factor = GetTier2Factor(complexity);
        int tier2Count = Math.Min(remaining, 15);
        decimal tier2Hours = tier2Count * incrHours * tier2Factor;
        remaining -= tier2Count;
        
        // Tier 3: instances 21+ (minimal marginal cost)
        decimal tier3Factor = GetTier3Factor(complexity);
        int tier3Count = remaining;
        decimal tier3Hours = tier3Count * incrHours * tier3Factor;
        
        decimal totalIncremental = tier1Hours + tier2Hours + tier3Hours;
        decimal totalHours = firstHours + totalIncremental;
        
        return new RuleEffortBreakdown
        {
            RuleId = ruleId,
            Occurrences = occurrences,
            EffectiveCount = effectiveCount,
            TotalHours = totalHours,
            FirstInstanceHours = firstHours,
            IncrementalHours = totalIncremental,
            Tiers = new TierBreakdown
            {
                Tier1Hours = tier1Hours,
                Tier1Count = tier1Count,
                Tier2Hours = tier2Hours,
                Tier2Count = tier2Count,
                Tier3Hours = tier3Hours,
                Tier3Count = tier3Count
            }
        };
    }
    
    /// <summary>
    /// Calculate total effort for all findings.
    /// </summary>
    /// <param name="findings">List of all findings</param>
    /// <returns>Complete effort summary with breakdowns</returns>
    public static EffortSummary CalculateTotalEffort(IEnumerable<Finding> findings)
    {
        var findingsList = findings.ToList();
        var byRule = new Dictionary<string, RuleEffortBreakdown>(StringComparer.OrdinalIgnoreCase);
        var byCategory = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var rewriteRequiredRules = new Dictionary<string, RuleEffortBreakdown>(StringComparer.OrdinalIgnoreCase);
        
        // Count ServiceContracts for OperationContract capping
        int serviceContractCount = findingsList.Count(f => 
            f.Id.Equals("WCF_SERVICE_CONTRACT", StringComparison.OrdinalIgnoreCase));
        
        // Build set of files already covered by specific System.Web rules.
        // SYSTEM_WEB_USING fires on "using System.Web;" but many files already have
        // more specific findings (HttpContext.Current, Session, etc.) that capture the real work.
        // We only count SYSTEM_WEB_USING effort for files with no other System.Web-specific coverage.
        var specificSystemWebRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WEB_HTTP_CONTEXT_CURRENT", "WEB_SERVER_MAPPATH", "WEB_SESSION_USAGE",
            "WEB_RUNTIME_CACHE", "WEB_FILE_UPLOAD", "WEB_FORMS_AUTH", "WEB_MEMBERSHIP",
            "WEB_HTTP_UTILITY", "WEB_HTTP_COOKIE", "WEB_HTTP_EXCEPTION", "WEB_HOSTING_ENVIRONMENT",
            "HTTP_HANDLER", "HTTP_MODULE", "GLOBAL_ASAX",
            "MVC_CONTROLLER", "MVC_ACTIONRESULT", "MVC_HTML_ACTION", "MVC_CHILD_ACTION",
            "MVC_FILTER_ATTRIBUTE", "MVC_ANTIFORGERY", "MVC_OUTPUT_CACHE",
            "WEBAPI_CONTROLLER", "WEBAPI_IHTTPACTIONRESULT", "WEBAPI_FROMURI_FROMBODY",
            "WEBAPI_ROUTEPREFIX", "WEBAPI_HTTPREQUESTMESSAGE", "WEBAPI_HTTPRESPONSEMESSAGE",
            "OWIN_MIDDLEWARE",
            // WebForms rules: skipped at multiple levels (PathFilters.IsWebFormsCodeBehind for .aspx.cs,
            // early bail-out in Detectors for classes inheriting from Page/UserControl/etc.),
            // but keeping these in the exclusion set for defense-in-depth
            "WEBFORMS_VIEWSTATE", "WEBFORMS_CODEBEHIND", "WEBFORMS_PAGE_BASE",
            "WEBFORMS_USERCONTROL", "WEBFORMS_WEBCONTROL", "WEBFORMS_MASTERPAGE",
            "WEBFORMS_UPDATEPANEL", "WEBFORMS_ASPX_FILE", "WEBFORMS_ASCX_FILE",
            "WEBFORMS_MASTER_FILE"
        };
        
        var filesCoveredBySpecificRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in findingsList)
        {
            if (specificSystemWebRules.Contains(f.Id))
                filesCoveredBySpecificRules.Add($"{f.Project}|{f.File}");
        }
        
        // Group findings by rule
        var grouped = findingsList.GroupBy(f => f.Id);
        
        foreach (var group in grouped)
        {
            var ruleId = group.Key;
            var ruleFindings = group.ToList();
            var ruleInfo = RuleMetadata.Get(ruleId);
            
            // For SYSTEM_WEB_USING, exclude files already covered by specific System.Web rules
            // to avoid double-counting. Only charge effort for files with no other coverage.
            int systemWebTotalOccurrences = 0;
            if (ruleId.Equals("SYSTEM_WEB_USING", StringComparison.OrdinalIgnoreCase))
            {
                systemWebTotalOccurrences = ruleFindings.Count;
                ruleFindings = ruleFindings
                    .Where(f => !filesCoveredBySpecificRules.Contains($"{f.Project}|{f.File}"))
                    .ToList();
                
                if (ruleFindings.Count == 0)
                {
                    // All files covered by specific rules — record with zero effort for visibility
                    byRule[ruleId] = new RuleEffortBreakdown
                    {
                        RuleId = ruleId,
                        Occurrences = systemWebTotalOccurrences,
                        EffectiveCount = 0,
                        TotalHours = 0m,
                        FirstInstanceHours = 0m,
                        IncrementalHours = 0m,
                        Tiers = new TierBreakdown()
                    };
                    var cat = ruleInfo?.Category ?? "ASP.NET";
                    if (!byCategory.ContainsKey(cat))
                        byCategory[cat] = 0m;
                    continue;
                }
            }
            
            int occurrences = systemWebTotalOccurrences > 0 
                ? systemWebTotalOccurrences  // Show total scope for SYSTEM_WEB_USING
                : ruleFindings.Count;
            int uniqueFiles = ruleFindings
                .Select(f => $"{f.Project}|{f.File}")
                .Distinct()
                .Count();
            int uniqueProjects = ruleFindings
                .Select(f => f.Project)
                .Distinct()
                .Count();
            
            // Check if this rule requires a rewrite (excluded from effort calculation)
            if (ruleInfo?.RequiresRewrite == true)
            {
                // Track in separate dictionary with zero hours but full occurrence count
                rewriteRequiredRules[ruleId] = new RuleEffortBreakdown
                {
                    RuleId = ruleId,
                    Occurrences = occurrences,
                    EffectiveCount = occurrences, // Show full count for visibility
                    TotalHours = 0m,
                    FirstInstanceHours = 0m,
                    IncrementalHours = 0m,
                    Tiers = new TierBreakdown()
                };
                continue; // Skip adding to effort calculation
            }
            
            RuleEffortBreakdown breakdown;
            
            // Special handling for WCF_OPERATION_CONTRACT - cap effort at service level
            if (ruleId.Equals("WCF_OPERATION_CONTRACT", StringComparison.OrdinalIgnoreCase))
            {
                breakdown = CalculateOperationContractEffort(occurrences, serviceContractCount);
            }
            else
            {
                breakdown = CalculateRuleEffort(ruleId, occurrences, uniqueFiles, uniqueProjects);
            }
            
            byRule[ruleId] = breakdown;
            
            // Aggregate by category
            var category = ruleFindings.First().Category;
            if (!byCategory.ContainsKey(category))
                byCategory[category] = 0m;
            byCategory[category] += breakdown.TotalHours;
        }
        
        decimal ruleBaseHours = byRule.Values.Sum(b => b.TotalHours);
        
        // Per-project baseline overhead:
        // Each project with migratable findings needs fixed setup work regardless of finding count:
        // - Convert .csproj to SDK-style (~0.5h)
        // - Update NuGet packages (~0.5h)
        // - Create/update Program.cs, Startup.cs, DI registration (~1h)
        // - Build + fix compilation errors (~0.5h)
        // - Basic smoke test (~0.5h)
        // Total: ~3h per project
        //
        // Only count projects that have at least one migratable finding (not rewrite-only projects).
        const decimal perProjectBaselineHours = 3m;
        
        var rewriteRuleIds = new HashSet<string>(rewriteRequiredRules.Keys, StringComparer.OrdinalIgnoreCase);
        int projectsWithMigratableFindings = findingsList
            .Where(f => !rewriteRuleIds.Contains(f.Id))
            .Select(f => f.Project)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        
        decimal projectBaselineHours = projectsWithMigratableFindings * perProjectBaselineHours;
        decimal baseHours = ruleBaseHours + projectBaselineHours;
        
        // Add project baseline to "Project Setup" category
        if (projectBaselineHours > 0)
        {
            byCategory["Project Setup"] = projectBaselineHours;
        }
        
        // Layer 2: Solution-Level Friction Multiplier
        // This accounts for: investigation, edge cases, build failures, partial migrations,
        // cross-project coupling, regression testing, debugging surprises
        // 
        // Typical ranges:
        // - 1.2×: clean solution, good tests, few surprises
        // - 1.5×: normal enterprise legacy (default)
        // - 2.0×: brittle system, poor tests, tribal knowledge
        // - 2.5×+: abandoned, undocumented, production landmines
        
        const decimal normalFrictionMultiplier = 1.5m;   // Expected case
        const decimal highRiskMultiplier = 2.0m;         // High-risk case
        
        decimal expectedHours = baseHours * normalFrictionMultiplier;
        decimal highRiskHours = baseHours * highRiskMultiplier;
        
        // Layer 3: Estimate range (±10% around expected)
        decimal lowEstimate = expectedHours * 0.90m;
        decimal highEstimate = expectedHours * 1.10m;
        
        return new EffortSummary
        {
            BaseHours = baseHours,
            ExpectedHours = expectedHours,
            HighRiskHours = highRiskHours,
            LowEstimate = lowEstimate,
            HighEstimate = highEstimate,
            ByRule = byRule,
            ByCategory = byCategory,
            RewriteRequiredRules = rewriteRequiredRules,
            ProjectBaselineHours = projectBaselineHours,
            ProjectsWithMigratableFindings = projectsWithMigratableFindings
        };
    }
    
    /// <summary>
    /// Special calculation for WCF OperationContract - effort is amortized at the service level.
    /// Operations are children of ServiceContracts, not independent entities.
    /// </summary>
    /// <param name="operationCount">Total number of OperationContract findings</param>
    /// <param name="serviceCount">Number of ServiceContract findings (parent containers)</param>
    private static RuleEffortBreakdown CalculateOperationContractEffort(int operationCount, int serviceCount)
    {
        // If no services found, use a minimal default (operations without services is unusual)
        int effectiveServices = Math.Max(serviceCount, 1);
        
        // First operation: learn DataContract→DTO mapping, OneWay/FaultContract patterns, first end-to-end verification
        const decimal firstInstanceHours = 1m;
        
        // Per-operation incremental cost (DTO mapping + endpoint + compile/test loop)
        const decimal perOperationHours = 0.25m;
        
        // Cap per service (after ~32 operations per service, additional ops don't add linear cost)
        // This reflects that complex services have shared infrastructure that amortizes
        const decimal maxHoursPerService = 8m;
        
        // Calculate incremental hours (all operations after the first)
        int incrementalOps = Math.Max(operationCount - 1, 0);
        decimal uncappedIncrementalHours = incrementalOps * perOperationHours;
        
        // Calculate capped incremental hours (max hours per service × number of services)
        decimal cappedIncrementalHours = Math.Min(uncappedIncrementalHours, effectiveServices * maxHoursPerService);
        
        decimal totalHours = (operationCount > 0 ? firstInstanceHours : 0m) + cappedIncrementalHours;
        
        return new RuleEffortBreakdown
        {
            RuleId = "WCF_OPERATION_CONTRACT",
            Occurrences = operationCount,
            EffectiveCount = effectiveServices, // Show service count as effective unit
            TotalHours = totalHours,
            FirstInstanceHours = operationCount > 0 ? firstInstanceHours : 0m,
            IncrementalHours = cappedIncrementalHours,
            Tiers = new TierBreakdown
            {
                Tier1Hours = cappedIncrementalHours,
                Tier1Count = incrementalOps,
                Tier2Hours = 0m,
                Tier2Count = 0,
                Tier3Hours = 0m,
                Tier3Count = 0
            }
        };
    }
    
    /// <summary>
    /// Get tier 2 reduction factor based on complexity.
    /// Tier 2 covers instances 6-20.
    /// </summary>
    private static decimal GetTier2Factor(RuleComplexity complexity) => complexity switch
    {
        RuleComplexity.Simple => 0.5m,    // Simple patterns speed up quickly
        RuleComplexity.Moderate => 0.65m, // Moderate patterns have some overhead
        RuleComplexity.Complex => 0.8m,   // Complex patterns remain challenging
        _ => 0.65m
    };
    
    /// <summary>
    /// Get tier 3 reduction factor based on complexity.
    /// Tier 3 covers instances 21+.
    /// </summary>
    private static decimal GetTier3Factor(RuleComplexity complexity) => complexity switch
    {
        RuleComplexity.Simple => 0.25m,   // Near-trivial at high volumes
        RuleComplexity.Moderate => 0.4m,  // Still some per-instance work
        RuleComplexity.Complex => 0.6m,   // Each instance still requires attention
        _ => 0.4m
    };
    
    /// <summary>
    /// Format hours for display (e.g., "12.5" or "~120").
    /// </summary>
    public static string FormatHours(decimal hours)
    {
        if (hours < 10)
            return hours.ToString("0.#");
        if (hours < 100)
            return Math.Round(hours).ToString("0");
        return "~" + Math.Round(hours / 10) * 10;
    }
    
    /// <summary>
    /// Format hours as a range for display (e.g., "100 - 150 hrs").
    /// </summary>
    public static string FormatRange(decimal low, decimal high)
    {
        return $"{FormatHours(low)} - {FormatHours(high)} hrs";
    }
}
