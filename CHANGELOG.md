# Changelog

All notable changes to this project will be documented in this file.

## \[1.0.0] - 2026-03-19

### Added

* Initial open-source release
* ~70 Roslyn-based detection rules covering:

  * ASP.NET System.Web (HttpContext, HttpRequest, HttpResponse, Session, Cache, etc.)
  * WCF services and ASMX web services
  * WebForms controls and code-behind (flagged as "requires rewrite")
  * MVC 5 patterns (OutputCache, ChildActionOnly, Html helpers, legacy filters)
  * Web API 2 (ApiController, HttpResponseMessage, legacy routing)
  * Entity Framework 6 (DbContext, EDMX, ObjectContext, lazy loading)
  * NHibernate session and configuration patterns
  * OWIN/Katana startup and middleware
  * Threading (Thread, ThreadPool, Mutex, non-async patterns)
  * Serialization (BinaryFormatter, SoapFormatter, XmlSerializer quirks)
  * Platform-specific APIs (Registry, COM interop, System.Drawing, AppDomain)
  * .NET Remoting
  * Configuration (ConfigurationManager, WebConfigurationManager)

* HTML report with effort estimates in hours (per-rule and per-project)
* Effort model with diminishing returns for repeated findings
* Per-project 3h baseline overhead for csproj conversion, NuGet, DI, build, smoke test
* Friction multipliers: 1.5× normal, 2.0× high-risk
* WebForms patterns correctly excluded from hour estimates (rewrite required)
* Support for Web Site Projects (folder-based, no .csproj)
* Path redaction support (HMAC-SHA256 per run) for sharing reports safely
* Snippet stripping option for sensitive codebases
* Include/exclude glob filters for project names
* Progress spinner with per-project timing
* JSON artifacts (inventory.json, findings.json, telemetry.json, errors.json)
* Graceful cancellation (Ctrl+C)
* Parallel scanning with configurable degree
* Per-project timeout support
* .sln parsing including nested solution folders
