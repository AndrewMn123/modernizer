using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Modernizer.Core.Model;
using Modernizer.Core.Util;

namespace Modernizer.Core.Detect
{
    public sealed class DetectorOptions
    {
        public bool RedactPaths { get; init; } = false;
        public bool StripSnippets { get; init; } = false;
        public byte[]? Salt { get; init; } = null;

        // Guardrails (null => unlimited)
        public int? MaxDocLines { get; init; } = null;         // e.g., 12000
        public int? MaxDocBytes { get; init; } = null;         // UTF-16 code units (SourceText.Length)
        public int? MaxDocsPerProject { get; init; } = null;   // e.g., 500
    }

    public static class Detectors
    {
        /// <summary>
        /// Tier 1: Explicit WebForms base types (abstract bases + commonly subclassed controls).
        /// When a class inherits from any of these, the file requires rewrite regardless of context.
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
            // HtmlControls
            "HtmlControl", "HtmlContainerControl", "HtmlInputControl",
            "HtmlForm", "HtmlTable", "HtmlTableRow", "HtmlTableCell",
            "HtmlGenericControl",
            // Data source controls
            "DataSourceControl", "ObjectDataSource", "SqlDataSource",
        };

        /// <summary>
        /// Tier 2: Using-directive namespaces that indicate a WebForms context.
        /// When present AND a class inherits from an unrecognized simple name,
        /// we infer it's a WebForms control (catches custom/third-party controls).
        /// </summary>
        private static readonly HashSet<string> WebFormsUsingNamespaces = new(StringComparer.Ordinal)
        {
            "System.Web.UI.WebControls",
            "System.Web.UI.HtmlControls",
        };

        /// <summary>
        /// Tier 2 safe list: base types that are NOT WebForms controls even when
        /// they appear alongside WebForms using directives. Prevents false positives
        /// on common .NET types like EventArgs, Exception, Attribute, etc.
        /// </summary>
        private static readonly HashSet<string> NonWebFormsBaseTypes = new(StringComparer.Ordinal)
        {
            "EventArgs", "Exception", "ApplicationException", "SystemException",
            "Attribute", "Component", "MarshalByRefObject", "Enum",
            "DbContext", "Controller", "ApiController", "HttpApplication",
            "ServiceBase", "BackgroundService",
        };

        // Back-compat entry points
        public static Task<List<Finding>> RunAsync(
            Microsoft.CodeAnalysis.Solution sln, Inventory inv, DetectorOptions opt, CancellationToken ct = default)
            => RunAsync(sln.Projects, inv, opt, maxDegree: null, perProjectTimeout: null, ct);

        public static Task<List<Finding>> RunAsync(
            Microsoft.CodeAnalysis.Solution sln,
            Inventory inv,
            DetectorOptions opt,
            int? maxDegree,
            TimeSpan? perProjectTimeout,
            CancellationToken ct = default)
            => RunAsync(sln.Projects, inv, opt, maxDegree, perProjectTimeout, ct);

        // Main entry with filtered project set
        public static async Task<List<Finding>> RunAsync(
            IEnumerable<Project> projects,
            Inventory inv,
            DetectorOptions opt,
            int? maxDegree,
            TimeSpan? perProjectTimeout,
            CancellationToken ct = default)
        {
            var bag = new ConcurrentBag<Finding>();
            var projList = projects.ToList();
            int degree = Math.Max(1, maxDegree ?? Environment.ProcessorCount);
            using var gate = new SemaphoreSlim(degree);

            Logger.Info($"[Detectors] Projects to scan: {projList.Count}  (MaxDegree={degree}, Timeout={perProjectTimeout?.TotalSeconds:n0}s)");

            // Solution-wide pre-scan: build inheritance map across ALL projects
            // so that a base class in a shared project (e.g. BaseController : Controller)
            // is visible when scanning consuming projects.
            var allRoots = new List<SyntaxNode>();
            foreach (var proj in projList)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    foreach (var doc in proj.Documents)
                    {
                        if (!doc.SupportsSyntaxTree
                            || PathFilters.IsGeneratedOrBuildArtifact(doc.FilePath)
                            || PathFilters.IsWebFormsCodeBehind(doc.FilePath))
                            continue;
                        var tree = await doc.GetSyntaxTreeAsync(ct);
                        if (tree != null) allRoots.Add(await tree.GetRootAsync(ct));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[Detectors] Pre-scan error in project '{proj.Name}': {ex.Message}");
                }
            }
            var solutionClassMap = InheritanceResolver.BuildClassMap(allRoots);
            var inheritanceSets = new InheritanceSets(solutionClassMap);

            // Pre-scan: identify NHibernate repository classes for indirect inheritance expansion
            var nhibRepoSeeds = InheritanceResolver.FindNhibernateRepositorySeeds(allRoots);
            if (nhibRepoSeeds.Count > 0)
                inheritanceSets.NhibernateRepositoryTypes = InheritanceResolver.Expand(solutionClassMap, nhibRepoSeeds);

            Logger.Info($"[Detectors] Inheritance pre-scan: {solutionClassMap.Count} class→base entries, " +
                $"MVC={inheritanceSets.MvcControllerTypes.Count - 1}, " +
                $"API={inheritanceSets.ApiControllerTypes.Count - 1}, " +
                $"Filter={inheritanceSets.FilterAttributeTypes.Count - 3}, " +
                $"DbCtx={inheritanceSets.Ef6DbContextTypes.Count - 1}, " +
                $"EfCfg={inheritanceSets.Ef6EntityConfigTypes.Count - 2}, " +
                $"NHibRepo={inheritanceSets.NhibernateRepositoryTypes.Count} derived types");

