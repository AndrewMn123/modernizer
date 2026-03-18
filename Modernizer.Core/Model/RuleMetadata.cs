namespace Modernizer.Core.Model;

/// <summary>
/// Defines how effort should be counted for a rule.
/// </summary>
public enum EffortScope
{
    /// <summary>Count effort for each occurrence (default).</summary>
    Instance,
    
    /// <summary>Count effort once per file, regardless of occurrences.</summary>
    File,
    
    /// <summary>Count effort once per project, regardless of occurrences.</summary>
    Project,
    
    /// <summary>Count effort once per solution, regardless of occurrences.</summary>
    Solution
}

/// <summary>
/// Complexity tier affecting how quickly incremental work speeds up.
/// Used in the diminishing returns effort calculation model.
/// </summary>
public enum RuleComplexity
{
    /// <summary>Simple find-replace patterns. Fastest speedup (0.25x after tier 2).</summary>
    Simple,
    
    /// <summary>Context-aware changes. Normal speedup (0.5x after tier 2). Default.</summary>
    Moderate,
    
    /// <summary>Architectural changes. Minimal speedup (0.75x after tier 2).</summary>
    Complex
}

/// <summary>
/// Metadata for a single detection rule including effort estimation and migration guidance.
/// Uses a diminishing returns model: first instance takes longer (learning + setup),
/// subsequent instances leverage that work and take less time.
/// </summary>
public sealed class RuleInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Category { get; init; }
    public required Severity Severity { get; init; }
    
    /// <summary>
    /// Hours for the first occurrence of this pattern.
    /// Includes learning curve, setup, and establishing the migration pattern.
    /// </summary>
    public required decimal FirstInstanceHours { get; init; }
    
    /// <summary>
    /// Hours for each additional occurrence after the first.
    /// Reduced because subsequent instances leverage the work done on the first.
    /// </summary>
    public required decimal IncrementalHours { get; init; }
    
    /// <summary>
    /// Complexity tier affecting how quickly incremental work speeds up across tiers.
    /// Simple patterns get faster quickly; complex patterns maintain higher effort.
    /// </summary>
    public RuleComplexity Complexity { get; init; } = RuleComplexity.Moderate;
    
    /// <summary>
    /// How effort should be counted: per instance, file, project, or solution.
    /// Default is Instance (count each occurrence).
    /// </summary>
    public EffortScope EffortScope { get; init; } = EffortScope.Instance;
    
    /// <summary>Brief guidance on how to migrate this pattern.</summary>
    public required string MigrationPath { get; init; }
    
    /// <summary>Link to relevant documentation (optional).</summary>
    public string? DocUrl { get; init; }
    
    /// <summary>
    /// When true, this pattern cannot be incrementally migrated and requires a full rewrite.
    /// Findings are shown in the report but excluded from effort calculations.
    /// Examples: Web Forms patterns (ASPX, ViewState, code-behind, custom controls).
    /// </summary>
    public bool RequiresRewrite { get; init; } = false;
    
    // Legacy property for backward compatibility (returns FirstInstanceHours as int)
    [Obsolete("Use FirstInstanceHours and IncrementalHours for accurate estimation")]
    public int EffortHours => (int)Math.Ceiling(FirstInstanceHours);
}

public enum Severity
{
    Info,
    Medium,
    High
}

/// <summary>
/// Central registry of all detection rules with effort estimates and migration guidance.
/// This is the source of truth for rule metadata throughout the application.
/// 
/// Effort Model: Diminishing Returns
/// ---------------------------------
/// Total = FirstInstanceHours + Tiered(IncrementalHours × remaining instances)
/// 
/// Tiers reduce incremental cost as volume increases:
/// - Tier 1 (instances 2-5): Full incremental rate
/// - Tier 2 (instances 6-20): Reduced rate based on complexity
/// - Tier 3 (instances 21+): Minimal marginal cost
/// </summary>
public static class RuleMetadata
{
    private static readonly Dictionary<string, RuleInfo> _rules = new(StringComparer.OrdinalIgnoreCase);

