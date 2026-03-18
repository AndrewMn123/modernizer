using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis;

namespace Modernizer.Core.Util;

/// <summary>
/// Container for the expanded type sets used by detectors.
/// Thread-safe after construction (all sets are read-only during scanning).
/// </summary>
public sealed class InheritanceSets
{
    public HashSet<string> MvcControllerTypes { get; }
    public HashSet<string> ApiControllerTypes { get; }
    public HashSet<string> FilterAttributeTypes { get; }
    public HashSet<string> Ef6DbContextTypes { get; }
    public HashSet<string> Ef6EntityConfigTypes { get; }
    public HashSet<string> NhibernateClassMapTypes { get; }

    /// <summary>
    /// Classes that structurally match NHibernate repository patterns (ISession field/ctor,
    /// ISessionFactory consumer, NHibernate query API calls) plus their transitive subclasses.
    /// Set after construction via <see cref="InheritanceResolver.FindNhibernateRepositorySeeds"/>.
    /// </summary>
    public HashSet<string> NhibernateRepositoryTypes { get; set; } = new(StringComparer.Ordinal);

    public InheritanceSets(Dictionary<string, string> classMap)
    {
        MvcControllerTypes      = InheritanceResolver.Expand(classMap, ["Controller"]);
        ApiControllerTypes      = InheritanceResolver.Expand(classMap, ["ApiController"]);
        FilterAttributeTypes    = InheritanceResolver.Expand(classMap,
            ["ActionFilterAttribute", "AuthorizeAttribute", "HandleErrorAttribute"]);
        Ef6DbContextTypes       = InheritanceResolver.Expand(classMap, ["DbContext"]);
        Ef6EntityConfigTypes    = InheritanceResolver.Expand(classMap,
            ["EntityTypeConfiguration", "ComplexTypeConfiguration"]);
        NhibernateClassMapTypes = InheritanceResolver.Expand(classMap, ["ClassMap"]);
    }
}

