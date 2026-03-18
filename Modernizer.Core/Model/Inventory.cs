namespace Modernizer.Core.Model;

public sealed class Inventory
{
    public string SolutionPath { get; set; } = "";
    public List<ProjectInfo> Projects { get; set; } = new();
    public List<WcfService> WcfServices { get; set; } = new();
    
    /// <summary>
    /// Projects that were found in the solution but could not be scanned
    /// (e.g., Web Site Projects, missing project files).
    /// </summary>
    public List<SkippedProject> SkippedProjects { get; set; } = new();
}

/// <summary>
/// A project that was skipped during scanning.
/// </summary>
public sealed class SkippedProject
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class ProjectInfo
{
    public string Name { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string? TargetFrameworkMoniker { get; set; } // keep for display (primary TFM)
    public List<string> TargetFrameworks { get; set; } = new(); // NEW
    public bool IsWeb { get; set; }
    public bool ReferencesSystemWeb { get; set; }
    public bool UseWpf { get; set; }           // NEW
    public bool UseWinForms { get; set; }      // NEW
    public bool IsTest { get; set; }           // NEW
    public int SourceFileCount { get; set; }
    public string PackageStyle { get; set; } = "Unknown"; // packages.config | PackageReference | None
}


public sealed class WcfService
{
    public string ProjectName { get; set; } = "";
    public string? ConfigPath { get; set; }
    public List<WcfEndpoint> Endpoints { get; set; } = new();
    public List<string> Bindings { get; set; } = new();
    public List<string> Behaviors { get; set; } = new();
}

public sealed class WcfEndpoint
{
    public string Contract { get; set; } = "";
    public string Address { get; set; } = "";
    public string Binding { get; set; } = "";
}
