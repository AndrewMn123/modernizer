namespace Modernizer.Core.Model;

/// <summary>
/// Represents a single detected migration issue in the codebase.
/// Effort estimation is now calculated at the aggregate level using EffortCalculator,
/// not per-instance, to account for diminishing returns (first instance takes longer,
/// subsequent instances leverage that work).
/// </summary>
public sealed class Finding
{
    /// <summary>Rule identifier (e.g., "WEB_HTTP_CONTEXT_CURRENT")</summary>
    public string Id { get; set; } = "";
    
    /// <summary>Project name where this finding was detected</summary>
    public string Project { get; set; } = "";
    
    /// <summary>File path (may be hashed/redacted for privacy)</summary>
    public string File { get; set; } = "";
    
    /// <summary>Line number in the source file</summary>
    public int Line { get; set; }
    
    /// <summary>Code snippet around the finding (optional, can be stripped)</summary>
    public string Snippet { get; set; } = "";
    
    /// <summary>Severity level: "info", "medium", or "high"</summary>
    public string Severity { get; set; } = "info";
    
    /// <summary>
    /// Legacy per-instance effort estimate. 
    /// Use EffortCalculator.CalculateTotalEffort() for accurate estimates
    /// that account for diminishing returns across multiple occurrences.
    /// </summary>
    [Obsolete("Use EffortCalculator for aggregate effort estimation with diminishing returns")]
    public int EffortHours { get; set; } = 1;
    
    /// <summary>Category for grouping (e.g., "ASP.NET", "WCF", "Data Access")</summary>
    public string Category { get; set; } = "";
    
    /// <summary>Brief guidance on how to migrate this pattern</summary>
    public string MigrationPath { get; set; } = "";
}
