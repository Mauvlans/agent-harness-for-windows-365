using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AgentHarness.Frontend;
using AgentHarness.Screenshare;
using Xunit;

namespace AgentHarness.Tests;

/// <summary>Text a caller controls must never start a new log line or flood the log.</summary>
public sealed class LogSafetyTests
{
    [Fact]
    public async Task TicketsFromAnonymousCallersCannotAddLogLines()
    {
        await using var app = await Start();
        using var http = Client(app);
        using var page = await http.GetAsync("/screenshare?ticket=%0D%0AAB-middle-%E2%80%A8Z%0A%1B");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        await AssertClean(app, "viewer page served");
    }

    [Fact]
    public async Task ViewerStateReportsCannotAddLogLinesOrFloodTheLog()
    {
        await using var app = await Start();
        using var http = Client(app);
        var id = app.Services.GetRequiredService<IScreenshareTicketStore>().Create(new NewTicket(
            "https://computer.example", "token", "https://viewer.example", default, default, "conversation", "fixture-human", "session",
            TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow.AddHours(1))).TicketId;
        using var ended = await http.PostAsJsonAsync("/api/screenshare/state", new
        {
            ticket = id, sdkStatus = "disconnected",
            reason = "closed\r\ninfo: Studio[0] forged entry\u2028again\u001b[2J",
            visibility = new string('v', 5000),
        });
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        var line = await AssertClean(app, "view ended");
        Assert.Contains("reason=closed  info: Studio[0] forged entry again [2J", line);
        Assert.True(line.Length < 500, $"{line.Length} characters were logged");
    }

    [Fact]
    public async Task OnlyKnownHttpMethodsAreLogged()
    {
        await using var app = await Start();
        using var http = Client(app);
        using var custom = await http.SendAsync(new HttpRequestMessage(new HttpMethod("FORGED-METHOD"), "/ui/me"));
        Assert.Contains("method=other ", await AssertClean(app, "Studio route duration"));
        using var known = await http.GetAsync("/ui/me");
        await AssertClean(app, "method=GET ");
    }

    private static async Task<string> AssertClean(WebApplication app, string marker)
    {
        // Request timing is logged after the response is sent, so wait for the line.
        for (var i = 0; i < 250 && !Lines(app).Any(l => l.Contains(marker)); i++) await Task.Delay(20);
        Assert.DoesNotContain(Lines(app), l => l.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'));
        return Assert.Single(Lines(app), l => l.Contains(marker));
    }
    private static List<string> Lines(WebApplication app) => app.Services.GetRequiredService<Capture>().Snapshot();
    private static async Task<WebApplication> Start()
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        var capture = new Capture();
        b.WebHost.UseUrls("http://127.0.0.1:0"); b.Logging.ClearProviders(); b.Logging.AddProvider(capture);
        b.Logging.AddFilter("Microsoft", LogLevel.None);
        b.Services.AddSingleton(capture);
        b.Services.AddControllers().AddApplicationPart(typeof(ScreenshareController).Assembly);
        b.Services.AddSingleton<IScreenshareTicketStore, ScreenshareTicketStore>();
        b.Services.Configure<ScreenshareOptions>(o => o.DevBypassOid = "fixture-human");
        var app = b.Build(); StudioPerformance.UseTiming(app); app.MapControllers();
        await app.StartAsync(); return app;
    }
    private static HttpClient Client(WebApplication app) => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };
    private sealed class Capture : ILoggerProvider, ILogger
    {
        private readonly List<string> _lines = [];
        public List<string> Snapshot() { lock (_lines) return [.. _lines]; }
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        { lock (_lines) _lines.Add(format(state, error)); }
        public void Dispose() { }
    }
}
