using System.Xml.Linq;
using Modernizer.Core.Model;

namespace Modernizer.Core.Config;

public static class WcfConfigParser
{
    public static void ScanProjectForWcf(string projectDir, string projectName, Inventory inv)
    {
        // Look for web.config (or app.config)
        var candidates = Directory.GetFiles(projectDir, "web.config", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(projectDir, "app.config", SearchOption.TopDirectoryOnly));

        foreach (var cfg in candidates)
        {
            try
            {
                var x = XDocument.Load(cfg);
                var sm = x.Root?
                    .Element("system.serviceModel");
                if (sm == null) continue;

                var svc = new WcfService { ProjectName = projectName, ConfigPath = cfg };

                // Bindings
                var bindings = sm.Element("bindings");
                if (bindings != null)
                {
                    svc.Bindings.AddRange(bindings.Elements().Select(e => e.Name.LocalName));
                }

                // Behaviors
                var behaviors = sm.Element("behaviors");
                if (behaviors != null)
                {
                    svc.Behaviors.AddRange(behaviors.Elements().Select(e => e.Name.LocalName));
                }

                // Endpoints (service side)
                var services = sm.Element("services");
                if (services != null)
                {
                    foreach (var service in services.Elements("service"))
                    {
                        foreach (var ep in service.Elements("endpoint"))
                        {
                            svc.Endpoints.Add(new WcfEndpoint
                            {
                                Contract = (string?)ep.Attribute("contract") ?? "",
                                Address = (string?)ep.Attribute("address") ?? "",
                                Binding = (string?)ep.Attribute("binding") ?? ""
                            });
                        }
                    }
                }

                if (svc.Endpoints.Count > 0 || svc.Bindings.Count > 0 || svc.Behaviors.Count > 0)
                    inv.WcfServices.Add(svc);
            }
            catch (Exception ex)
            {
                Modernizer.Core.Util.Logger.Warn($"WcfConfigParser parse error in '{projectName}' ({cfg}): {ex.Message}");
                Modernizer.Core.Util.ErrorSink.Add("WcfConfigParser", "Warning",
                    $"Parse error: {ex.Message}", project: projectName,
                    document: System.IO.Path.GetFileName(cfg));
            }
        }
    }
}
