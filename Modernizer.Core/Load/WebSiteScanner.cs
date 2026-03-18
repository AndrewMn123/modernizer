using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Modernizer.Core.Detect;
using Modernizer.Core.Model;
using Modernizer.Core.Util;

namespace Modernizer.Core.Load;

/// <summary>
/// Scans Web Site Project folders directly by parsing .cs files without MSBuild.
/// This handles legacy Web Site Projects that don't have .csproj files.
/// </summary>
public static class WebSiteScanner
{
    /// <summary>
    /// Scans a Web Site Project folder and returns findings.
    /// Also adds project info to the inventory.
    /// </summary>
    public static async Task<List<Finding>> ScanAsync(
        SolutionParser.WebSiteProject webSite,
        Inventory inv,
        DetectorOptions opt,
        CancellationToken ct = default)
    {
        var findings = new List<Finding>();
        
        Logger.Info($"[WebSiteScanner] Scanning Web Site Project: {webSite.Name} at {webSite.FolderPath}");

        // Find all .cs files in the folder (recursively), excluding Web Forms code-behind
        // (these require complete rewrite, tracked by WEBFORMS_CODEBEHIND from WebConfigScanner)
        var csFiles = Directory.EnumerateFiles(webSite.FolderPath, "*.cs", SearchOption.AllDirectories)
            .Where(f => !PathFilters.IsGeneratedOrBuildArtifact(f)
                     && !PathFilters.IsWebFormsCodeBehind(f))
            .ToList();

        var webFormsSkipped = Directory.EnumerateFiles(webSite.FolderPath, "*.cs", SearchOption.AllDirectories)
            .Count(f => PathFilters.IsWebFormsCodeBehind(f));
        if (webFormsSkipped > 0)
            Logger.Info($"[WebSiteScanner] Skipped {webFormsSkipped} Web Forms code-behind file(s) in {webSite.Name}");

        Logger.Info($"[WebSiteScanner] Found {csFiles.Count} .cs files in {webSite.Name}");

        // Add project info to inventory
        var projectInfo = new Model.ProjectInfo
        {
            Name = webSite.Name,
            FilePath = webSite.FolderPath,
            TargetFrameworkMoniker = "Web Site Project",
            TargetFrameworks = new List<string> { "Web Site Project" },
            IsWeb = true,
            ReferencesSystemWeb = true, // Web Site Projects always reference System.Web
            SourceFileCount = csFiles.Count,
            PackageStyle = "Web Site"
        };
        inv.Projects.Add(projectInfo);

        // Pre-scan: parse all files and build inheritance map for indirect base type detection
        var parsedFiles = new List<(string path, SyntaxNode root)>();
        foreach (var fp in csFiles)
        {
            try
            {
                var code = await File.ReadAllTextAsync(fp, ct);
                var tree = CSharpSyntaxTree.ParseText(code, path: fp);
                parsedFiles.Add((fp, await tree.GetRootAsync(ct)));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[WebSiteScanner] Error parsing {fp}: {ex.Message}");
                ErrorSink.Add("WebSiteScanner", "Warning", $"Error parsing file: {ex.Message}",
                    project: webSite.Name, document: Path.GetFileName(fp));
            }
        }
        var classMap = InheritanceResolver.BuildClassMap(parsedFiles.Select(x => x.root));
        var ef6DbContextTypes       = InheritanceResolver.Expand(classMap, ["DbContext"]);
        var ef6EntityConfigTypes    = InheritanceResolver.Expand(classMap,
            ["EntityTypeConfiguration", "ComplexTypeConfiguration"]);
        var nhibernateClassMapTypes = InheritanceResolver.Expand(classMap, ["ClassMap"]);

        // Pre-scan: identify NHibernate repository classes for indirect inheritance expansion
        var nhibRepoSeeds = InheritanceResolver.FindNhibernateRepositorySeeds(parsedFiles.Select(x => x.root));
        var nhibernateRepositoryTypes = nhibRepoSeeds.Count > 0
            ? InheritanceResolver.Expand(classMap, nhibRepoSeeds)
            : new HashSet<string>(StringComparer.Ordinal);

        // Scan each pre-parsed file
        int processed = 0;
        foreach (var (filePath, root) in parsedFiles)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                // Run detectors (same patterns as in Detectors.cs)
                var fileFindings = ScanSyntaxTree(webSite.Name, filePath, root, opt,
                    ef6DbContextTypes, ef6EntityConfigTypes, nhibernateClassMapTypes,
                    nhibernateRepositoryTypes);
                findings.AddRange(fileFindings);

                processed++;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[WebSiteScanner] Error scanning {filePath}: {ex.Message}");
                ErrorSink.Add("WebSiteScanner", "Warning", $"Error scanning file: {ex.Message}",
                    project: webSite.Name, document: Path.GetFileName(filePath));
            }
        }

        // NHibernate .hbm.xml mapping files (outside document loop — not C# sources)
        try
        {
            foreach (var hbm in Directory.EnumerateFiles(webSite.FolderPath, "*.hbm.xml", SearchOption.AllDirectories))
            {
                if (PathFilters.IsGeneratedOrBuildArtifact(hbm)) continue;
                findings.Add(MakeFileFinding("NHIBERNATE_MAPPING", webSite.Name, hbm, opt));
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[WebSiteScanner] Error scanning for .hbm.xml in '{webSite.Name}': {ex.Message}");
        }

        Logger.Info($"[WebSiteScanner] Completed {webSite.Name}: {processed} files, {findings.Count} findings");
        Telemetry.Add(webSite.Name, 0, findings.Count);

        return findings;
    }

    /// <summary>
    /// Tier 1: Explicit WebForms base types. Kept in sync with Detectors.cs.
    /// </summary>
    private static readonly HashSet<string> WebFormsBaseTypes = new(StringComparer.Ordinal)
    {
        // Abstract / core base types
        "Page", "System.Web.UI.Page",
        "UserControl", "System.Web.UI.UserControl",
        "WebControl", "System.Web.UI.WebControls.WebControl",
        "CompositeControl", "System.Web.UI.WebControls.CompositeControl",
        "MasterPage", "System.Web.UI.MasterPage",
        "Control", "System.Web.UI.Control",
        "TemplateControl", "System.Web.UI.TemplateControl",
        // Commonly subclassed concrete controls
        "Button", "LinkButton", "ImageButton",
        "TextBox", "HiddenField",
        "DropDownList", "ListBox", "CheckBoxList", "RadioButtonList", "BulletedList", "ListControl",
        "CheckBox", "RadioButton",
        "Label", "Literal",
        "Panel", "PlaceHolder",
        "HyperLink", "Image", "ImageMap",
        "Table", "TableRow", "TableCell",
        "GridView", "DataGrid", "Repeater", "DataList", "ListView", "FormView", "DetailsView",
        "BaseValidator", "RequiredFieldValidator", "CompareValidator", "RangeValidator",
        "RegularExpressionValidator", "CustomValidator", "ValidationSummary",
        "Menu", "TreeView", "SiteMapPath",
        "Wizard", "WizardStep", "MultiView", "View",
        "Calendar", "ContentPlaceHolder",
        "BaseDataBoundControl", "DataBoundControl",
        "LoginView", "Login", "ChangePassword", "CreateUserWizard",
        "HtmlControl", "HtmlContainerControl", "HtmlInputControl",
        "HtmlForm", "HtmlTable", "HtmlTableRow", "HtmlTableCell",
        "HtmlGenericControl",
        "DataSourceControl", "ObjectDataSource", "SqlDataSource",
    };

    /// <summary>Tier 2: Using-directive namespaces for context detection.</summary>
    private static readonly HashSet<string> WebFormsUsingNamespaces = new(StringComparer.Ordinal)
    {
        "System.Web.UI.WebControls",
        "System.Web.UI.HtmlControls",
    };

    /// <summary>Tier 2 safe list: base types that are NOT WebForms controls.</summary>
    private static readonly HashSet<string> NonWebFormsBaseTypes = new(StringComparer.Ordinal)
    {
        "EventArgs", "Exception", "ApplicationException", "SystemException",
        "Attribute", "Component", "MarshalByRefObject", "Enum",
        "DbContext", "Controller", "ApiController", "HttpApplication",
        "ServiceBase", "BackgroundService",
    };

    private static List<Finding> ScanSyntaxTree(
        string projectName, string filePath, SyntaxNode root, DetectorOptions opt,
        HashSet<string>? ef6DbContextTypes = null,
        HashSet<string>? ef6EntityConfigTypes = null,
        HashSet<string>? nhibernateClassMapTypes = null,
        HashSet<string>? nhibernateRepositoryTypes = null)
    {
        var findings = new List<Finding>();

        // ---- WebForms early bail-out (two-tier detection) ----
        // See Detectors.cs for full rationale.
        bool isWebFormsClassFile = false;

        bool hasWebFormsControlUsing = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Any(u => { var ns = u.Name?.ToString(); return ns != null && WebFormsUsingNamespaces.Contains(ns); });

        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();

            if (typeName.StartsWith("I") && typeName.Length > 1 && char.IsUpper(typeName[1]))
                continue;

            bool isTier1 = WebFormsBaseTypes.Contains(typeName);
            bool isTier2 = !isTier1
                && hasWebFormsControlUsing
                && !typeName.Contains('.')
                && !NonWebFormsBaseTypes.Contains(typeName);

            if (isTier1 || isTier2)
            {
                isWebFormsClassFile = true;
                string ruleId = typeName switch
                {
                    "Page" or "System.Web.UI.Page" => "WEBFORMS_PAGE_BASE",
                    "UserControl" or "System.Web.UI.UserControl" => "WEBFORMS_USERCONTROL",
                    "MasterPage" or "System.Web.UI.MasterPage" => "WEBFORMS_MASTERPAGE",
                    _ => "WEBFORMS_WEBCONTROL"
                };
                findings.Add(MakeFinding(ruleId, projectName, filePath, baseType, opt));
            }
        }
        if (isWebFormsClassFile)
        {
            // Only scan for other WebForms-specific patterns (all RequiresRewrite=true)
            foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
            {
                var exprText = elem.Expression.ToString();
                if (exprText == "ViewState" || exprText == "this.ViewState")
                    findings.Add(MakeFinding("WEBFORMS_VIEWSTATE", projectName, filePath, elem, opt));
            }
            foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                var name = id.Identifier.ValueText;
                if (name == "UpdatePanel" || name == "ScriptManager" || name == "UpdateProgress")
                    findings.Add(MakeFinding("WEBFORMS_UPDATEPANEL", projectName, filePath, id, opt));
            }
            return findings; // Skip all non-WebForms detectors
        }

        // HttpContext.Current
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            if (ma.ToString().Equals("HttpContext.Current", StringComparison.Ordinal))
                findings.Add(MakeFinding("WEB_HTTP_CONTEXT_CURRENT", projectName, filePath, ma, opt));
        }

        // ConfigurationManager.AppSettings / ConnectionStrings
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            var s = ma.ToString();
            if (s.StartsWith("ConfigurationManager.AppSettings", StringComparison.Ordinal) ||
                s.StartsWith("System.Configuration.ConfigurationManager.AppSettings", StringComparison.Ordinal) ||
                s.StartsWith("ConfigurationManager.ConnectionStrings", StringComparison.Ordinal) ||
                s.StartsWith("System.Configuration.ConfigurationManager.ConnectionStrings", StringComparison.Ordinal))
            {
                findings.Add(MakeFinding("CFG_APPSETTINGS_OR_CONNSTR", projectName, filePath, ma, opt));
            }
        }

        // Server.MapPath
        foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invoc.Expression is MemberAccessExpressionSyntax call)
            {
                var txt = call.ToString();
                if (txt.Equals("Server.MapPath", StringComparison.Ordinal) ||
                    txt.Equals("HttpContext.Current.Server.MapPath", StringComparison.Ordinal))
                {
                    findings.Add(MakeFinding("WEB_SERVER_MAPPATH", projectName, filePath, invoc, opt));
                }
            }
        }

        // Session usage
        foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
        {
            var exprText = elem.Expression.ToString();
            if (exprText.Equals("HttpContext.Current.Session", StringComparison.Ordinal) ||
                exprText.Equals("Session", StringComparison.Ordinal))
                findings.Add(MakeFinding("WEB_SESSION_USAGE", projectName, filePath, elem, opt));
        }

        // Runtime cache
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            var t = ma.ToString();
            if (t.Equals("HttpRuntime.Cache", StringComparison.Ordinal) ||
                t.StartsWith("HttpContext.Current.Cache", StringComparison.Ordinal))
            {
                findings.Add(MakeFinding("WEB_RUNTIME_CACHE", projectName, filePath, ma, opt));
            }
        }

        // File uploads
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = id.Identifier.ValueText;
            if (name is "HttpPostedFile" or "HttpPostedFileBase" or "HttpFileCollection")
                findings.Add(MakeFinding("WEB_FILE_UPLOAD", projectName, filePath, id, opt));
        }

        // FormsAuth & Membership
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            var t = ma.ToString();
            if (t.StartsWith("System.Web.Security.FormsAuthentication.", StringComparison.Ordinal) ||
                t.StartsWith("FormsAuthentication.", StringComparison.Ordinal))
                findings.Add(MakeFinding("WEB_FORMS_AUTH", projectName, filePath, ma, opt));

            if (t.StartsWith("System.Web.Security.Membership.", StringComparison.Ordinal) ||
                t.StartsWith("Membership.", StringComparison.Ordinal))
                findings.Add(MakeFinding("WEB_MEMBERSHIP", projectName, filePath, ma, opt));
        }

        // ---- Web Forms (residual patterns) ----
        // NOTE: Base type detection (Page, UserControl, etc.) is handled by the early
        // bail-out above. These catch WebForms patterns in non-WebForms-class files.

        // ViewState usage (in non-WebForms-class files)
        foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
        {
            var exprText = elem.Expression.ToString();
            if (exprText == "ViewState" || exprText == "this.ViewState")
                findings.Add(MakeFinding("WEBFORMS_VIEWSTATE", projectName, filePath, elem, opt));
        }

        // UpdatePanel (in non-WebForms-class files)
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = id.Identifier.ValueText;
            if (name == "UpdatePanel" || name == "ScriptManager" || name == "UpdateProgress")
                findings.Add(MakeFinding("WEBFORMS_UPDATEPANEL", projectName, filePath, id, opt));
        }

        // System.Web using directives
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var ns = u.Name?.ToString();
            if (ns == "System.Web" || ns == "System.Web.UI" || ns == "System.Web.Mvc")
                findings.Add(MakeFinding("SYSTEM_WEB_USING", projectName, filePath, u, opt));
        }

        // System.Drawing
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var ns = u.Name?.ToString();
            if (ns == "System.Drawing" || ns?.StartsWith("System.Drawing.", StringComparison.Ordinal) == true)
                findings.Add(MakeFinding("SYSTEM_DRAWING", projectName, filePath, u, opt));
        }

        // BinaryFormatter
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText == "BinaryFormatter")
                findings.Add(MakeFinding("BINARY_FORMATTER", projectName, filePath, id, opt));
        }

        // ---- Data Access ----

        // EF6 DbContext (System.Data.Entity namespace) + indirect inheritance
        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();
            if (typeName == "DbContext" || typeName.EndsWith(".DbContext", StringComparison.Ordinal))
            {
                // Direct match: require using guard
                var usingEf6 = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                    .Any(u => u.Name?.ToString().StartsWith("System.Data.Entity", StringComparison.Ordinal) == true);
                if (usingEf6)
                    findings.Add(MakeFinding("EF6_DBCONTEXT", projectName, filePath, baseType, opt));
            }
            else if (ef6DbContextTypes != null && ef6DbContextTypes.Contains(InheritanceResolver.SimpleName(typeName)))
            {
                // Indirect match: base class already validated in the chain
                findings.Add(MakeFinding("EF6_DBCONTEXT", projectName, filePath, baseType, opt));
            }
        }

        // EF6 EntityTypeConfiguration<T> / ComplexTypeConfiguration<T>
        // Tier 1: Explicit base class names + indirect inheritance via resolver.
        // Tier 2: Generic base type + 2 or more EF6 Fluent API method calls.
        var ef6Tier1Classes = new HashSet<SyntaxNode>();
        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();
            bool isDirect = typeName.StartsWith("EntityTypeConfiguration<", StringComparison.Ordinal) ||
                typeName.StartsWith("ComplexTypeConfiguration<", StringComparison.Ordinal) ||
                typeName.StartsWith("System.Data.Entity.ModelConfiguration.EntityTypeConfiguration<", StringComparison.Ordinal) ||
                typeName.StartsWith("System.Data.Entity.ModelConfiguration.ComplexTypeConfiguration<", StringComparison.Ordinal);
            bool isIndirect = !isDirect && ef6EntityConfigTypes != null
                && ef6EntityConfigTypes.Contains(InheritanceResolver.SimpleName(typeName));

            if (isDirect || isIndirect)
            {
                findings.Add(MakeFinding("EF6_ENTITY_CONFIG", projectName, filePath, baseType, opt));
                var parentClass = baseType.Parent?.Parent;
                if (parentClass != null) ef6Tier1Classes.Add(parentClass);
            }
        }

        // Tier 2: generic base + EF6 Fluent API methods
        foreach (var classDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (ef6Tier1Classes.Contains(classDecl)) continue;
            var baseList = classDecl.BaseList;
            if (baseList == null) continue;
            bool hasGenericBase = false;
            foreach (var bt in baseList.Types)
            {
                if (bt.Type.ToString().Contains('<'))
                { hasGenericBase = true; break; }
            }
            if (!hasGenericBase) continue;

            int ef6MethodCount = 0;
            foreach (var invoc in classDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invoc.Expression is MemberAccessExpressionSyntax ma)
                {
                    var name = ma.Name.Identifier.Text;
                    if (name == "ToTable" || name == "HasKey" || name == "HasRequired" ||
                        name == "HasOptional" || name == "WillCascadeOnDelete")
                        ef6MethodCount++;
                }
                if (ef6MethodCount >= 2) break;
            }
            if (ef6MethodCount >= 2)
            {
                findings.Add(MakeFinding("EF6_ENTITY_CONFIG", projectName, filePath, baseList.Types.First(), opt));
            }
        }

        // LINQ to SQL DataContext
        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();
            if (typeName == "DataContext" || typeName.EndsWith(".DataContext", StringComparison.Ordinal))
            {
                var usingLinqToSql = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                    .Any(u => u.Name?.ToString().StartsWith("System.Data.Linq", StringComparison.Ordinal) == true);
                if (usingLinqToSql)
                    findings.Add(MakeFinding("LINQ_TO_SQL", projectName, filePath, baseType, opt));
            }
        }

        // ---- NHibernate ----

        // NHibernate detectors: class-level, guarded by using NHibernate.
        // SESSION_FACTORY: only classes that build/configure a session factory.
        // REPOSITORY: classes that consume NHibernate for data access.
        // Dedup: SESSION_FACTORY takes priority — a class cannot fire both.
        {
            bool hasNHibernateUsing = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Any(u => u.Name?.ToString().StartsWith("NHibernate", StringComparison.Ordinal) == true);
            if (hasNHibernateUsing)
            {
                foreach (var classDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    // SESSION_FACTORY: only 3 patterns
                    bool isFactory = InheritanceResolver.IsNhibernateFactory(classDecl);
                    if (isFactory)
                    {
                        SyntaxNode? factoryNode = null;
                        foreach (var invoc in classDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
                        {
                            if (invoc.Expression is MemberAccessExpressionSyntax call)
                            {
                                var n = call.Name.Identifier.ValueText;
                                if (n == "BuildSessionFactory")
                                { factoryNode = invoc; break; }
                                if (n == "Configure" && call.Expression.ToString() == "Fluently")
                                { factoryNode = invoc; break; }
                            }
                        }
                        factoryNode ??= classDecl.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                            .FirstOrDefault(o => { var t = o.Type.ToString();
                                return t == "NHibernate.Cfg.Configuration" || t == "Configuration"; });
                        factoryNode ??= classDecl;

                        findings.Add(MakeFinding("NHIBERNATE_SESSION_FACTORY", projectName, filePath,
                            factoryNode, opt));
                        continue; // Skip REPOSITORY check for this class
                    }

                    // REPOSITORY: 4 signals
                    bool isRepository = false;
                    SyntaxNode? repoNode = null;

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
                        { isRepository = true; repoNode ??= member; }
                    }
                    foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
                    {
                        foreach (var param in ctor.ParameterList.Parameters)
                        {
                            var paramType = param.Type?.ToString();
                            if (paramType is "ISession" or "IStatelessSession")
                            { isRepository = true; repoNode ??= param; }
                        }
                    }

                    // Signal 2: ISessionFactory as ctor param or field (consumer, not configurator)
                    foreach (var member in classDecl.Members)
                    {
                        if (member is FieldDeclarationSyntax f)
                        {
                            var ft = f.Declaration.Type.ToString();
                            if (ft == "ISessionFactory" || ft.EndsWith(".ISessionFactory", StringComparison.Ordinal))
                            { isRepository = true; repoNode ??= f; }
                        }
                    }
                    foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
                    {
                        foreach (var param in ctor.ParameterList.Parameters)
                        {
                            var paramType = param.Type?.ToString();
                            if (paramType != null && (paramType == "ISessionFactory"
                                || paramType.EndsWith(".ISessionFactory", StringComparison.Ordinal)))
                            { isRepository = true; repoNode ??= param; }
                        }
                    }

                    // Signal 3: NHibernate query API calls
                    if (!isRepository)
                    {
                        if (InheritanceResolver.HasNhibRepositorySignals(classDecl))
                        {
                            isRepository = true;
                            repoNode ??= classDecl;
                        }
                    }

                    // Signal 4: Indirect inheritance from a known repository class
                    if (!isRepository && nhibernateRepositoryTypes != null
                        && nhibernateRepositoryTypes.Contains(classDecl.Identifier.ValueText))
                    {
                        isRepository = true;
                        repoNode ??= classDecl;
                    }

                    if (isRepository)
                    {
                        findings.Add(MakeFinding("NHIBERNATE_REPOSITORY", projectName, filePath,
                            repoNode!, opt));
                    }
                }
            }
        }

        // NHIBERNATE_MAPPING: FluentNHibernate ClassMap<T> inheritance (direct + indirect)
        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();
            bool isDirect = typeName.StartsWith("ClassMap<", StringComparison.Ordinal)
                || typeName.StartsWith("FluentNHibernate.Mapping.ClassMap<", StringComparison.Ordinal);
            bool isIndirect = !isDirect
                && nhibernateClassMapTypes != null
                && nhibernateClassMapTypes.Contains(InheritanceResolver.SimpleName(typeName));

            if (isDirect || isIndirect)
                findings.Add(MakeFinding("NHIBERNATE_MAPPING", projectName, filePath, baseType, opt));
        }

        // ---- System.Web Specific APIs ----

        // HttpUtility (HtmlEncode, UrlEncode, ParseQueryString, etc.)
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            var expr = ma.Expression.ToString();
            if (expr == "HttpUtility" || expr == "System.Web.HttpUtility")
                findings.Add(MakeFinding("WEB_HTTP_UTILITY", projectName, filePath, ma, opt));
        }

        // HttpCookie type usage
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = id.Identifier.ValueText;
            if (name == "HttpCookie" || name == "HttpCookieCollection")
            {
                if (id.Parent is not UsingDirectiveSyntax)
                    findings.Add(MakeFinding("WEB_HTTP_COOKIE", projectName, filePath, id, opt));
            }
        }

        // HttpException
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = id.Identifier.ValueText;
            if (name == "HttpException")
            {
                if (id.Parent is not UsingDirectiveSyntax)
                    findings.Add(MakeFinding("WEB_HTTP_EXCEPTION", projectName, filePath, id, opt));
            }
        }

        // HostingEnvironment static usage
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            var expr = ma.Expression.ToString();
            if (expr == "HostingEnvironment" || expr == "System.Web.Hosting.HostingEnvironment")
                findings.Add(MakeFinding("WEB_HOSTING_ENVIRONMENT", projectName, filePath, ma, opt));
        }

        // [OutputCache] attribute
        foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var attrName = attr.Name.ToString();
            if (attrName == "OutputCache" || attrName == "OutputCacheAttribute" ||
                attrName == "System.Web.Mvc.OutputCache" || attrName == "System.Web.Mvc.OutputCacheAttribute")
                findings.Add(MakeFinding("MVC_OUTPUT_CACHE", projectName, filePath, attr, opt));
        }

        // ConfigurationSection / ConfigurationElement inheritance
        foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
        {
            var typeName = baseType.Type.ToString();
            if (typeName == "ConfigurationSection" || typeName == "System.Configuration.ConfigurationSection" ||
                typeName == "ConfigurationElement" || typeName == "System.Configuration.ConfigurationElement" ||
                typeName == "ConfigurationElementCollection" || typeName == "System.Configuration.ConfigurationElementCollection")
                findings.Add(MakeFinding("CFG_CUSTOM_SECTION", projectName, filePath, baseType, opt));
        }

        // SmtpClient (obsolete in .NET 6+)
        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText == "SmtpClient")
            {
                var parent = id.Parent;
                bool isUsage = parent is ObjectCreationExpressionSyntax ||
                               parent is VariableDeclarationSyntax ||
                               (parent is TypeSyntax && parent.Parent is ParameterSyntax);
                if (isUsage)
                    findings.Add(MakeFinding("SMTP_CLIENT", projectName, filePath, id, opt));
            }
        }

        // System.Runtime.Caching
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var ns = u.Name?.ToString();
            if (ns == "System.Runtime.Caching" || ns?.StartsWith("System.Runtime.Caching.", StringComparison.Ordinal) == true)
                findings.Add(MakeFinding("RUNTIME_CACHING", projectName, filePath, u, opt));
        }

        // OWIN/Katana (IAppBuilder parameter)
        foreach (var param in root.DescendantNodes().OfType<ParameterSyntax>())
        {
            var typeName = param.Type?.ToString();
            if (typeName == "IAppBuilder" || typeName == "Owin.IAppBuilder")
                findings.Add(MakeFinding("OWIN_MIDDLEWARE", projectName, filePath, param, opt));
        }
        // OWIN using directives
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var ns = u.Name?.ToString();
            if (ns == "Owin" || ns == "Microsoft.Owin" || ns?.StartsWith("Microsoft.Owin.", StringComparison.Ordinal) == true)
                findings.Add(MakeFinding("OWIN_MIDDLEWARE", projectName, filePath, u, opt));
        }

        return findings;
    }

    private static Finding MakeFinding(string id, string projectName, string filePath, SyntaxNode node, DetectorOptions opt)
    {
        var location = node.GetLocation();
        var linePos = location.GetLineSpan().StartLinePosition;

        string snippet = "";
        if (!opt.StripSnippets)
        {
            var span = node.Span;
            var sourceText = node.SyntaxTree.GetText();
            var start = Math.Max(0, span.Start - 60);
            var end = Math.Min(sourceText.Length, span.End + 60);
            var len = Math.Max(0, end - start);
            if (len > 0)
                snippet = sourceText.ToString(new Microsoft.CodeAnalysis.Text.TextSpan(start, len));
        }

        var displayPath = filePath;
        if (opt.RedactPaths && opt.Salt != null)
        {
            displayPath = Redactor.HashPathDeterministic(filePath, opt.Salt);
        }

        var ruleInfo = RuleMetadata.Get(id);

        return new Finding
        {
            Id = id,
            Project = projectName,
            File = displayPath,
            Line = linePos.Line + 1,
            Severity = ruleInfo?.Severity switch
            {
                Severity.High => "high",
                Severity.Medium => "medium",
                _ => "info"
            },
            Snippet = opt.StripSnippets ? "" : snippet,
            EffortHours = ruleInfo?.EffortHours ?? 1,
            Category = ruleInfo?.Category ?? "General",
            MigrationPath = ruleInfo?.MigrationPath ?? "Review and update for .NET Core compatibility."
        };
    }

    /// <summary>Creates a Finding for a file-level detection (no Roslyn source location).</summary>
    private static Finding MakeFileFinding(string id, string projectName, string filePath, DetectorOptions opt)
    {
        var displayPath = filePath;
        if (opt.RedactPaths && opt.Salt != null)
        {
            displayPath = Redactor.HashPathDeterministic(filePath, opt.Salt);
        }

        var ruleInfo = RuleMetadata.Get(id);

        return new Finding
        {
            Id = id,
            Project = projectName,
            File = displayPath,
            Line = 0,
            Severity = ruleInfo?.Severity switch
            {
                Severity.High => "high",
                Severity.Medium => "medium",
                _ => "info"
            },
            Snippet = "",
            EffortHours = ruleInfo?.EffortHours ?? 1,
            Category = ruleInfo?.Category ?? "General",
            MigrationPath = ruleInfo?.MigrationPath ?? "Review and update for .NET Core compatibility."
        };
    }
}
