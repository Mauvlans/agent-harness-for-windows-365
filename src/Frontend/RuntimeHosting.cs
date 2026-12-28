using System.Net;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;

namespace AgentHarness.Frontend;

/// <summary>One explicit listener; forwarded authority is trusted only from an approved proxy.</summary>
internal static class RuntimeHosting
{
    internal static void Add(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (builder.Environment.IsDevelopment() && config["StudioHosting:Mode"] is null) return;
        var mode = config["StudioHosting:Mode"];
        // "ingress" = a managed platform ingress (Azure Container Apps/Envoy) in front of a container whose IP is
        // assigned at runtime. Only there may the listener bind a wildcard, and only because every request is then
        // refused unless it arrives from an explicitly trusted ingress network (TrustedNetworks).
        if (mode is not ("proxy" or "direct" or "ingress") ||
            !IPAddress.TryParse(config["StudioHosting:BindAddress"], out var bind) ||
            (mode != "ingress" && (bind.Equals(IPAddress.Any) || bind.Equals(IPAddress.IPv6Any))) ||
            !int.TryParse(config["StudioHosting:Port"], out var port) || port is < 1 or > 65535 ||
            config.GetSection("Kestrel:Endpoints").Exists() ||
            string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED"), "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configure one explicit direct/proxy listener; wildcard binds and automatic forwarding are forbidden.");
        var origin = new Uri(config["Screenshare:PublicBaseUrl"]!);
        var origins = Origins(config);
        if (mode == "direct" && origins.Length != 1)
            throw new InvalidOperationException("Additional origins require explicit trusted proxy mode.");
        var directory = config["StudioHosting:DataProtectionPath"];
        // Ingress hosting mounts a fresh owner-only share (dir_mode=0700) that nobody can pre-create a folder in;
        // create the key-ring folder there. Every other mode keeps the explicit pre-created-directory contract.
        if (mode == "ingress" && !string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException("Pre-create the protected persistent Data Protection directory.");
        var info = new DirectoryInfo(directory);
        for (var item = info; item is not null; item = item.Parent)
            if (item.LinkTarget is not null) throw new InvalidOperationException("Key-ring symlinks are forbidden.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) & (UnixFileMode)0x3f) != 0)
            throw new InvalidOperationException("Data Protection directory must be owner-only (0700).");
        builder.Services.AddDataProtection().SetApplicationName("Mauvtek.AgentStudio.Browser.v1")
            .PersistKeysToFileSystem(info);
        builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
        {
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
        });
        if (mode == "direct")
        {
            if (origin.Port != port || !IPAddress.TryParse(origin.Host.Trim('[', ']'), out var host) || !host.Equals(bind))
                throw new InvalidOperationException("Direct origin must match the exact bound IP and port.");
            var certificate = config["StudioHosting:CertificatePath"];
            if (string.IsNullOrEmpty(certificate) || !Path.IsPathFullyQualified(certificate) || !File.Exists(certificate) ||
                new FileInfo(certificate).LinkTarget is not null)
                throw new InvalidOperationException("Direct mode requires a host-provided certificate file.");
            builder.WebHost.ConfigureKestrel(o => o.Listen(bind, port, listener => listener.UseHttps(certificate, config["StudioHosting:CertificatePassword"])));
        }
        else if (mode == "ingress")
        {
            var networks = TrustedNetworks(config);
            if (networks.Length == 0 || config.GetSection("StudioHosting:TrustedProxies").Exists())
                throw new InvalidOperationException("Ingress mode requires explicit trusted ingress networks and no per-IP proxies.");
            builder.Services.Configure<ForwardedHeadersOptions>(o =>
            {
                // The platform ingress preserves the original Host and sets X-Forwarded-For/-Proto only.
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                o.ForwardLimit = 1;
                o.RequireHeaderSymmetry = true;
                o.KnownProxies.Clear(); o.KnownIPNetworks.Clear(); o.AllowedHosts.Clear();
                foreach (var network in networks) o.KnownIPNetworks.Add(network);
                foreach (var allowed in origins) o.AllowedHosts.Add(allowed.Host);
            });
            builder.WebHost.ConfigureKestrel(o => o.Listen(bind, port));
        }
        else
        {
            var proxies = config.GetSection("StudioHosting:TrustedProxies").GetChildren().Select(x => x.Value).ToArray();
            if (proxies.Length == 0 || proxies.Any(x => !IPAddress.TryParse(x, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
                throw new InvalidOperationException("Proxy mode requires explicit trusted proxy IPs.");
            builder.Services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                o.ForwardLimit = 1;
                o.RequireHeaderSymmetry = true;
                o.KnownProxies.Clear(); o.KnownIPNetworks.Clear(); o.AllowedHosts.Clear();
                foreach (var proxy in proxies) o.KnownProxies.Add(IPAddress.Parse(proxy!));
                foreach (var allowed in origins) o.AllowedHosts.Add(allowed.Host);
            });
            builder.WebHost.ConfigureKestrel(o => o.Listen(bind, port));
        }
    }

    internal static void Use(WebApplication app)
    {
        var mode = app.Configuration["StudioHosting:Mode"];
        if (app.Environment.IsDevelopment() && mode is null) return;
        var origins = Origins(app.Configuration);
        if (mode == "proxy")
        {
            var trusted = app.Configuration.GetSection("StudioHosting:TrustedProxies").GetChildren()
                .Select(x => IPAddress.Parse(x.Value!)).ToArray();
            app.Use(async (context, next) =>
            {
                if (context.Connection.RemoteIpAddress is not {} remote ||
                    !trusted.Any(x => x.Equals(remote) || x.Equals(remote.MapToIPv4())))
                { context.Response.StatusCode = 403; return; }
                await next(context);
            });
            app.UseForwardedHeaders();
        }
        else if (mode == "ingress")
        {
            var networks = TrustedNetworks(app.Configuration);
            app.Use(async (context, next) =>
            {
                if (context.Connection.RemoteIpAddress is not {} remote ||
                    !networks.Any(n => n.Contains(remote) || (remote.IsIPv4MappedToIPv6 && n.Contains(remote.MapToIPv4()))))
                { context.Response.StatusCode = 403; return; }
                await next(context);
            });
            app.UseForwardedHeaders();
        }
        app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps || !origins.Any(origin => string.Equals(context.Request.Host.Value, origin.Authority, StringComparison.OrdinalIgnoreCase)))
            { context.Response.StatusCode = 400; return; }
            await next(context);
        });
    }

    private static System.Net.IPNetwork[] TrustedNetworks(IConfiguration config) =>
        config.GetSection("StudioHosting:TrustedNetworks").GetChildren().Select(x =>
        {
            // Explicit CIDR only; never "everything" (/0) and never a bare host written without a prefix.
            if (x.Value is not { } value || !value.Contains('/') || !System.Net.IPNetwork.TryParse(value, out var network) || network.PrefixLength == 0)
                throw new InvalidOperationException("Trusted ingress networks must be explicit CIDR ranges (not /0).");
            return network;
        }).ToArray();

    private static Uri[] Origins(IConfiguration config)
    {
        var values = new[] { config["Screenshare:PublicBaseUrl"] }
            .Concat(config.GetSection("StudioHosting:AdditionalOrigins").GetChildren().Select(x => x.Value));
        return values.Select(value =>
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo != "" || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != "" ||
                uri.Host.Contains('*'))
                throw new InvalidOperationException("Hosting origins must be explicit HTTPS origins without paths or wildcards.");
            return uri;
        }).ToArray();
    }
}
