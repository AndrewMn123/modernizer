using System.Text.RegularExpressions;

namespace Modernizer.Core.Load;

/// <summary>
/// Parses .sln files to detect project types, including Web Site Projects
/// which need special handling (folder-based scanning instead of .csproj).
/// </summary>
public static class SolutionParser
{
    /// <summary>
    /// Information about a Web Site Project that can be scanned via folder.
    /// </summary>
    public sealed class WebSiteProject
    {
        public required string Name { get; init; }
        public required string FolderPath { get; init; }
        public required string SlnRelativePath { get; init; }
    }

    /// <summary>
    /// Information about a project that cannot be scanned at all.
    /// </summary>
    public sealed class UnsupportedProject
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public required string Reason { get; init; }
        public required string ProjectTypeId { get; init; }
    }

    // Known project type GUIDs
    private const string WebSiteProjectGuid = "{E24C65DC-7377-472B-9ABA-BC803B73C61A}";
    private const string SolutionFolderGuid = "{2150E333-8FDC-42A3-9474-1A3956D46DE8}";

    /// <summary>
    /// Finds Web Site Projects in a solution that can be scanned via folder-based approach.
    /// </summary>
    public static List<WebSiteProject> FindWebSiteProjects(string slnPath)
    {
        var result = new List<WebSiteProject>();

        if (!File.Exists(slnPath))
            return result;

        var slnDir = Path.GetDirectoryName(Path.GetFullPath(slnPath)) ?? "";
        var lines = File.ReadAllLines(slnPath);
        
        // Track which projects are Web Site Projects and their properties
        var webSiteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectSections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        string? currentProjectName = null;
        bool inProjectSection = false;
        Dictionary<string, string>? currentProperties = null;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            // Detect project line
            if (trimmed.StartsWith("Project(", StringComparison.OrdinalIgnoreCase))
            {
                var parts = ParseProjectLine(trimmed);
                if (parts != null)
                {
                    var (typeGuid, name, projectPath) = parts.Value;
                    
                    // Check if this is a Web Site Project
                    if (typeGuid.Equals(WebSiteProjectGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        webSiteNames.Add(name);
                        currentProjectName = name;
                        projectSections[name] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        currentProjectName = null;
                    }
                }
                continue;
            }

            // Track WebsiteProperties section
            if (currentProjectName != null && trimmed.StartsWith("ProjectSection(WebsiteProperties)", StringComparison.OrdinalIgnoreCase))
            {
                inProjectSection = true;
                currentProperties = projectSections[currentProjectName];
                continue;
            }

            if (inProjectSection && trimmed.Equals("EndProjectSection", StringComparison.OrdinalIgnoreCase))
    {
                inProjectSection = false;
                currentProperties = null;
                continue;
            }

            // Parse properties within WebsiteProperties section
            if (inProjectSection && currentProperties != null)
            {
                var eqIndex = trimmed.IndexOf('=');
                if (eqIndex > 0)
                {
                    var key = trimmed[..eqIndex].Trim();
                    var value = trimmed[(eqIndex + 1)..].Trim().Trim('"');
                    currentProperties[key] = value;
                }
            }

            if (trimmed.Equals("EndProject", StringComparison.OrdinalIgnoreCase))
            {
                currentProjectName = null;
                inProjectSection = false;
                currentProperties = null;
            }
        }

        // Build WebSiteProject objects from parsed data
        foreach (var name in webSiteNames)
        {
            if (projectSections.TryGetValue(name, out var props))
            {
                // Try to get the relative path from SlnRelativePath or Debug.AspNetCompiler.PhysicalPath
                string? relativePath = null;
                
                if (props.TryGetValue("SlnRelativePath", out var slnRel))
                    relativePath = slnRel;
                else if (props.TryGetValue("Debug.AspNetCompiler.PhysicalPath", out var physPath))
                    relativePath = physPath;

                if (!string.IsNullOrEmpty(relativePath))
                {
                    // Clean up the path (remove trailing backslash)
                    relativePath = relativePath.TrimEnd('\\', '/');
                    
                    var fullPath = Path.GetFullPath(Path.Combine(slnDir, relativePath));
                    
                    if (Directory.Exists(fullPath))
                    {
                        result.Add(new WebSiteProject
                        {
                            Name = name,
                            FolderPath = fullPath,
                            SlnRelativePath = relativePath
                        });
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Scans a .sln file and returns a list of projects that cannot be processed at all.
    /// </summary>
    public static List<UnsupportedProject> FindUnsupportedProjects(string slnPath)
    {
        var result = new List<UnsupportedProject>();

        if (!File.Exists(slnPath))
            return result;

        var slnDir = Path.GetDirectoryName(Path.GetFullPath(slnPath)) ?? "";
        var lines = File.ReadAllLines(slnPath);

        // Get Web Site Projects that we CAN handle (to exclude them from unsupported)
        var webSiteProjects = FindWebSiteProjects(slnPath);
        var handledWebSites = new HashSet<string>(webSiteProjects.Select(w => w.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines)
        {
            if (!line.TrimStart().StartsWith("Project(", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = ParseProjectLine(line);
            if (parts == null)
                continue;

            var (typeGuid, name, projectPath) = parts.Value;

            // Skip solution folders
            if (typeGuid.Equals(SolutionFolderGuid, StringComparison.OrdinalIgnoreCase))
                continue;

            // Skip Web Site Projects we can handle
            if (typeGuid.Equals(WebSiteProjectGuid, StringComparison.OrdinalIgnoreCase))
            {
                // Only mark as unsupported if we couldn't find the folder
                if (!handledWebSites.Contains(name))
            {
                result.Add(new UnsupportedProject
                {
                    Name = name,
                    Path = projectPath,
                        Reason = "Web Site Project folder not found. Check that the project folder exists.",
                    ProjectTypeId = typeGuid
                });
                }
                continue;
            }

            // Check for HTTP/HTTPS paths (unusual case)
            if (projectPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                projectPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new UnsupportedProject
                {
                    Name = name,
                    Path = projectPath,
                    Reason = "Project uses HTTP/HTTPS path which cannot be analyzed locally.",
                    ProjectTypeId = typeGuid
                });
                continue;
            }

            // Check if regular project file exists
            if (Path.HasExtension(projectPath))
            {
                var fullPath = Path.IsPathRooted(projectPath) 
                    ? projectPath 
                    : Path.GetFullPath(Path.Combine(slnDir, projectPath));

                if (!File.Exists(fullPath))
                {
                    result.Add(new UnsupportedProject
                    {
                        Name = name,
                        Path = projectPath,
                        Reason = $"Project file not found: {fullPath}",
                        ProjectTypeId = typeGuid
                    });
                }
            }
        }

        return result;
    }

    private static (string typeGuid, string name, string path)? ParseProjectLine(string line)
    {
        try
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("Project(", StringComparison.OrdinalIgnoreCase))
                return null;

            // Extract type GUID
            var typeStart = trimmed.IndexOf('"') + 1;
            var typeEnd = trimmed.IndexOf('"', typeStart);
            if (typeStart <= 0 || typeEnd <= typeStart)
                return null;
            var typeGuid = trimmed[typeStart..typeEnd];

            // Find the = sign and parse the rest
            var eqIndex = trimmed.IndexOf('=', typeEnd);
            if (eqIndex < 0)
                return null;

            var rest = trimmed[(eqIndex + 1)..].Trim();

            // Parse "Name", "Path", "{GUID}"
            var parts = new List<string>();
            var inQuote = false;
            var current = new System.Text.StringBuilder();

            foreach (var c in rest)
            {
                if (c == '"')
                {
                    if (inQuote)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    inQuote = !inQuote;
                }
                else if (inQuote)
                {
                    current.Append(c);
                }
            }

            if (parts.Count >= 2)
            {
                return (typeGuid, parts[0], parts[1]);
            }
        }
        catch
        {
            // Parsing failed, skip this line
        }

        return null;
    }
}
