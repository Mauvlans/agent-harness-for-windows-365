using System.Text.Json;
using AgentHarness.ComputerUse;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry.AgentEnrichment;

namespace AgentHarness.Frontend;

/// <summary>OS-owner tools/list diagnostic only, never HTTP or a presenter-auth bypass.</summary>
internal static class BrowserTurnReadiness
{
    internal static async Task<int> RunAsync(IConfiguration config, TextWriter? output = null)
    {
        var calls = 0;
        var deltas = 0;
        var count = 0;
        var pass = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            var services = new ServiceCollection();
            services.AddLogging(); services.AddMetrics();
            services.AddHttpClient("BrowserModel", c => c.Timeout = TimeSpan.FromSeconds(100))
                .ConfigurePrimaryHttpMessageHandler(BrowserModelTransport.CreateHandler);
            services.AddSingleton<TurnMeter>(); services.AddSingleton<ITurnScopeAccessor, TurnScopeAccessor>();
            services.AddSingleton<IScreenshareTicketStore, ScreenshareTicketStore>(); services.AddSingleton(config);
            services.AddSingleton<ResponsesOrchestrator>();
            using var provider = services.BuildServiceProvider();
            using var tokens = new AgentUserMcpTokenProvider(config);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
            await using var lease = await BrowserMcpLease.OpenAsync(tokens, http, timeout.Token);
            count = (await lease.ListAsync(timeout.Token)).Length;
            await provider.GetRequiredService<ResponsesOrchestrator>().RunBrowserTurnAsync(
                "Call list_w365_tools, then list the exact tool names it returns. Do not start a session, call any listed tool, allocate a Cloud PC, or perform a desktop action. State that checkout is disabled.", [],
                async ct => { calls++; return await lease.ListAsync(ct); },
                (text, ct) => { if (!string.IsNullOrWhiteSpace(text)) deltas++; return Task.CompletedTask; }, timeout.Token);
            pass = calls > 0 && deltas > 0 && count > 0;
        }
        catch (Exception) { /* Provider bodies/claims/errors are intentionally not logged. */ }
        await (output ?? Console.Out).WriteLineAsync(JsonSerializer.Serialize(new { observedUtc = DateTimeOffset.UtcNow, pass, toolCount = count, discoveryFunctionCalls = calls, outputDeltas = deltas, sessionCreated = false, verificationLevel = "server-side-browser-runner-not-human-browser" }));
        return pass ? 0 : 1;
    }
}
