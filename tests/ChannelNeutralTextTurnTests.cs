using System.Net;
using System.Text.Json;
using Azure.Core;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentHarness.ComputerUse;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry.AgentEnrichment;
using Moq;
using Xunit;

namespace AgentHarness.Tests;

public class ChannelNeutralTextTurnTests
{
    [Fact]
    public async Task ReturnsOnlyActualModelTextWithoutABotTurn()
    {
        using var handler = new ModelFixture();
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var credential = new FixtureCredential();
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), credential);

        var messages = await orchestrator.RunTextTurnAsync("owned-server-key", "Hello", "Be concise.",
            CancellationToken.None);

        Assert.Equal(new[] { "Offline fixture model text." }, messages);
        Assert.Equal("Bearer synthetic-model-token", handler.Authorization);
        Assert.Equal(1, credential.Calls);
        using var request = JsonDocument.Parse(Assert.Single(handler.Requests));
        Assert.Equal("fixture-model", request.RootElement.GetProperty("model").GetString());
        Assert.Equal("Hello", request.RootElement.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Empty(request.RootElement.GetProperty("tools").EnumerateArray());
    }

    [Theory]
    [InlineData("function_call")]
    [InlineData("computer_call")]
    public async Task RejectsUnexpectedToolOutputWithoutInvokingOrRetrying(string type)
    {
        using var handler = new ModelFixture
        {
            Output = $$"""[{"type":"{{type}}","name":"mcp_W365ComputerUse_StartSession","call_id":"forbidden","arguments":"{}"}]"""
        };
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), new FixtureCredential());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            orchestrator.RunTextTurnAsync("owned-server-key", "Hello", "Be concise.", CancellationToken.None));

        Assert.Contains("Text-only turn", error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task EmptyModelOutputFailsClosedRatherThanReportingASuccessfulTurn()
    {
        using var handler = new ModelFixture { Output = "[]" };
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), new FixtureCredential());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            orchestrator.RunTextTurnAsync("owned-server-key", "Hello", "Be concise.", CancellationToken.None));

        Assert.Contains("no text", error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnavailableModelTokenFailsWithoutHttpOrFallbackReply()
    {
        using var handler = new ModelFixture();
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var credential = new Mock<TokenCredential>(MockBehavior.Strict);
        credential.Setup(c => c.GetTokenAsync(It.IsAny<TokenRequestContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Azure.Identity.AuthenticationFailedException("Offline token unavailable."));
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), credential.Object);

        await Assert.ThrowsAsync<Azure.Identity.AuthenticationFailedException>(() =>
            orchestrator.RunTextTurnAsync("owned-server-key", "Hello", "Be concise.", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("AIServices:AzureOpenAI:Endpoint")]
    [InlineData("AIServices:AzureOpenAI:DeploymentName")]
    [InlineData("AIServices:AzureOpenAI:ApiKey")]
    public void MissingModelConfigurationFailsBeforeAnyTurn(string missing)
    {
        var configuration = Configuration();
        configuration["AIServices:AzureOpenAI:AuthMode"] = "ApiKey";
        configuration["AIServices:AzureOpenAI:ApiKey"] = "synthetic-api-key";
        configuration[missing] = null;
        var error = Assert.Throws<InvalidOperationException>(() => new ResponsesOrchestrator(
            Mock.Of<IHttpClientFactory>(MockBehavior.Strict), configuration,
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>()));
        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task ExistingTeamsTurnStillSendsModelTextAsActivityAndRetainsTools()
    {
        using var handler = new ModelFixture();
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), new FixtureCredential());
        var context = new Mock<ITurnContext>(MockBehavior.Strict);
        context.SetupGet(c => c.Activity).Returns(new Activity
        {
            ChannelId = Channels.Msteams,
            Recipient = new ChannelAccount { Role = RoleTypes.AgenticUser }
        });
        var sent = new List<IActivity>();
        context.Setup(c => c.SendActivityAsync(It.IsAny<IActivity>(), It.IsAny<CancellationToken>()))
            .Callback<IActivity, CancellationToken>((activity, _) => sent.Add(activity))
            .ReturnsAsync(new ResourceResponse { Id = "offline-message" });

        var summary = await orchestrator.RunAsync("teams-key", "Hello", "Be concise.", [],
            _ => throw new InvalidOperationException("No tool reacquisition expected."),
            context.Object, null, null, CancellationToken.None);

        Assert.Equal("Offline fixture model text.", Assert.Single(sent).Text);
        Assert.Equal(1, summary.MessageCount);
        Assert.Equal("Offline fixture model text.".Length, summary.TextLength);
        using var request = JsonDocument.Parse(Assert.Single(handler.Requests));
        var tools = request.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "computer");
        Assert.Contains(tools, tool => tool.TryGetProperty("name", out var name)
            && name.GetString() == TeamsScreenshotDelivery.ToolName);
        context.VerifyGet(c => c.StreamingResponse, Times.Never);
    }

    [Fact]
    public async Task NeutralHistoryDoesNotEnterTeamsStateWhenConversationKeysMatch()
    {
        using var handler = new ModelFixture { MaximumRequests = 2 };
        using var http = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(http);
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(),
            NullLogger<ResponsesOrchestrator>.Instance, Mock.Of<ITurnScopeAccessor>(),
            Mock.Of<IScreenshareTicketStore>(), new FixtureCredential());
        await orchestrator.RunTextTurnAsync("same-key", "Private neutral message", "Be concise.", CancellationToken.None);
        handler.Output = "[]";
        var context = new Mock<ITurnContext>();
        context.SetupGet(c => c.Activity).Returns(new Activity
        {
            ChannelId = Channels.Msteams,
            Recipient = new ChannelAccount { Role = RoleTypes.AgenticUser }
        });

        await orchestrator.RunAsync("same-key", "Teams message", "Be concise.", [],
            _ => throw new InvalidOperationException("No tool reacquisition expected."),
            context.Object, null, null, CancellationToken.None);

        using var request = JsonDocument.Parse(handler.Requests[1]);
        Assert.Single(request.RootElement.GetProperty("input").EnumerateArray());
        Assert.DoesNotContain("Private neutral message", handler.Requests[1]);
    }

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["AIServices:AzureOpenAI:Endpoint"] = "https://model.invalid",
            ["AIServices:AzureOpenAI:DeploymentName"] = "fixture-model",
            ["AIServices:AzureOpenAI:AuthMode"] = "ManagedIdentity"
        }).Build();

    private sealed class FixtureCredential : TokenCredential
    {
        public int Calls { get; private set; }
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) =>
            throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new AccessToken("synthetic-model-token", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class ModelFixture : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        public List<string> Requests { get; } = [];
        public int MaximumRequests { get; init; } = 1;
        public string Output { get; set; } = """
            [{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Offline fixture model text."}]}]
            """;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://model.invalid/openai/v1/responses", request.RequestUri!.ToString());
            Authorization = request.Headers.Authorization?.ToString();
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            if (Requests.Count > MaximumRequests) throw new InvalidOperationException("Unexpected extra model call.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"offline-fixture\",\"output\":" + Output + "}")
            };
        }
    }
}