    static RuleMetadata()
    {
        // ===== WEB / ASP.NET PATTERNS =====
        
        Register(new RuleInfo
        {
            Id = "WEB_HTTP_CONTEXT_CURRENT",
            Name = "HttpContext.Current Usage",
            Description = "Direct access to HttpContext.Current is not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 2m,      // DI setup, accessor pattern (familiar to most devs)
            IncrementalHours = 0.3m,      // Each file: add IHttpContextAccessor field + constructor param + replace contextual references
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Inject IHttpContextAccessor via DI. Access context via _httpContextAccessor.HttpContext.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        Register(new RuleInfo
        {
            Id = "WEB_SERVER_MAPPATH",
            Name = "Server.MapPath Usage",
            Description = "Server.MapPath is not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,    // IWebHostEnvironment DI setup
            IncrementalHours = 0.25m,     // Each file: add DI injection + mechanical Path.Combine replacements
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // Multiple calls per file are one task (inject + replace all)
            MigrationPath = "Use IWebHostEnvironment.ContentRootPath or WebRootPath with Path.Combine().",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/web-host"
        });

        Register(new RuleInfo
        {
            Id = "WEB_SESSION_USAGE",
            Name = "ASP.NET Session State",
            Description = "HttpContext.Current.Session requires different configuration in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // Session middleware setup + serialization strategy (Core only stores strings/bytes)
            IncrementalHours = 0.4m,      // Each usage needs review but pattern is established
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Configure session in Startup.cs with AddSession()/UseSession(). Access via HttpContext.Session.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/app-state"
        });

        Register(new RuleInfo
        {
            Id = "WEB_RUNTIME_CACHE",
            Name = "HttpRuntime.Cache Usage",
            Description = "HttpRuntime.Cache is not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // IMemoryCache vs IDistributedCache decision, CacheDependency has no equivalent, DI setup
            IncrementalHours = 0.4m,      // Each cache usage needs migration
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Use IMemoryCache or IDistributedCache via dependency injection.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory"
        });

        Register(new RuleInfo
        {
            Id = "WEB_FILE_UPLOAD",
            Name = "Legacy File Upload API",
            Description = "HttpPostedFile/HttpPostedFileBase are replaced in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 2m,      // IFormFile pattern understanding
            IncrementalHours = 0.4m,      // Each upload handler file needs review
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // Multiple type references per file are same task
            MigrationPath = "Use IFormFile parameter in controller actions. Access via Request.Form.Files.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/models/file-uploads"
        });

        Register(new RuleInfo
        {
            Id = "WEB_FORMS_AUTH",
            Name = "FormsAuthentication Usage",
            Description = "FormsAuthentication is replaced by ASP.NET Core Identity or cookie authentication.",
            Category = "Security",
            Severity = Severity.High,
            FirstInstanceHours = 12m,     // Auth infrastructure (middleware setup, cookie config, DI)
            IncrementalHours = 0.2m,      // Each additional call site: SetAuthCookie→SignInAsync, SignOut→SignOutAsync
            Complexity = RuleComplexity.Simple, // After infra is set up, call-site swaps are mechanical
            EffortScope = EffortScope.Solution,
            MigrationPath = "Migrate to ASP.NET Core Identity or configure cookie authentication middleware.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/security/authentication/cookie"
        });

        Register(new RuleInfo
        {
            Id = "WEB_MEMBERSHIP",
            Name = "Membership API Usage",
            Description = "The legacy Membership API is not available in ASP.NET Core.",
            Category = "Security",
            Severity = Severity.High,
            FirstInstanceHours = 16m,     // Identity setup, database schema migration, DI config
            IncrementalHours = 0.3m,      // Each file: GetUser→FindByNameAsync, ValidateUser→PasswordSignInAsync
            Complexity = RuleComplexity.Simple, // After Identity is set up, each call site is a mechanical swap
            EffortScope = EffortScope.File,
            MigrationPath = "Migrate to ASP.NET Core Identity. Requires database schema migration.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity"
        });

        // ===== CONFIGURATION PATTERNS =====

        Register(new RuleInfo
        {
            Id = "CFG_APPSETTINGS_OR_CONNSTR",
            Name = "ConfigurationManager Usage",
            Description = "ConfigurationManager.AppSettings/ConnectionStrings use the legacy configuration system.",
            Category = "Configuration",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,      // Options pattern setup, IConfiguration DI
            IncrementalHours = 0.15m,     // Simple replaces once pattern known
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Use IConfiguration via DI. Access settings with GetSection() or bind to strongly-typed options.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/configuration"
        });

        // ===== ASYNC/THREADING PATTERNS =====

        Register(new RuleInfo
        {
            Id = "ASYNC_BLOCKING",
            Name = "Blocking on Async Code",
            Description = "Using .Result, .Wait(), or .GetAwaiter().GetResult() blocks thread pool threads. Not a migration blocker (deadlock risk is lower in .NET Core due to removed SynchronizationContext), but can cause thread starvation under load.",
            Category = "Async",
            Severity = Severity.Medium,
            FirstInstanceHours = 1.5m,    // Async is well understood by most teams
            IncrementalHours = 0.4m,      // Each blocking call may require async propagation
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Convert to async/await pattern. Make calling method async and await the task.",
            DocUrl = "https://learn.microsoft.com/en-us/archive/msdn-magazine/2015/july/async-programming-brownfield-async-development"
        });

        Register(new RuleInfo
        {
            Id = "THREAD_SLEEP_IN_ASYNC",
            Name = "Thread.Sleep in Async Context",
            Description = "Thread.Sleep blocks the thread. Use Task.Delay in async methods.",
            Category = "Async",
            Severity = Severity.Medium,
            FirstInstanceHours = 0.5m,    // Very simple concept
            IncrementalHours = 0.1m,      // Trivial replacement
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Replace Thread.Sleep(ms) with await Task.Delay(ms).",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.delay"
        });

        // ===== ENTITY FRAMEWORK =====

        Register(new RuleInfo
        {
            Id = "EF6_DBCONTEXT",
            Name = "Entity Framework 6 DbContext",
            Description = "System.Data.Entity.DbContext must be migrated to EF Core. " +
                          "Covers: DbContext class rewrite, OnModelCreating skeleton, EF Core package setup, " +
                          "DI registration, connection string migration, LINQ query compatibility review, and testing. " +
                          "Separate EntityTypeConfiguration<T> files are tracked by EF6_ENTITY_CONFIG.",
            Category = "Data Access",
            Severity = Severity.High,
            FirstInstanceHours = 8m,      // EF Core setup + first DbContext rewrite + query review + test
            IncrementalHours = 2m,        // Each additional context: class rewrite + query review + test
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Migrate to Microsoft.EntityFrameworkCore.DbContext. Update OnModelCreating, " +
                            "register via services.AddDbContext<T>(), review LINQ queries for EF Core compatibility.",
            DocUrl = "https://learn.microsoft.com/en-us/ef/core/porting/ef6"
        });

        Register(new RuleInfo
        {
            Id = "EF6_ENTITY_CONFIG",
            Name = "EF6 EntityTypeConfiguration",
            Description = "EntityTypeConfiguration<T> / ComplexTypeConfiguration<T> classes contain " +
                          "Fluent API model mappings that must be rewritten for EF Core. " +
                          "Each file needs: base class change to IEntityTypeConfiguration<T>, " +
                          "new Configure(EntityTypeBuilder<T>) method, and Fluent API syntax updates.",
            Category = "Data Access",
            Severity = Severity.Medium,
            FirstInstanceHours = 1m,      // Learn EF6→EF Core Fluent API differences, establish pattern
            IncrementalHours = 0.3m,      // Mechanical per-file: base class + method + API mapping
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace EntityTypeConfiguration<T> with IEntityTypeConfiguration<T>. " +
                            "Move configuration from constructor to Configure(EntityTypeBuilder<T> builder) method. " +
                            "Update Fluent API calls (HasRequired→HasOne, WillCascadeOnDelete→OnDelete, etc.).",
            DocUrl = "https://learn.microsoft.com/en-us/ef/efcore-and-ef6/porting/port-edmx#update-entity-type-configuration"
        });

        Register(new RuleInfo
        {
            Id = "LINQ_TO_SQL",
            Name = "LINQ to SQL DataContext",
            Description = "LINQ to SQL (System.Data.Linq) is not available in .NET Core and has no migration path — " +
                          "requires complete rewrite to EF Core. Harder than EF6 migration because LINQ to SQL's " +
                          "API, mapping model (attributes vs Fluent), and query behavior differ significantly from EF Core.",
            Category = "Data Access",
            Severity = Severity.High,
            FirstInstanceHours = 12m,     // Complete data layer rewrite: new DbContext, entity mappings, query rewrite
            IncrementalHours = 3m,        // Each additional DataContext is significant rewrite work
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Replace System.Data.Linq.DataContext with EF Core DbContext. " +
                            "Rewrite attribute-based mappings to Fluent API or data annotations. " +
                            "Rewrite LINQ queries — LINQ to SQL and EF Core have different query translation behaviors.",
            DocUrl = "https://learn.microsoft.com/en-us/ef/core/"
        });

        // ===== NHIBERNATE =====

        Register(new RuleInfo
        {
            Id = "NHIBERNATE_SESSION_FACTORY",
            Name = "NHibernate SessionFactory Configuration",
            Description = "NHibernate session factory configuration class containing BuildSessionFactory(), " +
                          "Fluently.Configure(), or new NHibernate.Cfg.Configuration(). Migration requires " +
                          "replacing NHibernate infrastructure with Entity Framework Core: create DbContext " +
                          "classes, configure DbContextOptions with DI, set up connection strings in appsettings.json.",
            Category = "Data Access",
            Severity = Severity.High,
            FirstInstanceHours = 12m,     // NHibernate config → EF Core: DbContext options, provider setup, connection config, DI registration
            IncrementalHours = 3m,        // Each additional factory: separate DbContext class, provider config, cache strategy
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Replace ISessionFactory with EF Core DbContext registered via " +
                            "services.AddDbContext<T>(). Migrate hibernate.cfg.xml / Fluently.Configure() " +
                            "to DbContextOptionsBuilder. Replace BuildSessionFactory() with DI registration.",
            DocUrl = "https://learn.microsoft.com/en-us/ef/core/"
        });

        Register(new RuleInfo
        {
            Id = "NHIBERNATE_REPOSITORY",
            Name = "NHibernate Repository / Data Access",
            Description = "Classes using NHibernate ISession for data access. Migration requires rewriting " +
                          "queries from NHibernate API (ISession.Get, ISession.Query, ICriteria, QueryOver) " +
                          "to Entity Framework Core LINQ queries and DbContext methods.",
            Category = "Data Access",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,      // Learn EF Core query equivalents for NHibernate patterns: ICriteria, QueryOver, HQL
            IncrementalHours = 0.5m,      // Each repository file: rewrite ctor injection ISession→DbContext, rewrite each query method
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace ISession with DbContext. Migrate ISession.Get<T>() → DbContext.Find<T>(), " +
                            "ISession.Save() → DbContext.Add(), HQL/Criteria/QueryOver → LINQ, " +
                            "ITransaction → SaveChangesAsync().",
            DocUrl = "https://learn.microsoft.com/en-us/ef/core/"
        });

        Register(new RuleInfo
        {
            Id = "NHIBERNATE_MAPPING",
            Name = "NHibernate Mapping (hbm.xml / FluentNHibernate ClassMap)",
            Description = "NHibernate mapping files (.hbm.xml) and FluentNHibernate ClassMap<T> classes " +
                          "must be rewritten as EF Core entity configurations (IEntityTypeConfiguration<T>) " +
                          "or data annotations.",
            Category = "Data Access",
            Severity = Severity.Medium,
            FirstInstanceHours = 1.5m,    // Learn EF Core Fluent API equivalents of NHibernate mappings
            IncrementalHours = 0.4m,      // Each mapping file: rewrite to IEntityTypeConfiguration<T>
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace .hbm.xml files with EF Core IEntityTypeConfiguration<T> classes. " +
                            "Convert FluentNHibernate ClassMap<T> to EF Core EntityTypeBuilder<T> Fluent API. " +
                            "Map NHibernate concepts (bag, set, component) to EF Core equivalents.",
            DocUrl = "https://learn.microsoft.com/en-us/ef/core/modeling/"
        });

        // ===== WCF PATTERNS =====

        Register(new RuleInfo
        {
            Id = "WCF_SERVICE_CONTRACT",
            Name = "WCF ServiceContract",
            Description = "WCF server-side hosting is not supported in .NET Core.",
            Category = "WCF",
            Severity = Severity.High,
            FirstInstanceHours = 16m,     // Architecture decision (gRPC/Web API/CoreWCF), infrastructure setup, security model
            IncrementalHours = 4m,        // Each service: controller/gRPC skeleton, DI, fault mapping, binding config, integration test
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.File, // 1 [ServiceContract] per file in practice; file-level migration unit
            MigrationPath = "Migrate to gRPC, ASP.NET Core Web API, or CoreWCF (community project).",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/porting/modernize-wcf-services"
        });

        Register(new RuleInfo
        {
            Id = "WCF_OPERATION_CONTRACT",
            Name = "WCF OperationContract",
            Description = "WCF operations must be migrated to a modern service framework.",
            Category = "WCF",
            Severity = Severity.High,
            FirstInstanceHours = 1m,      // First operation: learn DataContract→DTO mapping, OneWay/FaultContract mapping, first end-to-end verification
            IncrementalHours = 0.25m,     // Each additional: create method, map params/return, wire logic (capped at 8h/service)
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // Consistent with service-level migration; custom capping logic handles actual calculation
            MigrationPath = "Convert to gRPC service method, Web API controller action, or CoreWCF. Effort is amortized at the service level.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/porting/modernize-wcf-services"
        });

        Register(new RuleInfo
        {
            Id = "WCF_CHANNEL_FACTORY",
            Name = "WCF ChannelFactory",
            Description = "WCF client channel creation requires rework. No <system.serviceModel> config in .NET Core, many bindings unsupported, and server migration breaks contract interfaces.",
            Category = "WCF",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // Evaluate: keep WCF client packages vs replace with HttpClient/gRPC, config model redesign
            IncrementalHours = 1m,        // Each client file: replace channel creation, programmatic config, handle binding differences
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // All ChannelFactory usages in a client wrapper class migrated together
            MigrationPath = "Use System.ServiceModel.* client packages for .NET Core, or migrate to gRPC/HTTP client.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/additional-tools/wcf-web-service-reference-guide"
        });

        // ===== ASMX WEB SERVICES =====

        Register(new RuleInfo
        {
            Id = "ASMX_WEBMETHOD",
            Name = "ASMX WebMethod",
            Description = "ASMX web services are not supported in .NET Core.",
            Category = "Web Services",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,    // First method: learn SOAP param→[FromBody]/[FromQuery] mapping, return type→JSON conversion, first e2e test. Service-level setup tracked by ASMX_WEBSERVICE.
            IncrementalHours = 0.75m,     // Each method: decide HTTP verb, create action, map params, convert return type, handle SoapException, test (~45 min)
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance, // Per-method work — each [WebMethod] needs individual conversion
            MigrationPath = "Migrate to ASP.NET Core Web API controllers with [ApiController] attribute.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/"
        });

        Register(new RuleInfo
        {
            Id = "ASMX_WEBSERVICE",
            Name = "ASMX WebService Class",
            Description = "ASMX WebService base class is not available in .NET Core.",
            Category = "Web Services",
            Severity = Severity.High,
            FirstInstanceHours = 8m,      // SOAP→REST architecture, WSDL consumer impact, XML→JSON strategy, SoapHeaders→auth, first controller + test
            IncrementalHours = 2m,        // Each service: controller + REST route design from SOAP ops + service-specific serialization/auth + test
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // 1 WebService class per file
            MigrationPath = "Replace with ASP.NET Core ControllerBase. Implement REST endpoints.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/"
        });

        // ===== ASP.NET MVC 5 =====

        Register(new RuleInfo
        {
            Id = "MVC_CONTROLLER",
            Name = "MVC Controller Base Class",
            Description = "System.Web.Mvc.Controller must be migrated to Microsoft.AspNetCore.Mvc.Controller.",
            Category = "MVC",
            Severity = Severity.High,
            FirstInstanceHours = 4m,       // First controller: understand Core MVC differences, routing, DI patterns
            IncrementalHours = 0.5m,       // Residual per controller: namespace+base class swap, DI constructor, routing review (~30 min). Specific issues tracked by dedicated rules.
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Change base class to Microsoft.AspNetCore.Mvc.Controller. Update action result types and routing.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/mvc"
        });

        Register(new RuleInfo
        {
            Id = "MVC_ACTIONRESULT",
            Name = "MVC ActionResult Types",
            Description = "Legacy ActionResult types (JsonResult, ContentResult, etc.) have different APIs in ASP.NET Core.",
            Category = "MVC",
            Severity = Severity.Medium,
            FirstInstanceHours = 1.5m,     // Json() now uses System.Text.Json (silent behavior change), research serialization differences
            IncrementalHours = 0.2m,       // Each file: review return types, update patterns
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // Multiple type references per controller file are one task
            MigrationPath = "Update to ASP.NET Core equivalents. Json() now uses System.Text.Json by default.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/action-return-types"
        });

        Register(new RuleInfo
        {
            Id = "MVC_HTML_ACTION",
            Name = "Html.Action / Html.RenderAction",
            Description = "Html.Action and Html.RenderAction are not available in ASP.NET Core.",
            Category = "MVC",
            Severity = Severity.High,
            FirstInstanceHours = 2m,       // View-side update pattern; ViewComponent class creation tracked by MVC_CHILD_ACTION
            IncrementalHours = 0.02m,      // View-side find-replace: @Html.Action → @await Component.InvokeAsync()
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // All @Html.Action calls in a view file are one update pass
            MigrationPath = "Replace with View Components using @await Component.InvokeAsync().",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/view-components"
        });

        Register(new RuleInfo
        {
            Id = "MVC_CHILD_ACTION",
            Name = "ChildActionOnly Attribute",
            Description = "[ChildActionOnly] attribute is not available in ASP.NET Core.",
            Category = "MVC",
            Severity = Severity.High,
            FirstInstanceHours = 3m,       // Learn ViewComponent pattern + create first ViewComponent class + view + test
            IncrementalHours = 1m,         // Each child action: create ViewComponent class, view, model binding, test
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Convert child actions to View Components.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/view-components"
        });

        Register(new RuleInfo
        {
            Id = "MVC_FILTER_ATTRIBUTE",
            Name = "MVC Filter Attributes",
            Description = "Custom MVC filters (ActionFilterAttribute, etc.) need migration to ASP.NET Core filter system.",
            Category = "MVC",
            Severity = Severity.Medium,
            FirstInstanceHours = 3m,       // Filter pipeline significantly different: ordering, DI, async patterns
            IncrementalHours = 1m,         // Each filter: method signatures changed, HandleError→middleware, Authorize→policy-based
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Migrate to ASP.NET Core filters. IActionFilter, IAsyncActionFilter interfaces changed.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/controllers/filters"
        });

        Register(new RuleInfo
        {
            Id = "MVC_ANTIFORGERY",
            Name = "ValidateAntiForgeryToken Attribute",
            Description = "Anti-forgery validation works differently in ASP.NET Core.",
            Category = "MVC",
            Severity = Severity.Medium,
            FirstInstanceHours = 1.5m,     // Understand new anti-forgery system
            IncrementalHours = 0.15m,      // Each controller file: review which actions need token, consider [AutoValidateAntiforgeryToken]
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Update to ASP.NET Core anti-forgery. Consider [AutoValidateAntiforgeryToken] at controller level.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/security/anti-request-forgery"
        });

        // ===== ASP.NET WEB API 2 =====

        Register(new RuleInfo
        {
            Id = "WEBAPI_CONTROLLER",
            Name = "ApiController Base Class",
            Description = "System.Web.Http.ApiController must be migrated to ASP.NET Core.",
            Category = "Web API",
            Severity = Severity.High,
            FirstInstanceHours = 5m,       // WebApiConfig.cs removal, MediaTypeFormatters, CORS middleware, [ApiController] behavior, exception handling
            IncrementalHours = 0.75m,      // Residual per controller: base class + [ApiController] + DI + content negotiation review. Specific issues tracked by dedicated rules.
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Change to ControllerBase with [ApiController] attribute. Update routing and model binding.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/webapi"
        });

        Register(new RuleInfo
        {
            Id = "WEBAPI_IHTTPACTIONRESULT",
            Name = "IHttpActionResult Interface",
            Description = "IHttpActionResult is replaced by IActionResult in ASP.NET Core.",
            Category = "Web API",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,     // Understand ActionResult<T> typed pattern, Ok/NotFound/BadRequest helpers
            IncrementalHours = 0.2m,       // Each controller file: review all return types, update patterns
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // All return type changes in a controller file are one pass
            MigrationPath = "Replace with IActionResult or ActionResult<T>. Use Ok(), NotFound(), BadRequest() helpers.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/action-return-types"
        });

        Register(new RuleInfo
        {
            Id = "WEBAPI_FROMURI_FROMBODY",
            Name = "FromUri / FromBody Attributes",
            Description = "[FromUri] is replaced by [FromQuery] in ASP.NET Core. [FromBody] behavior changed.",
            Category = "Web API",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,     // [ApiController] silently changes binding inference — most dangerous Web API behavioral change, can break APIs
            IncrementalHours = 0.2m,       // Each controller file: review all parameter bindings, verify inference behavior
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // Review all parameter bindings in a controller as one pass
            MigrationPath = "Replace [FromUri] with [FromQuery]. [FromBody] is now inferred for complex types with [ApiController].",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/#binding-source-parameter-inference"
        });

        Register(new RuleInfo
        {
            Id = "WEBAPI_ROUTEPREFIX",
            Name = "RoutePrefix Attribute",
            Description = "[RoutePrefix] is not available in ASP.NET Core. Use [Route] on controller.",
            Category = "Web API",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,     // Routing architecture review, WebApiConfig.cs convention routes → attribute routing
            IncrementalHours = 0.15m,      // Each controller file: rename attribute, verify route template
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File, // One routing review per controller file
            MigrationPath = "Move route prefix to [Route] attribute on the controller class.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/controllers/routing"
        });

        Register(new RuleInfo
        {
            Id = "WEBAPI_HTTPREQUESTMESSAGE",
            Name = "HttpRequestMessage Parameter",
            Description = "HttpRequestMessage as action parameter is not supported in ASP.NET Core.",
            Category = "Web API",
            Severity = Severity.High,
            FirstInstanceHours = 2m,       // Understand how to access raw request via HttpContext.Request
            IncrementalHours = 0.4m,       // Each controller file: analyze what action does with raw message, replace with HttpRequest/model binding
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // All raw message parameters in a controller reviewed together
            MigrationPath = "Use HttpContext, HttpRequest, or specific model binding instead.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/webapi"
        });

        Register(new RuleInfo
        {
            Id = "WEBAPI_HTTPRESPONSEMESSAGE",
            Name = "HttpResponseMessage Return Type",
            Description = "Returning HttpResponseMessage requires different handling in ASP.NET Core.",
            Category = "Web API",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,       // Understand IActionResult patterns for manual response construction (headers, status, content)
            IncrementalHours = 0.3m,       // Each controller file: replace response construction with IActionResult, review headers/content
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File, // All HttpResponseMessage methods in a controller migrated together
            MigrationPath = "Return IActionResult or ActionResult<T> instead. Use Results class for minimal APIs.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/web-api/action-return-types"
        });

        // ===== RAZOR VIEW HELPERS =====

        Register(new RuleInfo
        {
            Id = "RAZOR_STYLES_RENDER",
            Name = "Styles.Render Bundle Helper",
            Description = "@Styles.Render() bundling helper is not available in ASP.NET Core.",
            Category = "Razor",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,       // Set up new bundling approach
            IncrementalHours = 0.15m,      // Each usage
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Use LibMan, WebOptimizer, or build-time bundling (webpack/esbuild). Replace with <link> tags.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/client-side/bundling-and-minification"
        });

        Register(new RuleInfo
        {
            Id = "RAZOR_SCRIPTS_RENDER",
            Name = "Scripts.Render Bundle Helper",
            Description = "@Scripts.Render() bundling helper is not available in ASP.NET Core.",
            Category = "Razor",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,       // Set up new bundling approach
            IncrementalHours = 0.15m,      // Each usage
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Use LibMan, WebOptimizer, or build-time bundling. Replace with <script> tags.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/client-side/bundling-and-minification"
        });

        Register(new RuleInfo
        {
            Id = "RAZOR_SECTION",
            Name = "RenderSection Usage",
            Description = "@RenderSection() syntax is similar but has subtle differences in ASP.NET Core.",
            Category = "Razor",
            Severity = Severity.Info,
            FirstInstanceHours = 0.5m,
            IncrementalHours = 0.1m,
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Review section definitions. Syntax is similar but verify required parameter behavior.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/layout#sections"
        });

        Register(new RuleInfo
        {
            Id = "RAZOR_HTML_HELPERS",
            Name = "Html Helper Methods",
            Description = "Most @Html helpers (TextBoxFor, EditorFor, etc.) work in ASP.NET Core. " +
                          "Tag Helper migration is optional. Breaking helpers (Html.Action) have dedicated rules.",
            Category = "Razor",
            Severity = Severity.Info,
            FirstInstanceHours = 1m,       // One-time: verify helpers work, add Tag Helper imports
            IncrementalHours = 0.05m,      // Quick verification per file — most work out of the box
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Most helpers work as-is. Optionally migrate to Tag Helpers: Html.BeginForm → <form asp-action>.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/tag-helpers/intro"
        });

        Register(new RuleInfo
        {
            Id = "RAZOR_ANTIFORGERYTOKEN",
            Name = "Html.AntiForgeryToken Helper",
            Description = "@Html.AntiForgeryToken() should be replaced with Tag Helper in ASP.NET Core.",
            Category = "Razor",
            Severity = Severity.Medium,
            FirstInstanceHours = 0.5m,
            IncrementalHours = 0.1m,
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Use <form asp-antiforgery=\"true\"> or @Html.AntiForgeryToken() (still works but Tag Helper preferred).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/security/anti-request-forgery"
        });

        // ===== ASP.NET WEB FORMS =====
        // NOTE: Web Forms patterns require a complete rewrite to Blazor, Razor Pages, or MVC.
        // They cannot be incrementally migrated and are excluded from effort calculations.
        // They remain in the findings list to document the full scope of legacy code.

        Register(new RuleInfo
        {
            Id = "WEBFORMS_VIEWSTATE",
            Name = "ViewState Usage",
            Description = "ViewState is a Web Forms concept not available in ASP.NET Core.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Redesign using client-side state (React/Blazor) or server-side session/cache.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/blazor/"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_CODEBEHIND",
            Name = "ASPX Code-Behind",
            Description = "Web Forms .aspx.cs code-behind files require complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Migrate to Razor Pages, MVC controllers, or Blazor components.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/razor-pages/"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_PAGE_BASE",
            Name = "System.Web.UI.Page Base Class",
            Description = "Web Forms Page class is not available in ASP.NET Core.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Migrate to Razor Pages (PageModel) or MVC (Controller).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/razor-pages/"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_USERCONTROL",
            Name = "UserControl Base Class",
            Description = "Web Forms UserControl (.ascx) is not available in ASP.NET Core.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Razor partial views, View Components, or Blazor components.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/view-components"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_WEBCONTROL",
            Name = "Custom WebControl",
            Description = "Custom server controls inheriting from WebControl require complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Blazor components, Tag Helpers, or View Components.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/tag-helpers/intro"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_MASTERPAGE",
            Name = "MasterPage Usage",
            Description = "Web Forms Master Pages are not available in ASP.NET Core.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Razor Layout pages (_Layout.cshtml).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/layout"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_UPDATEPANEL",
            Name = "UpdatePanel / AJAX Extensions",
            Description = "Web Forms UpdatePanel and AJAX server controls require complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Use Blazor components with SignalR, or JavaScript SPA frameworks.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/blazor/"
        });

        // File-based Web Forms detection (actual .aspx, .ascx, .master files)
        Register(new RuleInfo
        {
            Id = "WEBFORMS_ASPX_FILE",
            Name = "ASPX Page File",
            Description = "Web Forms .aspx page file that requires complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Razor Page (.cshtml), MVC View, or Blazor component.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/razor-pages/"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_ASCX_FILE",
            Name = "ASCX User Control File",
            Description = "Web Forms .ascx user control file that requires complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Razor partial view, View Component, or Blazor component.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/view-components"
        });

        Register(new RuleInfo
        {
            Id = "WEBFORMS_MASTER_FILE",
            Name = "Master Page File",
            Description = "Web Forms .master page file that requires complete rewrite.",
            Category = "Web Forms",
            Severity = Severity.High,
            FirstInstanceHours = 0m,       // Excluded from estimate - requires rewrite
            IncrementalHours = 0m,         // Excluded from estimate - requires rewrite
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            RequiresRewrite = true,
            MigrationPath = "Requires rewrite: Convert to Razor Layout page (_Layout.cshtml).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/mvc/views/layout"
        });

        // ===== GLOBAL.ASAX / HTTP MODULES =====

        Register(new RuleInfo
        {
            Id = "GLOBAL_ASAX",
            Name = "Global.asax / HttpApplication",
            Description = "Global.asax application events must be migrated to middleware.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // Middleware pipeline understanding
            IncrementalHours = 0.75m,     // Usually one per project anyway
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Project,
            MigrationPath = "Move startup logic to Program.cs/Startup.cs. Convert events to middleware.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        Register(new RuleInfo
        {
            Id = "HTTP_MODULE",
            Name = "IHttpModule Implementation",
            Description = "HTTP Modules must be converted to ASP.NET Core middleware.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 4m,      // Middleware pattern learning
            IncrementalHours = 1.5m,      // Each module is unique
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Rewrite as middleware class with InvokeAsync method. Register in pipeline.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        Register(new RuleInfo
        {
            Id = "HTTP_HANDLER",
            Name = "IHttpHandler Implementation",
            Description = "HTTP Handlers must be converted to ASP.NET Core middleware or endpoints.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // Simpler than modules
            IncrementalHours = 1m,        // Each handler conversion
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Convert to middleware or minimal API endpoint.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        // web.config handler/module registrations (visibility only, no effort — real work is in class rewrite)

        Register(new RuleInfo
        {
            Id = "HTTP_MODULE_CONFIG",
            Name = "HTTP Module Registration (web.config)",
            Description = "Module registered in web.config httpModules/modules section. Registration is removed during migration; the real work is rewriting the module class (see HTTP_MODULE).",
            Category = "ASP.NET",
            Severity = Severity.Info,
            FirstInstanceHours = 0m,
            IncrementalHours = 0m,
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Remove web.config registration. Module class migrated separately as middleware (see HTTP_MODULE).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        Register(new RuleInfo
        {
            Id = "HTTP_HANDLER_CONFIG",
            Name = "HTTP Handler Registration (web.config)",
            Description = "Handler registered in web.config httpHandlers/handlers section. Registration is removed during migration; the real work is rewriting the handler class (see HTTP_HANDLER).",
            Category = "ASP.NET",
            Severity = Severity.Info,
            FirstInstanceHours = 0m,
            IncrementalHours = 0m,
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Remove web.config registration. Handler class migrated separately as middleware or endpoint (see HTTP_HANDLER).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules"
        });

        // ===== BUNDLING/MINIFICATION =====

        Register(new RuleInfo
        {
            Id = "BUNDLE_CONFIG",
            Name = "BundleConfig / ScriptBundle",
            Description = "System.Web.Optimization bundling is not available in ASP.NET Core.",
            Category = "Assets",
            Severity = Severity.Medium,
            FirstInstanceHours = 3m,      // Build tooling decision and setup
            IncrementalHours = 0.4m,      // Additional bundle definitions
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Project,
            MigrationPath = "Use WebOptimizer, LibMan, or build-time bundling (webpack/esbuild).",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/client-side/bundling-and-minification"
        });

        // ===== SERIALIZATION =====

        Register(new RuleInfo
        {
            Id = "BINARY_FORMATTER",
            Name = "BinaryFormatter Usage",
            Description = "BinaryFormatter is obsolete and disabled by default in .NET 5+ due to security vulnerabilities.",
            Category = "Serialization",
            Severity = Severity.High,
            FirstInstanceHours = 6m,      // Serialization strategy, potential data migration
            IncrementalHours = 1.5m,      // Each usage needs analysis
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Migrate to System.Text.Json, MessagePack, or Protobuf. If data is persisted, plan data migration.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/standard/serialization/binaryformatter-security-guide"
        });

        // ===== THREADING =====

        Register(new RuleInfo
        {
            Id = "THREAD_ABORT",
            Name = "Thread.Abort Usage",
            Description = "Thread.Abort() throws PlatformNotSupportedException in .NET Core.",
            Category = "Threading",
            Severity = Severity.High,
            FirstInstanceHours = 3m,      // CancellationToken pattern understanding
            IncrementalHours = 0.75m,     // Each abort needs cooperative cancellation
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Use CancellationToken for cooperative cancellation. Refactor to check cancellation periodically.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/5.0/thread-abort-obsolete"
        });

        // ===== REMOTING =====

        Register(new RuleInfo
        {
            Id = "REMOTING_MARSHAL",
            Name = "MarshalByRefObject Usage",
            Description = ".NET Remoting (MarshalByRefObject) is not supported in .NET Core.",
            Category = "Remoting",
            Severity = Severity.High,
            FirstInstanceHours = 16m,     // Major architectural change: design replacement (gRPC/HTTP/etc.)
            IncrementalHours = 1m,        // Each class: remove MBRO inheritance, update serialization/proxying
            Complexity = RuleComplexity.Complex,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Migrate to gRPC, Web API, SignalR, or message queues. This requires significant architectural changes.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/porting/net-framework-tech-unavailable"
        });

        // ===== APPDOMAIN =====

        Register(new RuleInfo
        {
            Id = "APPDOMAIN_CREATE",
            Name = "AppDomain.CreateDomain Usage",
            Description = "Creating AppDomains is not supported in .NET Core. Only a single AppDomain exists.",
            Category = "Runtime",
            Severity = Severity.High,
            FirstInstanceHours = 12m,     // Significant redesign: choose AssemblyLoadContext or process isolation
            IncrementalHours = 0.75m,     // Each call site: remove CreateDomain, apply new isolation pattern
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Use AssemblyLoadContext for assembly isolation, or separate processes for full isolation.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/porting/net-framework-tech-unavailable"
        });

        // ===== PLATFORM-SPECIFIC =====

        Register(new RuleInfo
        {
            Id = "REGISTRY_ACCESS",
            Name = "Windows Registry Access",
            Description = "Registry access only works on Windows. Cross-platform apps need alternative storage.",
            Category = "Platform",
            Severity = Severity.Medium,
            FirstInstanceHours = 1.5m,    // Configuration alternative setup
            IncrementalHours = 0.25m,     // Simple replacements
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Use configuration files, environment variables, or IConfiguration with appropriate providers.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/extensions/configuration"
        });

        Register(new RuleInfo
        {
            Id = "SYSTEM_DRAWING",
            Name = "System.Drawing Usage",
            Description = "System.Drawing relies on GDI+ (Windows-only). On .NET Core, add the System.Drawing.Common NuGet " +
                          "package — works on Windows with no code changes. Cross-platform (Linux/containers) requires " +
                          "migration to ImageSharp, SkiaSharp, or similar. " +
                          "NOTE: When used alongside third-party frameworks (reporting, charting, PDF generation), " +
                          "the framework's .NET Core compatibility is the real migration driver, not System.Drawing itself.",
            Category = "Platform",
            Severity = Severity.Medium,
            FirstInstanceHours = 1m,      // Add System.Drawing.Common NuGet + verify it compiles/runs
            IncrementalHours = 0.1m,      // Quick verification per file — no code changes needed for Windows target
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Windows-only: add System.Drawing.Common NuGet package (near-zero effort). " +
                            "Cross-platform: migrate to ImageSharp or SkiaSharp (significant effort). " +
                            "Third-party context (ActiveReports, SSRS, etc.): effort depends on that framework's .NET Core support.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/6.0/system-drawing-common-windows-only"
        });

        // ===== SYSTEM.WEB SPECIFIC APIS =====
        // These capture commonly-used System.Web types that are NOT in ASP.NET Core
        // and were previously only caught by the broad SYSTEM_WEB_USING rule.

        Register(new RuleInfo
        {
            Id = "WEB_HTTP_UTILITY",
            Name = "HttpUtility Usage",
            Description = "System.Web.HttpUtility methods (HtmlEncode, UrlEncode, etc.) require replacement in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.Medium,
            FirstInstanceHours = 1m,      // ParseQueryString → QueryHelpers.ParseQuery has different return type; audit all methods used
            IncrementalHours = 0.1m,      // Mechanical find-replace once pattern known
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace HttpUtility.HtmlEncode → WebUtility.HtmlEncode, " +
                            "HttpUtility.UrlEncode → Uri.EscapeDataString or WebUtility.UrlEncode, " +
                            "HttpUtility.ParseQueryString → QueryHelpers.ParseQuery.",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/api/system.net.webutility"
        });

        Register(new RuleInfo
        {
            Id = "WEB_HTTP_COOKIE",
            Name = "HttpCookie Usage",
            Description = "System.Web.HttpCookie is not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 2.5m,    // API model shift: object-based → method-based, read returns string not HttpCookie, CookieOptions
            IncrementalHours = 0.3m,      // Each cookie usage needs API conversion
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Use HttpContext.Response.Cookies.Append() and HttpContext.Request.Cookies[] " +
                            "via IResponseCookies / IRequestCookieCollection.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/http-requests#cookies"
        });

        Register(new RuleInfo
        {
            Id = "WEB_HTTP_EXCEPTION",
            Name = "HttpException Usage",
            Description = "System.Web.HttpException is not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 2m,      // Design exception handling strategy: middleware, custom exceptions, ProblemDetails
            IncrementalHours = 0.2m,      // Each file needs contextual analysis (controller → ActionResult vs service → custom exception)
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Remove HttpException. Return appropriate status codes via Results.NotFound(), " +
                            "Results.BadRequest(), etc. or throw custom exceptions handled by middleware.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling"
        });

        Register(new RuleInfo
        {
            Id = "WEB_HOSTING_ENVIRONMENT",
            Name = "HostingEnvironment Static Usage",
            Description = "System.Web.Hosting.HostingEnvironment static members are not available in ASP.NET Core.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 1.5m,    // IWebHostEnvironment DI setup
            IncrementalHours = 0.2m,      // Each usage is a simple property swap
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Inject IWebHostEnvironment via DI. Use ContentRootPath, WebRootPath, " +
                            "or IHostApplicationLifetime for shutdown events.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/web-host"
        });

        // ===== MVC ADDITIONAL PATTERNS =====

        Register(new RuleInfo
        {
            Id = "MVC_OUTPUT_CACHE",
            Name = "OutputCache Attribute",
            Description = "[OutputCache] attribute is not available in ASP.NET Core. Use [ResponseCache] instead.",
            Category = "MVC",
            Severity = Severity.High,
            FirstInstanceHours = 2.5m,    // ResponseCache middleware setup, VaryByCustom has no equivalent, cache profiles changed
            IncrementalHours = 0.2m,      // Each file: parameter mapping (Duration, VaryByParam→VaryByQueryKeys, no server-side caching by default)
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace [OutputCache] with [ResponseCache]. Configure Response Caching middleware " +
                            "in Startup.cs. Note: server-side caching behavior differs from OutputCache.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/performance/caching/response"
        });

        // ===== CONFIGURATION ADDITIONAL PATTERNS =====

        Register(new RuleInfo
        {
            Id = "CFG_CUSTOM_SECTION",
            Name = "Custom ConfigurationSection",
            Description = "Custom ConfigurationSection/ConfigurationElement classes require migration to the Options pattern.",
            Category = "Configuration",
            Severity = Severity.High,
            FirstInstanceHours = 4m,      // Options pattern architecture, DI setup
            IncrementalHours = 1m,        // Each custom section needs a POCO + binding
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Instance,
            MigrationPath = "Create POCO classes matching the config structure. " +
                            "Use services.Configure<T>(Configuration.GetSection(\"...\")) and inject IOptions<T>.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/fundamentals/configuration/options"
        });

        // ===== EMAIL =====

        Register(new RuleInfo
        {
            Id = "SMTP_CLIENT",
            Name = "SmtpClient Usage",
            Description = "System.Net.Mail.SmtpClient is obsolete in .NET 6+. MailKit is the recommended replacement.",
            Category = "Platform",
            Severity = Severity.Medium,
            FirstInstanceHours = 3m,      // MailKit setup, package install, config migration
            IncrementalHours = 0.5m,      // Each send-site needs API change
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace with MailKit/MimeKit. SmtpClient still compiles but is obsolete and " +
                            "has known issues with modern SMTP servers (no async, poor TLS support).",
            DocUrl = "https://learn.microsoft.com/en-us/dotnet/api/system.net.mail.smtpclient#remarks"
        });

        // ===== CACHING =====

        Register(new RuleInfo
        {
            Id = "RUNTIME_CACHING",
            Name = "System.Runtime.Caching Usage",
            Description = "System.Runtime.Caching.MemoryCache should be replaced with Microsoft.Extensions.Caching.",
            Category = "Platform",
            Severity = Severity.Medium,
            FirstInstanceHours = 2m,      // IMemoryCache DI setup
            IncrementalHours = 0.3m,      // Each cache usage needs API migration
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.File,
            MigrationPath = "Replace System.Runtime.Caching.MemoryCache with IMemoryCache from " +
                            "Microsoft.Extensions.Caching.Memory via dependency injection.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory"
        });

        // ===== OWIN/KATANA =====

        Register(new RuleInfo
        {
            Id = "OWIN_MIDDLEWARE",
            Name = "OWIN/Katana Middleware",
            Description = "OWIN middleware (IAppBuilder) must be migrated to ASP.NET Core middleware pipeline.",
            Category = "ASP.NET",
            Severity = Severity.High,
            FirstInstanceHours = 4m,      // Understand Core middleware vs OWIN, pipeline architecture
            IncrementalHours = 1.5m,      // Each additional project with OWIN startup
            Complexity = RuleComplexity.Moderate,
            EffortScope = EffortScope.Project, // Detector fires on usings + IAppBuilder; real work is per-project startup rewrite
            MigrationPath = "Rewrite OWIN middleware as ASP.NET Core middleware (RequestDelegate pattern). " +
                            "IAppBuilder.Use() → app.UseMiddleware<T>() in Configure().",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/http-modules#migrating-from-owin"
        });

        // ===== GENERAL SYSTEM.WEB =====

        Register(new RuleInfo
        {
            Id = "SYSTEM_WEB_USING",
            Name = "System.Web Namespace Usage",
            Description = "Direct System.Web namespace usage indicates ASP.NET Framework dependencies. " +
                          "Most specific APIs are tracked by dedicated rules; " +
                          "this captures any remaining uncovered usages.",
            Category = "ASP.NET",
            Severity = Severity.Medium,
            FirstInstanceHours = 1m,      // One-time: audit which System.Web types lack dedicated rules
            IncrementalHours = 0.1m,      // Reduced: most files already covered by specific rules
            Complexity = RuleComplexity.Simple,
            EffortScope = EffortScope.File,
            MigrationPath = "Review specific System.Web types used. Most common types now have dedicated detection rules.",
            DocUrl = "https://learn.microsoft.com/en-us/aspnet/core/migration/proper-to-2x/"
        });
    }

    private static void Register(RuleInfo rule)
    {
        _rules[rule.Id] = rule;
    }

    /// <summary>Get metadata for a rule by ID. Returns null if not found.</summary>
    public static RuleInfo? Get(string ruleId)
    {
        return _rules.TryGetValue(ruleId, out var info) ? info : null;
    }

    /// <summary>Get all registered rules.</summary>
    public static IReadOnlyCollection<RuleInfo> GetAll() => _rules.Values;

    /// <summary>Get severity string for a rule ID.</summary>
    public static string GetSeverityString(string ruleId)
    {
        var info = Get(ruleId);
        return info?.Severity switch
        {
            Severity.High => "high",
            Severity.Medium => "medium",
            _ => "info"
        };
    }

    /// <summary>
    /// Get the first instance hours for a rule ID. Returns 1 if not found.
    /// This is the effort for the first occurrence (includes learning + setup).
    /// </summary>
    public static decimal GetFirstInstanceHours(string ruleId)
    {
        return Get(ruleId)?.FirstInstanceHours ?? 1m;
    }

    /// <summary>
    /// Get the incremental hours for a rule ID. Returns 0.5 if not found.
    /// This is the effort for each additional occurrence after the first.
    /// </summary>
    public static decimal GetIncrementalHours(string ruleId)
    {
        return Get(ruleId)?.IncrementalHours ?? 0.5m;
    }

    /// <summary>Get effort scope for a rule ID. Returns Instance if not found.</summary>
    public static EffortScope GetEffortScope(string ruleId)
    {
        return Get(ruleId)?.EffortScope ?? EffortScope.Instance;
    }

    /// <summary>Get complexity for a rule ID. Returns Moderate if not found.</summary>
    public static RuleComplexity GetComplexity(string ruleId)
    {
        return Get(ruleId)?.Complexity ?? RuleComplexity.Moderate;
    }

    /// <summary>Get migration path for a rule ID.</summary>
    public static string GetMigrationPath(string ruleId)
    {
        return Get(ruleId)?.MigrationPath ?? "Review and update for .NET Core compatibility.";
    }

    /// <summary>Check if a rule requires a full rewrite (cannot be incrementally migrated).</summary>
    public static bool GetRequiresRewrite(string ruleId)
    {
        return Get(ruleId)?.RequiresRewrite ?? false;
    }

    /// <summary>
    /// Legacy method for backward compatibility.
    /// Returns FirstInstanceHours as int.
    /// </summary>
    [Obsolete("Use GetFirstInstanceHours and GetIncrementalHours for accurate estimation")]
    public static int GetEffortHours(string ruleId)
    {
        return (int)Math.Ceiling(GetFirstInstanceHours(ruleId));
    }
}