            var tasks = new List<Task>();
            foreach (var project in projList)
            {
                if (ct.IsCancellationRequested) break;

                await gate.WaitAsync(ct);
                var p = project; // capture
                tasks.Add(Task.Run(async () =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var progressAdded = false; // ensure progress increments even on failure
                    try
                    {
                        Logger.Info($"[Detectors] Begin project: {p.Name}");
                        List<Finding> results;
                        if (perProjectTimeout is { } timeout)
                        {
                            results = await WithTimeout(
                                ScanProjectAsync(p, opt, ct, inheritanceSets),
                                timeout,
                                $"Scan {p.Name}");
                        }
                        else
                        {
                            results = await ScanProjectAsync(p, opt, ct, inheritanceSets);
                        }

                        foreach (var f in results)
                            bag.Add(f);

                        Logger.Info($"[Detectors] End project: {p.Name} (findings: {results.Count})");
                        Telemetry.Add(p.Name, sw.ElapsedMilliseconds, results.Count);
                        progressAdded = true;
                    }
                    catch (TimeoutException tex)
                    {
                        Logger.Warn($"[Detectors] Timeout scanning project '{p.Name}': {tex.Message}");
                        ErrorSink.Add("Detectors", "Failure", $"Project timeout: {tex.Message}", project: p.Name);
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.Warn($"[Detectors] Canceled scanning project '{p.Name}'.");
                        ErrorSink.Add("Detectors", "Warning", "Project scan canceled", project: p.Name);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Detectors] Error in project '{p.Name}': {ex.Message}");
                        ErrorSink.Add("Detectors", "Failure", $"Project scan error: {ex.Message}", project: p.Name);
                    }
                    finally
                    {
                        sw.Stop();
                        if (!progressAdded)
                        {
                            // ensure spinner reaches N/N
                            Telemetry.Add(p.Name, sw.ElapsedMilliseconds, findings: 0);
                        }
                        gate.Release();
                    }
                }, ct));
            }

            await Task.WhenAll(tasks);
            return bag.ToList();
        }

        /// <summary>Scan a single project (syntax-only; resilient even if compilation fails)</summary>
        public static async Task<List<Finding>> ScanProjectAsync(
            Project p, DetectorOptions opt, CancellationToken ct = default,
            InheritanceSets? inheritanceSets = null)
        {
            var findings = new List<Finding>();
            if (ct.IsCancellationRequested) return findings;

            Logger.Info($"Scanning project: {p.Name}");

            try
            {
                _ = await p.GetCompilationAsync(ct); // we don't require it; helps warm syntax trees
            }
            catch (Exception ex)
            {
                Logger.Warn($"Compilation failed for '{p.Name}', continuing with syntax-only scan: {ex.Message}");
                ErrorSink.Add("Detectors", "Warning", $"Compilation failed: {ex.Message}", project: p.Name);
            }

            // Filter documents: skip bin/obj, and skip Web Forms code-behind files
            // (they require complete rewrite, tracked by WEBFORMS_CODEBEHIND; individual
            // API findings like Session/MapPath are noise and inflate effort estimates)
            var docs = p.Documents
                        .Where(d => d.SupportsSyntaxTree
                            && !PathFilters.IsGeneratedOrBuildArtifact(d.FilePath)
                            && !PathFilters.IsWebFormsCodeBehind(d.FilePath))
                        .ToList();

            var webFormsSkipped = p.Documents
                .Count(d => d.SupportsSyntaxTree && PathFilters.IsWebFormsCodeBehind(d.FilePath));
            if (webFormsSkipped > 0)
                Logger.Info($"Skipped {webFormsSkipped} Web Forms code-behind file(s) in {p.Name} (tracked by WEBFORMS_CODEBEHIND)");

            // Inheritance sets: use solution-wide sets when provided (normal path via RunAsync),
            // fall back to per-project pre-scan when called standalone.
            if (inheritanceSets == null)
            {
                var roots = new List<SyntaxNode>();
                foreach (var preDoc in docs)
                {
                    var preTree = await preDoc.GetSyntaxTreeAsync(ct);
                    if (preTree != null) roots.Add(await preTree.GetRootAsync(ct));
                }
                var classMap = InheritanceResolver.BuildClassMap(roots);
                inheritanceSets = new InheritanceSets(classMap);
            }

            var mvcControllerTypes      = inheritanceSets.MvcControllerTypes;
            var apiControllerTypes      = inheritanceSets.ApiControllerTypes;
            var filterAttributeTypes    = inheritanceSets.FilterAttributeTypes;
            var ef6DbContextTypes       = inheritanceSets.Ef6DbContextTypes;
            var ef6EntityConfigTypes    = inheritanceSets.Ef6EntityConfigTypes;
            var nhibernateClassMapTypes    = inheritanceSets.NhibernateClassMapTypes;
            var nhibernateRepositoryTypes  = inheritanceSets.NhibernateRepositoryTypes;

            int processed = 0;
            foreach (var doc in docs)
            {
                if (ct.IsCancellationRequested) break;

                // Cap docs per project (if set)
                if (opt.MaxDocsPerProject.HasValue && processed >= opt.MaxDocsPerProject.Value)
                {
                    ErrorSink.Add("Detectors", "Warning",
                        $"MaxDocsPerProject reached ({opt.MaxDocsPerProject.Value}); remaining docs skipped.",
                        project: p.Name);
                    break;
                }

                try
                {
                    // Load text first to evaluate size, then parse
                    var text = await doc.GetTextAsync(ct);
                    var len = text.Length;               // UTF-16 code units
                    var lines = text.Lines.Count;

                    if (opt.MaxDocBytes.HasValue && len > opt.MaxDocBytes.Value)
                    {
                        ErrorSink.Add("Detectors", "Warning",
                            $"Doc skipped: too large ({len} chars > {opt.MaxDocBytes.Value})",
                            project: p.Name, document: doc.Name);
                        continue;
                    }
                    if (opt.MaxDocLines.HasValue && lines > opt.MaxDocLines.Value)
                    {
                        ErrorSink.Add("Detectors", "Warning",
                            $"Doc skipped: too many lines ({lines} > {opt.MaxDocLines.Value})",
                            project: p.Name, document: doc.Name);
                        continue;
                    }

                    var tree = await doc.GetSyntaxTreeAsync(ct);
                    if (tree is null) continue;
                    var root = await tree.GetRootAsync(ct);

                    // Detect ASP.NET Core context to avoid false positives on types
                    // that exist in both System.Web.Mvc and Microsoft.AspNetCore.Mvc
                    var isAspNetCore = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                        .Any(u => u.Name?.ToString().StartsWith("Microsoft.AspNetCore") == true);

                    // ---- WebForms early bail-out (two-tier detection) ----
                    // Tier 1: Class inherits from a known WebForms type (Page, Button, GridView, etc.)
                    // Tier 2: File has "using System.Web.UI.WebControls" and class inherits from an
                    //         unqualified name that's not in the safe list (catches custom/3rd-party controls)
                    //
                    // When triggered, only emit WEBFORMS_* findings; skip all other detectors to avoid
                    // misleading "Migrate" entries for API patterns (Session, HttpContext, HttpCookie, etc.)
                    // that will be discarded entirely during the rewrite.
                    bool isWebFormsClassFile = false;

                    // Pre-check: does this file import WebForms control namespaces? (for Tier 2)
                    bool hasWebFormsControlUsing = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                        .Any(u => { var ns = u.Name?.ToString(); return ns != null && WebFormsUsingNamespaces.Contains(ns); });

                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();

                        // Skip interfaces (IValidator, IPostBackEventHandler, etc.)
                        if (typeName.StartsWith("I") && typeName.Length > 1 && char.IsUpper(typeName[1]))
                            continue;

                        bool isTier1 = WebFormsBaseTypes.Contains(typeName);

                        // Tier 2: simple name (no dots) + WebForms using context + not in safe list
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
                                _ => "WEBFORMS_WEBCONTROL" // All other WebForms controls
                            };
                            findings.Add(MakeFinding(ruleId, p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }
                    if (isWebFormsClassFile)
                    {
                        // Only scan for other WebForms-specific patterns (all RequiresRewrite=true)
                        foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
                        {
                            var exprText = elem.Expression.ToString();
                            if (exprText == "ViewState" || exprText == "this.ViewState")
                                findings.Add(MakeFinding("WEBFORMS_VIEWSTATE", p.Name, doc, elem.GetLocation(), opt));
                        }
                        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                        {
                            var name = id.Identifier.ValueText;
                            if (name == "UpdatePanel" || name == "ScriptManager" || name == "UpdateProgress")
                                findings.Add(MakeFinding("WEBFORMS_UPDATEPANEL", p.Name, doc, id.GetLocation(), opt));
                        }
                        processed++;
                        continue; // Skip all non-WebForms detectors for this file
                    }

                    // ---- Simple, high-signal detectors (syntax only) ----

                    // HttpContext.Current
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        if (ma.ToString().Equals("HttpContext.Current", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_HTTP_CONTEXT_CURRENT", p.Name, doc, ma.GetLocation(), opt));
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
                            findings.Add(MakeFinding("CFG_APPSETTINGS_OR_CONNSTR", p.Name, doc, ma.GetLocation(), opt));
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
                                findings.Add(MakeFinding("WEB_SERVER_MAPPATH", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // Session usage
                    foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
                    {
                        var exprText = elem.Expression.ToString();
                        if (exprText.Equals("HttpContext.Current.Session", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_SESSION_USAGE", p.Name, doc, elem.GetLocation(), opt));
                    }
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var t = ma.ToString();
                        if (t.StartsWith("HttpContext.Current.Session.", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_SESSION_USAGE", p.Name, doc, ma.GetLocation(), opt));
                    }

                    // Runtime cache
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var t = ma.ToString();
                        if (t.Equals("HttpRuntime.Cache", StringComparison.Ordinal) ||
                            t.StartsWith("HttpContext.Current.Cache", StringComparison.Ordinal))
                        {
                            findings.Add(MakeFinding("WEB_RUNTIME_CACHE", p.Name, doc, ma.GetLocation(), opt));
                        }
                    }

                    // File uploads
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var t = ma.ToString();
                        if (t.StartsWith("HttpContext.Current.Request.Files", StringComparison.Ordinal) ||
                            t.StartsWith("System.Web.HttpPostedFile", StringComparison.Ordinal) ||
                            t.StartsWith("HttpPostedFile", StringComparison.Ordinal) ||
                            t.StartsWith("System.Web.HttpPostedFileBase", StringComparison.Ordinal) ||
                            t.StartsWith("HttpPostedFileBase", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_FILE_UPLOAD", p.Name, doc, ma.GetLocation(), opt));
                    }
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name is "HttpPostedFile" or "HttpPostedFileBase" or "HttpFileCollection")
                            findings.Add(MakeFinding("WEB_FILE_UPLOAD", p.Name, doc, id.GetLocation(), opt));
                    }

                    // FormsAuth & Membership
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var t = ma.ToString();
                        if (t.StartsWith("System.Web.Security.FormsAuthentication.", StringComparison.Ordinal) ||
                            t.StartsWith("FormsAuthentication.", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_FORMS_AUTH", p.Name, doc, ma.GetLocation(), opt));

                        if (t.StartsWith("System.Web.Security.Membership.", StringComparison.Ordinal) ||
                            t.StartsWith("Membership.", StringComparison.Ordinal))
                            findings.Add(MakeFinding("WEB_MEMBERSHIP", p.Name, doc, ma.GetLocation(), opt));
                    }

                    // ---- NEW DETECTORS: Async/Threading Patterns ----

                    // Blocking on async: .Result, .Wait(), .GetAwaiter().GetResult()
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var name = ma.Name.Identifier.ValueText;
                        if (name == "Result")
                        {
                            // Check if it's Task<T>.Result
                            var exprText = ma.Expression.ToString();
                            if (!exprText.Contains("Task") && !exprText.EndsWith("Async", StringComparison.Ordinal))
                                continue; // Skip obvious non-Task.Result
                            findings.Add(MakeFinding("ASYNC_BLOCKING", p.Name, doc, ma.GetLocation(), opt));
                        }
                    }
                    foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invoc.Expression is MemberAccessExpressionSyntax call)
                        {
                            var methodName = call.Name.Identifier.ValueText;
                            if (methodName == "Wait" || methodName == "GetResult")
                            {
                                var fullExpr = call.ToString();
                                if (fullExpr.Contains("GetAwaiter") || fullExpr.EndsWith(".Wait", StringComparison.Ordinal))
                                    findings.Add(MakeFinding("ASYNC_BLOCKING", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // Thread.Sleep detection (especially problematic in async context)
                    foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invoc.Expression is MemberAccessExpressionSyntax call)
                        {
                            var txt = call.ToString();
                            if (txt.Equals("Thread.Sleep", StringComparison.Ordinal) ||
                                txt.Equals("System.Threading.Thread.Sleep", StringComparison.Ordinal))
                            {
                                findings.Add(MakeFinding("THREAD_SLEEP_IN_ASYNC", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // ---- NEW DETECTORS: Entity Framework ----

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
                                findings.Add(MakeFinding("EF6_DBCONTEXT", p.Name, doc, baseType.GetLocation(), opt));
                        }
                        else if (ef6DbContextTypes.Contains(InheritanceResolver.SimpleName(typeName)))
                        {
                            // Indirect match: base class already validated in the chain
                            findings.Add(MakeFinding("EF6_DBCONTEXT", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // EF6 EntityTypeConfiguration<T> / ComplexTypeConfiguration<T>
                    // Tier 1: Explicit base class names + indirect inheritance via resolver.
                    // Tier 2: Generic base type + 2 or more EF6 Fluent API method calls (ToTable, HasKey, etc.)
                    //         Catches custom wrapper bases like NopEntityTypeConfiguration<T>.
                    var ef6Tier1Classes = new HashSet<SyntaxNode>();
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        bool isDirect = typeName.StartsWith("EntityTypeConfiguration<", StringComparison.Ordinal) ||
                            typeName.StartsWith("ComplexTypeConfiguration<", StringComparison.Ordinal) ||
                            typeName.StartsWith("System.Data.Entity.ModelConfiguration.EntityTypeConfiguration<", StringComparison.Ordinal) ||
                            typeName.StartsWith("System.Data.Entity.ModelConfiguration.ComplexTypeConfiguration<", StringComparison.Ordinal);
                        bool isIndirect = !isDirect && ef6EntityConfigTypes.Contains(InheritanceResolver.SimpleName(typeName));

                        if (isDirect || isIndirect)
                        {
                            findings.Add(MakeFinding("EF6_ENTITY_CONFIG", p.Name, doc, baseType.GetLocation(), opt));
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
                            var loc = baseList.Types.First().GetLocation();
                            findings.Add(MakeFinding("EF6_ENTITY_CONFIG", p.Name, doc, loc, opt));
                        }
                    }

                    // LINQ to SQL DataContext
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "DataContext" || typeName.EndsWith(".DataContext", StringComparison.Ordinal))
                        {
                            // Guard: only flag when System.Data.Linq is imported (avoid false positives
                            // on user-defined DataContext classes — same pattern as EF6_DBCONTEXT guard)
                            var usingLinqToSql = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                                .Any(u => u.Name?.ToString().StartsWith("System.Data.Linq", StringComparison.Ordinal) == true);
                            if (usingLinqToSql)
                                findings.Add(MakeFinding("LINQ_TO_SQL", p.Name, doc, baseType.GetLocation(), opt));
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
                                    // Find a representative node for the finding location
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

                                    findings.Add(MakeFinding("NHIBERNATE_SESSION_FACTORY", p.Name, doc,
                                        factoryNode.GetLocation(), opt));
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
                                        // HasNhibRepositorySignals checks all 3 structural signals;
                                        // use classDecl as fallback node since we already checked signals 1-2
                                        isRepository = true;
                                        repoNode ??= classDecl;
                                    }
                                }

                                // Signal 4: Indirect inheritance from a known repository class
                                if (!isRepository && nhibernateRepositoryTypes.Contains(classDecl.Identifier.ValueText))
                                {
                                    isRepository = true;
                                    repoNode ??= classDecl;
                                }

                                if (isRepository)
                                {
                                    findings.Add(MakeFinding("NHIBERNATE_REPOSITORY", p.Name, doc,
                                        repoNode!.GetLocation(), opt));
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
                            && nhibernateClassMapTypes.Contains(InheritanceResolver.SimpleName(typeName));

                        if (isDirect || isIndirect)
                            findings.Add(MakeFinding("NHIBERNATE_MAPPING", p.Name, doc, baseType.GetLocation(), opt));
                    }

                    // ---- NEW DETECTORS: WCF Code Patterns ----

                    // WCF ServiceContract attribute
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "ServiceContract" || attrName == "System.ServiceModel.ServiceContract" ||
                            attrName == "ServiceContractAttribute" || attrName == "System.ServiceModel.ServiceContractAttribute")
                        {
                            findings.Add(MakeFinding("WCF_SERVICE_CONTRACT", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // WCF OperationContract attribute
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "OperationContract" || attrName == "System.ServiceModel.OperationContract" ||
                            attrName == "OperationContractAttribute" || attrName == "System.ServiceModel.OperationContractAttribute")
                        {
                            findings.Add(MakeFinding("WCF_OPERATION_CONTRACT", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // WCF ChannelFactory usage
                    foreach (var objCreation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                    {
                        var typeName = objCreation.Type.ToString();
                        if (typeName.StartsWith("ChannelFactory", StringComparison.Ordinal))
                        {
                            findings.Add(MakeFinding("WCF_CHANNEL_FACTORY", p.Name, doc, objCreation.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: ASMX Web Services ----

                    // ASMX WebMethod attribute
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "WebMethod" || attrName == "System.Web.Services.WebMethod" ||
                            attrName == "WebMethodAttribute" || attrName == "System.Web.Services.WebMethodAttribute")
                        {
                            findings.Add(MakeFinding("ASMX_WEBMETHOD", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // ASMX WebService base class
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "WebService" || typeName == "System.Web.Services.WebService")
                        {
                            findings.Add(MakeFinding("ASMX_WEBSERVICE", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: ASP.NET MVC 5 ----

                    // MVC Controller base class (System.Web.Mvc.Controller) + indirect inheritance
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "Controller" || typeName == "System.Web.Mvc.Controller")
                        {
                            // Direct match: require using guard
                            var usingMvc = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                                .Any(u => u.Name?.ToString() == "System.Web.Mvc");
                            if (usingMvc || typeName.StartsWith("System.Web.Mvc"))
                                findings.Add(MakeFinding("MVC_CONTROLLER", p.Name, doc, baseType.GetLocation(), opt));
                        }
                        else if (mvcControllerTypes.Contains(InheritanceResolver.SimpleName(typeName)))
                        {
                            // Indirect match: base class already validated in the chain
                            findings.Add(MakeFinding("MVC_CONTROLLER", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // MVC Html.Action / Html.RenderAction
                    foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invoc.Expression is MemberAccessExpressionSyntax call)
                        {
                            var methodName = call.Name.Identifier.ValueText;
                            var expr = call.Expression.ToString();
                            if ((methodName == "Action" || methodName == "RenderAction") && 
                                (expr == "Html" || expr.EndsWith(".Html")))
                            {
                                findings.Add(MakeFinding("MVC_HTML_ACTION", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // MVC ChildActionOnly attribute
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "ChildActionOnly" || attrName == "ChildActionOnlyAttribute")
                        {
                            findings.Add(MakeFinding("MVC_CHILD_ACTION", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // MVC Filter attributes (ActionFilterAttribute, etc.) + indirect inheritance
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();

                        // HandleErrorAttribute is Framework-only — always flag it
                        if (typeName == "HandleErrorAttribute" || typeName == "System.Web.Mvc.HandleErrorAttribute")
                        {
                            findings.Add(MakeFinding("MVC_FILTER_ATTRIBUTE", p.Name, doc, baseType.GetLocation(), opt));
                        }
                        // These exist in both frameworks — only flag when NOT in ASP.NET Core context
                        else if (!isAspNetCore &&
                            (typeName == "ActionFilterAttribute" || typeName == "System.Web.Mvc.ActionFilterAttribute" ||
                            typeName == "AuthorizeAttribute" || typeName == "System.Web.Mvc.AuthorizeAttribute" ||
                            typeName == "IActionFilter" || typeName == "IResultFilter" || typeName == "IExceptionFilter"))
                        {
                            findings.Add(MakeFinding("MVC_FILTER_ATTRIBUTE", p.Name, doc, baseType.GetLocation(), opt));
                        }
                        // Indirect match: class inherits from something that derives from a filter attribute
                        else if (!isAspNetCore && filterAttributeTypes.Contains(InheritanceResolver.SimpleName(typeName)))
                        {
                            findings.Add(MakeFinding("MVC_FILTER_ATTRIBUTE", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // MVC ValidateAntiForgeryToken attribute (exists in both frameworks — only flag legacy)
                    if (!isAspNetCore)
                    {
                        foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                        {
                            var attrName = attr.Name.ToString();
                            if (attrName == "ValidateAntiForgeryToken" || attrName == "ValidateAntiForgeryTokenAttribute")
                            {
                                findings.Add(MakeFinding("MVC_ANTIFORGERY", p.Name, doc, attr.GetLocation(), opt));
                            }
                        }
                    }

                    // MVC ActionResult types
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;

                        // HttpStatusCodeResult is Framework-only (Core uses StatusCodeResult) — always flag
                        bool isFrameworkOnly = name == "HttpStatusCodeResult";

                        // These exist in both frameworks — only flag when NOT in ASP.NET Core context
                        bool isSharedType = name == "JsonResult" || name == "ContentResult" ||
                                            name == "FileResult" || name == "RedirectToRouteResult";

                        if (isFrameworkOnly || (isSharedType && !isAspNetCore))
                        {
                            // Check context - should be in a return statement or variable declaration
                            var parent = id.Parent;
                            if (parent is ObjectCreationExpressionSyntax || 
                                parent is VariableDeclarationSyntax ||
                                parent is MethodDeclarationSyntax)
                            {
                                findings.Add(MakeFinding("MVC_ACTIONRESULT", p.Name, doc, id.GetLocation(), opt));
                            }
                        }
                    }

                    // ---- NEW DETECTORS: ASP.NET Web API 2 ----

                    // Web API ApiController base class + indirect inheritance
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "ApiController" || typeName == "System.Web.Http.ApiController")
                        {
                            // Direct match
                            findings.Add(MakeFinding("WEBAPI_CONTROLLER", p.Name, doc, baseType.GetLocation(), opt));
                        }
                        else if (apiControllerTypes.Contains(InheritanceResolver.SimpleName(typeName)))
                        {
                            // Indirect match: base class already validated in the chain
                            findings.Add(MakeFinding("WEBAPI_CONTROLLER", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // Web API IHttpActionResult
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "IHttpActionResult")
                        {
                            findings.Add(MakeFinding("WEBAPI_IHTTPACTIONRESULT", p.Name, doc, id.GetLocation(), opt));
                        }
                    }

                    // Web API FromUri / FromBody attributes
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "FromUri" || attrName == "FromUriAttribute")
                        {
                            findings.Add(MakeFinding("WEBAPI_FROMURI_FROMBODY", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // Web API RoutePrefix attribute
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "RoutePrefix" || attrName == "RoutePrefixAttribute")
                        {
                            findings.Add(MakeFinding("WEBAPI_ROUTEPREFIX", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // Web API HttpRequestMessage parameter
                    foreach (var param in root.DescendantNodes().OfType<ParameterSyntax>())
                    {
                        var typeName = param.Type?.ToString();
                        if (typeName == "HttpRequestMessage" || typeName == "System.Net.Http.HttpRequestMessage")
                        {
                            findings.Add(MakeFinding("WEBAPI_HTTPREQUESTMESSAGE", p.Name, doc, param.GetLocation(), opt));
                        }
                    }

                    // Web API HttpResponseMessage return type
                    foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                    {
                        var returnType = method.ReturnType.ToString();
                        if (returnType == "HttpResponseMessage" || returnType == "System.Net.Http.HttpResponseMessage" ||
                            returnType == "Task<HttpResponseMessage>")
                        {
                            findings.Add(MakeFinding("WEBAPI_HTTPRESPONSEMESSAGE", p.Name, doc, method.ReturnType.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: Razor View Helpers ----

                    // Note: These are typically in .cshtml files, but sometimes referenced in .cs
                    // The main detection happens via file scanning, but we catch code references here

                    // Check for Styles.Render / Scripts.Render in string literals (often in layout code)
                    foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
                    {
                        var token = literal.Token.ValueText;
                        if (token.Contains("Styles.Render") || token.Contains("@Styles.Render"))
                        {
                            findings.Add(MakeFinding("RAZOR_STYLES_RENDER", p.Name, doc, literal.GetLocation(), opt));
                        }
                        if (token.Contains("Scripts.Render") || token.Contains("@Scripts.Render"))
                        {
                            findings.Add(MakeFinding("RAZOR_SCRIPTS_RENDER", p.Name, doc, literal.GetLocation(), opt));
                        }
                    }

                    // ---- Web Forms (residual patterns) ----
                    // NOTE: WebForms base type detection (Page, UserControl, WebControl, MasterPage)
                    // is handled by the early bail-out above, which also suppresses non-WebForms
                    // detectors for those files. The detectors below catch WebForms patterns
                    // in files that DON'T directly inherit from a WebForms type (edge cases).

                    // ViewState usage (in non-WebForms-class files)
                    foreach (var elem in root.DescendantNodes().OfType<ElementAccessExpressionSyntax>())
                    {
                        var exprText = elem.Expression.ToString();
                        if (exprText == "ViewState" || exprText == "this.ViewState")
                            findings.Add(MakeFinding("WEBFORMS_VIEWSTATE", p.Name, doc, elem.GetLocation(), opt));
                    }

                    // UpdatePanel (in non-WebForms-class files, e.g. helper utilities)
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "UpdatePanel" || name == "ScriptManager" || name == "UpdateProgress")
                            findings.Add(MakeFinding("WEBFORMS_UPDATEPANEL", p.Name, doc, id.GetLocation(), opt));
                    }

                    // ---- NEW DETECTORS: Global.asax / HTTP Modules ----

                    // HttpApplication (Global.asax base)
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "HttpApplication" || typeName == "System.Web.HttpApplication")
                        {
                            findings.Add(MakeFinding("GLOBAL_ASAX", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // IHttpModule implementation
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "IHttpModule" || typeName == "System.Web.IHttpModule")
                        {
                            findings.Add(MakeFinding("HTTP_MODULE", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // IHttpHandler implementation
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "IHttpHandler" || typeName == "System.Web.IHttpHandler")
                        {
                            findings.Add(MakeFinding("HTTP_HANDLER", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: Bundling ----

                    // BundleConfig / ScriptBundle / StyleBundle
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "BundleConfig" || name == "ScriptBundle" || name == "StyleBundle" || name == "BundleTable")
                            findings.Add(MakeFinding("BUNDLE_CONFIG", p.Name, doc, id.GetLocation(), opt));
                    }

                    // ---- NEW DETECTORS: Binary Serialization ----

                    // BinaryFormatter (security risk, disabled in .NET 5+)
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "BinaryFormatter")
                            findings.Add(MakeFinding("BINARY_FORMATTER", p.Name, doc, id.GetLocation(), opt));
                    }

                    // ---- NEW DETECTORS: Thread.Abort ----

                    // Thread.Abort (throws PlatformNotSupportedException in .NET Core)
                    foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invoc.Expression is MemberAccessExpressionSyntax call)
                        {
                            var txt = call.Name.Identifier.ValueText;
                            if (txt == "Abort" && call.Expression.ToString().Contains("Thread"))
                            {
                                findings.Add(MakeFinding("THREAD_ABORT", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // ---- NEW DETECTORS: .NET Remoting ----

                    // MarshalByRefObject inheritance (used for Remoting)
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "MarshalByRefObject" || typeName == "System.MarshalByRefObject")
                        {
                            findings.Add(MakeFinding("REMOTING_MARSHAL", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: AppDomain ----

                    // AppDomain.CreateDomain (not supported in .NET Core)
                    foreach (var invoc in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invoc.Expression is MemberAccessExpressionSyntax call)
                        {
                            var txt = call.ToString();
                            if (txt == "AppDomain.CreateDomain" || txt.EndsWith(".CreateDomain", StringComparison.Ordinal))
                            {
                                findings.Add(MakeFinding("APPDOMAIN_CREATE", p.Name, doc, invoc.GetLocation(), opt));
                            }
                        }
                    }

                    // ---- NEW DETECTORS: Windows Registry ----

                    // Registry access (Windows-only)
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var t = ma.ToString();
                        if (t.StartsWith("Registry.", StringComparison.Ordinal) ||
                            t.StartsWith("Microsoft.Win32.Registry.", StringComparison.Ordinal) ||
                            t.StartsWith("RegistryKey.", StringComparison.Ordinal))
                        {
                            findings.Add(MakeFinding("REGISTRY_ACCESS", p.Name, doc, ma.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: System.Drawing ----

                    // System.Drawing (not cross-platform without special packages)
                    foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                    {
                        var ns = u.Name?.ToString();
                        if (ns == "System.Drawing" || ns?.StartsWith("System.Drawing.", StringComparison.Ordinal) == true)
                        {
                            findings.Add(MakeFinding("SYSTEM_DRAWING", p.Name, doc, u.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: System.Web Specific APIs ----

                    // HttpUtility (HtmlEncode, UrlEncode, ParseQueryString, etc.)
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var expr = ma.Expression.ToString();
                        if (expr == "HttpUtility" || expr == "System.Web.HttpUtility")
                        {
                            findings.Add(MakeFinding("WEB_HTTP_UTILITY", p.Name, doc, ma.GetLocation(), opt));
                        }
                    }

                    // HttpCookie type usage
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "HttpCookie" || name == "HttpCookieCollection")
                        {
                            // Exclude using directives (caught by SYSTEM_WEB_USING)
                            if (id.Parent is not UsingDirectiveSyntax)
                                findings.Add(MakeFinding("WEB_HTTP_COOKIE", p.Name, doc, id.GetLocation(), opt));
                        }
                    }

                    // HttpException (not available in ASP.NET Core)
                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "HttpException")
                        {
                            if (id.Parent is not UsingDirectiveSyntax)
                                findings.Add(MakeFinding("WEB_HTTP_EXCEPTION", p.Name, doc, id.GetLocation(), opt));
                        }
                    }

                    // HostingEnvironment static usage (MapPath, ApplicationPhysicalPath, etc.)
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var expr = ma.Expression.ToString();
                        if (expr == "HostingEnvironment" || expr == "System.Web.Hosting.HostingEnvironment")
                        {
                            findings.Add(MakeFinding("WEB_HOSTING_ENVIRONMENT", p.Name, doc, ma.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: OutputCache ----

                    // [OutputCache] attribute (MVC 5 / Web Forms)
                    foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        var attrName = attr.Name.ToString();
                        if (attrName == "OutputCache" || attrName == "OutputCacheAttribute" ||
                            attrName == "System.Web.Mvc.OutputCache" || attrName == "System.Web.Mvc.OutputCacheAttribute")
                        {
                            findings.Add(MakeFinding("MVC_OUTPUT_CACHE", p.Name, doc, attr.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: Custom Configuration Sections ----

                    // ConfigurationSection / ConfigurationElement inheritance
                    foreach (var baseType in root.DescendantNodes().OfType<BaseTypeSyntax>())
                    {
                        var typeName = baseType.Type.ToString();
                        if (typeName == "ConfigurationSection" || typeName == "System.Configuration.ConfigurationSection" ||
                            typeName == "ConfigurationElement" || typeName == "System.Configuration.ConfigurationElement" ||
                            typeName == "ConfigurationElementCollection" || typeName == "System.Configuration.ConfigurationElementCollection")
                        {
                            findings.Add(MakeFinding("CFG_CUSTOM_SECTION", p.Name, doc, baseType.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: SmtpClient (obsolete in .NET 6+) ----

                    foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        var name = id.Identifier.ValueText;
                        if (name == "SmtpClient")
                        {
                            // Only flag in object creation or variable/parameter declarations, not arbitrary references
                            var parent = id.Parent;
                            bool isUsage = parent is ObjectCreationExpressionSyntax ||
                                           parent is VariableDeclarationSyntax ||
                                           (parent is TypeSyntax && parent.Parent is ParameterSyntax);
                            if (isUsage)
                            {
                                findings.Add(MakeFinding("SMTP_CLIENT", p.Name, doc, id.GetLocation(), opt));
                            }
                        }
                    }

                    // ---- NEW DETECTORS: System.Runtime.Caching ----

                    foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                    {
                        var ns = u.Name?.ToString();
                        if (ns == "System.Runtime.Caching" || ns?.StartsWith("System.Runtime.Caching.", StringComparison.Ordinal) == true)
                        {
                            findings.Add(MakeFinding("RUNTIME_CACHING", p.Name, doc, u.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: OWIN/Katana ----

                    // IAppBuilder parameter or usage (OWIN startup)
                    foreach (var param in root.DescendantNodes().OfType<ParameterSyntax>())
                    {
                        var typeName = param.Type?.ToString();
                        if (typeName == "IAppBuilder" || typeName == "Owin.IAppBuilder")
                        {
                            findings.Add(MakeFinding("OWIN_MIDDLEWARE", p.Name, doc, param.GetLocation(), opt));
                        }
                    }
                    // Also detect via using directives
                    foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                    {
                        var ns = u.Name?.ToString();
                        if (ns == "Owin" || ns == "Microsoft.Owin" || ns?.StartsWith("Microsoft.Owin.", StringComparison.Ordinal) == true)
                        {
                            findings.Add(MakeFinding("OWIN_MIDDLEWARE", p.Name, doc, u.GetLocation(), opt));
                        }
                    }

                    // ---- NEW DETECTORS: System.Web direct usage ----

                    // System.Web namespace usage (general indicator)
                    foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                    {
                        var ns = u.Name?.ToString();
                        if (ns == "System.Web" || ns == "System.Web.UI" || ns == "System.Web.Mvc")
                        {
                            findings.Add(MakeFinding("SYSTEM_WEB_USING", p.Name, doc, u.GetLocation(), opt));
                        }
                    }

                    processed++;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Detector error in project '{p.Name}', doc '{doc.Name}': {ex.Message}");
                    ErrorSink.Add("Detectors", "Warning", $"Doc scan error: {ex.Message}", project: p.Name, document: doc.Name);
                }
            }

            // ---- NHibernate .hbm.xml mapping files (outside document loop — not C# sources) ----
            if (p.FilePath != null)
            {
                var projDir = Path.GetDirectoryName(p.FilePath);
                if (projDir != null && Directory.Exists(projDir))
                {
                    try
                    {
                        foreach (var hbm in Directory.EnumerateFiles(projDir, "*.hbm.xml", SearchOption.AllDirectories))
                        {
                            if (PathFilters.IsGeneratedOrBuildArtifact(hbm)) continue;
                            findings.Add(MakeFileFinding("NHIBERNATE_MAPPING", p.Name, hbm, opt));
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Detectors] Error scanning for .hbm.xml in '{p.Name}': {ex.Message}");
                    }
                }
            }

            return findings;
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout, string label)
        {
            using var cts = new CancellationTokenSource();
            var delay = Task.Delay(timeout, cts.Token);
            var finished = await Task.WhenAny(task, delay);
            if (finished == delay)
                throw new TimeoutException($"{label} exceeded {timeout.TotalSeconds:n0}s");
            cts.Cancel();
            return await task;
        }

        private static Finding MakeFinding(string id, string project, Document doc, Location loc, DetectorOptions opt)
        {
            var linePos = loc.GetLineSpan().StartLinePosition;
            var file = doc.FilePath ?? "";

            string snippet = "";
            if (!opt.StripSnippets && loc.SourceSpan.Length < 2048)
            {
                // Micro-perf: slice from SourceText instead of materializing the whole file string
                var sourceText = loc.SourceTree?.GetText();
                if (sourceText is not null)
                {
                    var span = loc.SourceSpan;
                    var start = Math.Max(0, span.Start - 60);
                    var end = Math.Min(sourceText.Length, span.End + 60);
                    var len = Math.Max(0, end - start);
                    snippet = len > 0
                        ? sourceText.ToString(new Microsoft.CodeAnalysis.Text.TextSpan(start, len))
                        : "";
                }
            }

            var redactedFile = file;
            if (opt.RedactPaths)
            {
                if (opt.Salt is not null)
                {
                    redactedFile = Redactor.HashPathDeterministic(file, opt.Salt);
                }
                else
                {
                    redactedFile = Sha256Short(file); // fallback, deterministic per file
                }
            }

            // Get metadata from RuleMetadata registry
            var ruleInfo = RuleMetadata.Get(id);

#pragma warning disable CS0618 // EffortHours is obsolete but kept for JSON output compatibility
            return new Finding
            {
                Id = id,
                Project = project,
                File = redactedFile,
                Line = linePos.Line + 1,
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "info"
                },
                Snippet = opt.StripSnippets ? "" : snippet,
                EffortHours = (int)Math.Ceiling(ruleInfo?.FirstInstanceHours ?? 1m),
                Category = ruleInfo?.Category ?? "General",
                MigrationPath = ruleInfo?.MigrationPath ?? "Review and update for .NET Core compatibility."
            };
#pragma warning restore CS0618
        }

        /// <summary>Creates a Finding for a file-level detection (no Roslyn source location).</summary>
        private static Finding MakeFileFinding(string id, string project, string filePath, DetectorOptions opt)
        {
            var displayPath = filePath;
            if (opt.RedactPaths)
            {
                displayPath = opt.Salt is not null
                    ? Redactor.HashPathDeterministic(filePath, opt.Salt)
                    : Sha256Short(filePath);
            }

            var ruleInfo = RuleMetadata.Get(id);

#pragma warning disable CS0618
            return new Finding
            {
                Id = id,
                Project = project,
                File = displayPath,
                Line = 0,
                Severity = ruleInfo?.Severity switch
                {
                    Model.Severity.High => "high",
                    Model.Severity.Medium => "medium",
                    _ => "info"
                },
                Snippet = "",
                EffortHours = (int)Math.Ceiling(ruleInfo?.FirstInstanceHours ?? 1m),
                Category = ruleInfo?.Category ?? "General",
                MigrationPath = ruleInfo?.MigrationPath ?? "Review and update for .NET Core compatibility."
            };
#pragma warning restore CS0618
        }

        private static string Sha256Short(string input)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
            return Convert.ToHexString(bytes)[..16];
        }
    }
}