/// <summary>
/// Two-pass pre-scan that discovers indirect inheritance chains and expands
/// known-type sets so existing detectors catch classes like BaseController : Controller.
/// </summary>
public static class InheritanceResolver
{
    /// <summary>
    /// Iterates all TypeDeclarationSyntax nodes across all roots and builds
    /// a className → baseSimpleName map (first non-interface base type).
    /// </summary>
    public static Dictionary<string, string> BuildClassMap(IEnumerable<SyntaxNode> roots)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var root in roots)
        {
            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var baseList = typeDecl.BaseList;
                if (baseList == null) continue;

                var className = typeDecl.Identifier.ValueText;

                foreach (var bt in baseList.Types)
                {
                    var baseTypeName = bt.Type.ToString();

                    // Skip interfaces (I + uppercase letter)
                    if (baseTypeName.Length > 1 && baseTypeName[0] == 'I' && char.IsUpper(baseTypeName[1]))
                        continue;

                    // Take the first non-interface base type
                    map[className] = SimpleName(baseTypeName);
                    break;
                }
            }
        }

        return map;
    }

    /// <summary>
    /// Starting from seed types, iterates the class map to find all classes that
    /// transitively inherit from any seed type. Repeats until fixed point.
    /// </summary>
    public static HashSet<string> Expand(Dictionary<string, string> classMap, IEnumerable<string> seedTypes)
    {
        var expanded = new HashSet<string>(seedTypes, StringComparer.Ordinal);

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (className, baseName) in classMap)
            {
                if (expanded.Contains(baseName) && expanded.Add(className))
                    changed = true;
            }
        }

        return expanded;
    }

    /// <summary>
    /// NHibernate query/persistence API method names used to identify repository classes.
    /// </summary>
    private static readonly HashSet<string> NHibernateQueryMethods = new(StringComparer.Ordinal)
    {
        "Query", "Get", "QueryOver", "CreateCriteria", "CreateQuery", "CreateSQLQuery",
        "Save", "Update", "Delete", "Merge"
    };

    /// <summary>
    /// Scans all roots to find class names that structurally match NHibernate repository patterns.
    /// Returns seed class names (not yet expanded via inheritance).
    /// Factory classes (BuildSessionFactory / Fluently.Configure / new Configuration) are excluded.
    /// </summary>
    public static HashSet<string> FindNhibernateRepositorySeeds(IEnumerable<SyntaxNode> roots)
    {
        var seeds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in roots)
        {
            bool hasNHibUsing = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Any(u => u.Name?.ToString().StartsWith("NHibernate", StringComparison.Ordinal) == true);
            if (!hasNHibUsing) continue;

            foreach (var classDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                // Skip factory classes
                if (IsNhibernateFactory(classDecl)) continue;

                if (HasNhibRepositorySignals(classDecl))
                    seeds.Add(classDecl.Identifier.ValueText);
            }
        }

        return seeds;
    }

    /// <summary>
    /// Returns true if the class contains factory configuration signals:
    /// BuildSessionFactory(), Fluently.Configure(), or new [NHibernate.Cfg.]Configuration().
    /// </summary>
    public static bool IsNhibernateFactory(TypeDeclarationSyntax classDecl)
    {
        foreach (var invoc in classDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invoc.Expression is MemberAccessExpressionSyntax call)
            {
                var name = call.Name.Identifier.ValueText;
                if (name == "BuildSessionFactory")
                    return true;
                if (name == "Configure" && call.Expression.ToString() == "Fluently")
                    return true;
            }
        }

        foreach (var objCreation in classDecl.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            var typeName = objCreation.Type.ToString();
            if (typeName == "NHibernate.Cfg.Configuration" || typeName == "Configuration")
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the class has structural NHibernate repository signals:
    /// ISession/IStatelessSession as field/property/ctor param, ISessionFactory as field/ctor param
    /// (consumer, not configurator), or NHibernate query API calls.
    /// </summary>
    public static bool HasNhibRepositorySignals(TypeDeclarationSyntax classDecl)
    {
        // Signal 1: ISession / IStatelessSession as field, property, or ctor parameter
        foreach (var member in classDecl.Members)
        {
            string? typeName = member switch
            {
                FieldDeclarationSyntax f => f.Declaration.Type.ToString(),
                PropertyDeclarationSyntax prop => prop.Type.ToString(),
                _ => null
            };
            if (typeName is "ISession" or "IStatelessSession")
                return true;
        }
        foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
        {
            foreach (var param in ctor.ParameterList.Parameters)
            {
                var paramType = param.Type?.ToString();
                if (paramType is "ISession" or "IStatelessSession")
                    return true;
            }
        }

        // Signal 2: ISessionFactory as ctor param or field (consumer, not configurator)
        foreach (var member in classDecl.Members)
        {
            if (member is FieldDeclarationSyntax f)
            {
                var ft = f.Declaration.Type.ToString();
                if (ft == "ISessionFactory" || ft.EndsWith(".ISessionFactory", StringComparison.Ordinal))
                    return true;
            }
        }
        foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
        {
            foreach (var param in ctor.ParameterList.Parameters)
            {
                var paramType = param.Type?.ToString();
                if (paramType != null && (paramType == "ISessionFactory"
                    || paramType.EndsWith(".ISessionFactory", StringComparison.Ordinal)))
                    return true;
            }
        }

        // Signal 3: NHibernate query API calls
        foreach (var invoc in classDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invoc.Expression is MemberAccessExpressionSyntax ma)
            {
                var methodName = ma.Name.Identifier.ValueText;
                if (NHibernateQueryMethods.Contains(methodName))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Strips generic parameters and namespace qualification from a type name.
    /// "EntityTypeConfiguration&lt;Order&gt;" → "EntityTypeConfiguration"
    /// "System.Web.Mvc.Controller" → "Controller"
    /// </summary>
    public static string SimpleName(string typeName)
    {
        // Strip generic parameters
        var angleIdx = typeName.IndexOf('<');
        if (angleIdx >= 0)
            typeName = typeName.Substring(0, angleIdx);

        // Strip namespace qualification
        var dotIdx = typeName.LastIndexOf('.');
        if (dotIdx >= 0)
            typeName = typeName.Substring(dotIdx + 1);

        return typeName;
    }
}
