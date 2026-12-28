using System.Text.Json;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;
public sealed class BrowserTurnReadinessTests
{
    [Fact]
    public async Task MissingConfigurationEmitsOnlyFixedFailedReceiptWithoutStartingHost()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AZURE_CLIENT_SECRET"] = "synthetic-secret-never-return" }).Build();
        using var output = new StringWriter();
        Assert.Equal(1, await BrowserTurnReadiness.RunAsync(config, output));
        Assert.DoesNotContain("synthetic-secret", output.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        Assert.False(json.RootElement.GetProperty("pass").GetBoolean());
        Assert.False(json.RootElement.GetProperty("sessionCreated").GetBoolean());
        Assert.Equal("server-side-browser-runner-not-human-browser", json.RootElement.GetProperty("verificationLevel").GetString());
    }
}
