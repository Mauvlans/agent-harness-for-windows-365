using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using AgentHarness.Frontend;
using AgentHarness.Screenshare;
using Xunit;

namespace AgentHarness.Tests;

public sealed class RuntimeHostingTests
{
    [Fact]
    public async Task TrustedProxyProducesExactHttpsCallbackAndSecureCookieSurvivesRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            string cookie;
            await using (var app = Build(directory))
            {
                await app.StartAsync();
                using var client = Client(app);
                using var login = await client.GetAsync("/login");
                Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
                Assert.Contains("redirect_uri=https%3A%2F%2Fstudio.example.com%2Fsignin-oidc", login.Headers.Location!.ToString());
                Assert.All(login.Headers.GetValues("Set-Cookie"), x => Assert.Contains("secure", x));
                using var issue = await client.GetAsync("/issue");
                cookie = issue.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
                Assert.Contains("secure", issue.Headers.GetValues("Set-Cookie").Single());
                await app.StopAsync();
            }
            Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml"));
            await using (var app = Build(directory))
            {
                await app.StartAsync();
                using var client = Client(app);
                client.DefaultRequestHeaders.Add("Cookie", cookie);
                using var read = await client.GetAsync("/read");
                Assert.Equal("persisted-human", await read.Content.ReadAsStringAsync());
                await app.StopAsync();
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task DirectModeServesTlsFromHostProvidedCertificateWithoutProxyHeaders()
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-direct-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            // Disposable local TLS fixture only, not a tenant/runtime credential.
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", rsa,
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
            var path = Path.Combine(directory,"fixture.pfx");
            File.WriteAllBytes(path, cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx));
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback,0); listener.Start();
            var port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
            var builder=WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?> {
                ["StudioHosting:Mode"]="direct",["StudioHosting:BindAddress"]="127.0.0.1",["StudioHosting:Port"]=port.ToString(),
                ["StudioHosting:CertificatePath"]=path,["StudioHosting:DataProtectionPath"]=directory,
                ["Screenshare:PublicBaseUrl"]=$"https://127.0.0.1:{port}"
            });
            RuntimeHosting.Add(builder);
            await using var app=builder.Build();RuntimeHosting.Use(app);
            app.MapGet("/",(HttpContext c)=>c.Request.IsHttps ? Results.Ok() : Results.BadRequest());
            await app.StartAsync();
            using var client=new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback=(_,_,_,_)=>true });
            using var result=await client.GetAsync($"https://127.0.0.1:{port}/");
            Assert.Equal(HttpStatusCode.OK,result.StatusCode);
            await app.StopAsync();
        }
        finally { Directory.Delete(directory,true); }
    }

    [Theory]
    [InlineData("StudioHosting:BindAddress", "0.0.0.0")]
    [InlineData("StudioHosting:TrustedProxies:0", "0.0.0.0")]
    [InlineData("StudioHosting:Mode", "guess")]
    [InlineData("Kestrel:Endpoints:Extra:Url", "http://0.0.0.0:9000")]
    [InlineData("StudioHosting:DataProtectionPath", "relative")]
    public void UnsafeTopologyFailsBeforeListenerStarts(string key, string value)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["StudioHosting:Mode"]="proxy",["StudioHosting:BindAddress"]="127.0.0.1",["StudioHosting:Port"]="8116",[key]=value
        });
        Assert.ThrowsAny<Exception>(() => RuntimeHosting.Add(builder));
    }

    [Theory]
    [InlineData("legacy.example.com", HttpStatusCode.Redirect)]
    [InlineData("evil.example.com", HttpStatusCode.BadRequest)]
    public async Task OnlyExplicitAliasProducesItsOwnOidcCallback(string host, HttpStatusCode expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-alias-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            await using var app = Build(directory);
            await app.StartAsync();
            using var client = Client(app);
            client.DefaultRequestHeaders.Remove("X-Forwarded-Host");
            client.DefaultRequestHeaders.Add("X-Forwarded-Host", host);
            using var login = await client.GetAsync("/login");
            Assert.Equal(expected, login.StatusCode);
            if (expected == HttpStatusCode.Redirect)
                Assert.Contains($"redirect_uri=https%3A%2F%2F{host}%2Fsignin-oidc", login.Headers.Location!.ToString());
            await app.StopAsync();
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("http://legacy.example.com")]
    [InlineData("https://legacy.example.com/path")]
    [InlineData("https://legacy.example.com?redirect=evil")]
    [InlineData("https://legacy.example.com/#fragment")]
    [InlineData("https://user@legacy.example.com")]
    [InlineData("https://*.example.com")]
    public void UnsafeAdditionalOriginFailsClosed(string origin)
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-unsafe-origin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="proxy",["StudioHosting:BindAddress"]="127.0.0.1",["StudioHosting:Port"]="8116",
                ["StudioHosting:TrustedProxies:0"]="127.0.0.1",["StudioHosting:DataProtectionPath"]=directory,
                ["Screenshare:PublicBaseUrl"]="https://studio.example.com",["StudioHosting:AdditionalOrigins:0"]=origin
            });
            Assert.Throws<InvalidOperationException>(() => RuntimeHosting.Add(builder));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("127.0.0.0/8", HttpStatusCode.Redirect)]
    [InlineData("10.40.0.0/23", HttpStatusCode.Forbidden)]
    public async Task IngressModeTrustsOnlyTheIngressNetworkAndKeepsTheOriginalHost(string network, HttpStatusCode expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-ingress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            await using var app = Build(directory, new() { ["StudioHosting:Mode"]="ingress", ["StudioHosting:TrustedProxies:0"]=null, ["StudioHosting:TrustedNetworks:0"]=network });
            await app.StartAsync();
            using var client = Client(app);
            // Envoy-style: original Host preserved, only X-Forwarded-For/-Proto added.
            client.DefaultRequestHeaders.Remove("X-Forwarded-Host");
            client.DefaultRequestHeaders.Host = "studio.example.com";
            using var login = await client.GetAsync("/login");
            Assert.Equal(expected, login.StatusCode);
            if (expected == HttpStatusCode.Redirect)
                Assert.Contains("redirect_uri=https%3A%2F%2Fstudio.example.com%2Fsignin-oidc", login.Headers.Location!.ToString());
            await app.StopAsync();
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.40.0.4")]
    [InlineData("not-a-network")]
    [InlineData(null)]
    public void IngressModeRefusesMissingOrAllTrustingNetworks(string? network)
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-ingress-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="ingress",["StudioHosting:BindAddress"]="0.0.0.0",["StudioHosting:Port"]="8080",
                ["StudioHosting:DataProtectionPath"]=directory,["Screenshare:PublicBaseUrl"]="https://studio.example.com",
                ["StudioHosting:TrustedNetworks:0"]=network
            });
            Assert.Throws<InvalidOperationException>(() => RuntimeHosting.Add(builder));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void OnlyIngressModeMayBindAWildcard()
    {
        var directory = Path.Combine(Path.GetTempPath(), "studio-ingress-bind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var ingress = WebApplication.CreateBuilder();
            ingress.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="ingress",["StudioHosting:BindAddress"]="0.0.0.0",["StudioHosting:Port"]="8080",
                ["StudioHosting:DataProtectionPath"]=directory,["Screenshare:PublicBaseUrl"]="https://studio.example.com",
                ["StudioHosting:TrustedNetworks:0"]="10.40.0.0/23"
            });
            RuntimeHosting.Add(ingress); // accepted
            var proxy = WebApplication.CreateBuilder();
            proxy.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="proxy",["StudioHosting:BindAddress"]="0.0.0.0",["StudioHosting:Port"]="8080",
                ["StudioHosting:DataProtectionPath"]=directory,["Screenshare:PublicBaseUrl"]="https://studio.example.com",
                ["StudioHosting:TrustedNetworks:0"]="10.40.0.0/23",["StudioHosting:TrustedProxies:0"]="10.40.0.4"
            });
            Assert.Throws<InvalidOperationException>(() => RuntimeHosting.Add(proxy));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void IngressModeCreatesOwnerOnlyKeyRingOnAFreshShareButProxyModeStillRequiresItPreCreated()
    {
        var root = Path.Combine(Path.GetTempPath(), "studio-ingress-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var keys = Path.Combine(root, "keys");
            var proxy = WebApplication.CreateBuilder();
            proxy.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="proxy",["StudioHosting:BindAddress"]="127.0.0.1",["StudioHosting:Port"]="8116",
                ["StudioHosting:TrustedProxies:0"]="127.0.0.1",["StudioHosting:DataProtectionPath"]=keys,["Screenshare:PublicBaseUrl"]="https://studio.example.com"
            });
            Assert.Throws<InvalidOperationException>(() => RuntimeHosting.Add(proxy));
            Assert.False(Directory.Exists(keys));
            var ingress = WebApplication.CreateBuilder();
            ingress.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                ["StudioHosting:Mode"]="ingress",["StudioHosting:BindAddress"]="0.0.0.0",["StudioHosting:Port"]="8080",
                ["StudioHosting:TrustedNetworks:0"]="10.40.0.0/23",["StudioHosting:DataProtectionPath"]=keys,["Screenshare:PublicBaseUrl"]="https://studio.example.com"
            });
            RuntimeHosting.Add(ingress);
            Assert.True(Directory.Exists(keys));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(keys));
        }
        finally { Directory.Delete(root, true); }
    }

    private static WebApplication Build(string directory, Dictionary<string,string?>? overrides = null)
    {
        var builder = WebApplication.CreateBuilder();
        // Reserve an isolated port, never the live installer or pilot port.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?> {
            ["StudioHosting:Mode"]="proxy",["StudioHosting:BindAddress"]="127.0.0.1",["StudioHosting:Port"]=port.ToString(),
            ["StudioHosting:TrustedProxies:0"]="127.0.0.1",["StudioHosting:DataProtectionPath"]=directory,
            ["StudioHosting:AdditionalOrigins:0"]="https://legacy.example.com",
            ["Screenshare:PublicBaseUrl"]="https://studio.example.com",["Screenshare:AzureAd:Instance"]="https://login.microsoftonline.com/",
            ["Screenshare:AzureAd:TenantId"]="11111111-1111-4111-8111-111111111111",["Screenshare:AzureAd:ClientId"]="33333333-3333-4333-8333-333333333333",
            ["Screenshare:AzureAd:ClientSecret"]="synthetic-test-only"
        });
        if (overrides is not null)
        {
            var merged = builder.Configuration.AsEnumerable().Where(kv => kv.Key.StartsWith("StudioHosting:") || kv.Key.StartsWith("Screenshare:"))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var (k, v) in overrides) { if (v is null) merged.Remove(k); else merged[k] = v; }
            // Rebuild from scratch so removed keys (null overrides) really disappear.
            builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(merged);
        }
        RuntimeHosting.Add(builder);
        builder.Services.AddAuthentication(); ScreenshareAuthentication.Add(builder.Services,builder.Configuration);
        builder.Services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o => {
            o.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint="https://login.example.invalid/authorize" };
        });
        var app = builder.Build(); RuntimeHosting.Use(app); app.UseAuthentication();
        app.MapGet("/login", () => Results.Challenge(new AuthenticationProperties(), [OpenIdConnectDefaults.AuthenticationScheme]));
        app.MapGet("/issue", async (HttpContext c) => {
            await c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name,"persisted-human")],"test-only")));
            return Results.Ok();
        });
        app.MapGet("/read", async (HttpContext c) => {
            var auth=await c.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Text(auth.Principal?.Identity?.Name ?? "missing");
        });
        return app;
    }
    private static HttpClient Client(WebApplication app)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false }) {
            BaseAddress=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto","https");
        client.DefaultRequestHeaders.Add("X-Forwarded-Host","studio.example.com");
        client.DefaultRequestHeaders.Add("X-Forwarded-For","192.0.2.1");
        return client;
    }
}
