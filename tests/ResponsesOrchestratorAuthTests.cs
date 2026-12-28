using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using AgentHarness.ComputerUse;
using AgentHarness.Screenshare;
using AgentHarness.Telemetry.AgentEnrichment;
using Moq;
using Xunit;

namespace AgentHarness.Tests;

public class ResponsesOrchestratorAuthTests
{
    [Fact]
    public void ManagedIdentityDoesNotRequireAnApiKey()
    {
        var configuration = Configuration("ManagedIdentity");
        var orchestrator = new ResponsesOrchestrator(Mock.Of<IHttpClientFactory>(), configuration,
            NullLogger<ResponsesOrchestrator>.Instance,
            Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>());
        Assert.NotNull(orchestrator);
    }

    [Fact]
    public async Task ManagedIdentityAcquiresBearerForEveryRequestIncludingRetries()
    {
        var credential = new RotatingCredential();
        var handler = new RecordingHandler(retryFirst: true);
        using var client = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(client);
        var logger = new Mock<ILogger<ResponsesOrchestrator>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var orchestrator = new ResponsesOrchestrator(factory.Object,
            Configuration("ManagedIdentity", "unused-test-key"),
            logger.Object,
            Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>(), credential);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await RunTurnAsync(orchestrator, cancellation.Token);
        await RunTurnAsync(orchestrator, cancellation.Token);

        Assert.Equal(new[] { "Bearer synthetic-token-1", "Bearer synthetic-token-2", "Bearer synthetic-token-3" },
            handler.Authorizations);
        Assert.All(handler.ApiKeys, key => Assert.Null(key));
        Assert.Equal(3, credential.Contexts.Count);
        Assert.All(credential.Contexts, context =>
            Assert.Equal(new[] { "https://cognitiveservices.azure.com/.default" }, context.Scopes));
        Assert.All(credential.Cancellations, token => Assert.Equal(cancellation.Token, token));
        Assert.All(logger.Invocations.SelectMany(invocation => invocation.Arguments), argument =>
        {
            Assert.DoesNotContain("synthetic-token-", argument?.ToString() ?? "");
            Assert.DoesNotContain("unused-test-key", argument?.ToString() ?? "");
        });
    }

    [Theory]
    [InlineData("Unknown", "test-key", "AuthMode")]
    [InlineData("", "test-key", "AuthMode")]
    [InlineData("managedidentity", "test-key", "AuthMode")]
    [InlineData("ApiKey", "", "ApiKey")]
    [InlineData("ApiKey", "   ", "ApiKey")]
    [InlineData(null, null, "ApiKey")]
    public void InvalidConfigurationFailsClosed(string? authMode, string? apiKey, string expectedSetting)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ResponsesOrchestrator(
            Mock.Of<IHttpClientFactory>(), Configuration(authMode, apiKey),
            NullLogger<ResponsesOrchestrator>.Instance,
            Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>()));
        Assert.Contains($"AIServices:AzureOpenAI:{expectedSetting}", error.Message);
    }

    [Theory]
    [InlineData("ApiKey")]
    [InlineData(null)]
    public async Task ApiKeyModePreservesLocalFlowWithoutAcquiringTokens(string? authMode)
    {
        var credential = new RotatingCredential();
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("WebClient")).Returns(client);
        var orchestrator = new ResponsesOrchestrator(factory.Object, Configuration(authMode, "synthetic-key"),
            NullLogger<ResponsesOrchestrator>.Instance,
            Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>(), credential);

        await RunTurnAsync(orchestrator, CancellationToken.None);

        Assert.Equal(new[] { "synthetic-key" }, handler.ApiKeys);
        Assert.All(handler.Authorizations, authorization => Assert.Null(authorization));
        Assert.Empty(credential.Contexts);
    }

    [Fact]
    public async Task TokenAcquisitionFailureDoesNotFallBackToApiKey()
    {
        var credential = new Mock<TokenCredential>(MockBehavior.Strict);
        credential.Setup(c => c.GetTokenAsync(It.IsAny<TokenRequestContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Azure.Identity.AuthenticationFailedException("Synthetic acquisition failure."));
        var factory = new Mock<IHttpClientFactory>();
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        factory.Setup(f => f.CreateClient("WebClient")).Returns(client);
        var orchestrator = new ResponsesOrchestrator(factory.Object,
            Configuration("ManagedIdentity", "unused-test-key"), NullLogger<ResponsesOrchestrator>.Instance,
            Mock.Of<ITurnScopeAccessor>(), Mock.Of<IScreenshareTicketStore>(), credential.Object);

        await Assert.ThrowsAsync<Azure.Identity.AuthenticationFailedException>(() =>
            RunTurnAsync(orchestrator, CancellationToken.None));

        Assert.Empty(handler.ApiKeys);
        Assert.Empty(handler.Authorizations);
    }

    private static Task RunTurnAsync(ResponsesOrchestrator orchestrator, CancellationToken cancellationToken)
    {
        var context = new Mock<Microsoft.Agents.Builder.ITurnContext>();
        context.SetupGet(c => c.Activity).Returns(new Microsoft.Agents.Core.Models.Activity
        {
            ChannelId = Microsoft.Agents.Core.Models.Channels.Msteams,
            Recipient = new Microsoft.Agents.Core.Models.ChannelAccount
            {
                Role = Microsoft.Agents.Core.Models.RoleTypes.AgenticUser
            }
        });
        return orchestrator.RunAsync("auth-test", "Synthetic auth test", "Test instructions", [],
            _ => throw new InvalidOperationException("Unexpected tool reacquisition."),
            context.Object, null, null, cancellationToken);
    }

    private sealed class RotatingCredential : TokenCredential
    {
        public List<TokenRequestContext> Contexts { get; } = [];
        public List<CancellationToken> Cancellations { get; } = [];
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only async token acquisition is supported.");
        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Contexts.Add(requestContext);
            Cancellations.Add(cancellationToken);
            return ValueTask.FromResult(new AccessToken($"synthetic-token-{Contexts.Count}",
                DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class RecordingHandler(bool retryFirst = false) : HttpMessageHandler
    {
        public List<string?> Authorizations { get; } = [];
        public List<string?> ApiKeys { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString());
            ApiKeys.Add(request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null);
            Assert.Equal("https://model.invalid/openai/v1/responses", request.RequestUri!.ToString());
            var response = new HttpResponseMessage(retryFirst && Authorizations.Count == 1
                ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"test-response\",\"output\":[]}")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        }
    }

    private static IConfiguration Configuration(string? authMode, string? apiKey = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AIServices:AzureOpenAI:Endpoint"] = "https://model.invalid",
            ["AIServices:AzureOpenAI:DeploymentName"] = "test-model",
            ["AIServices:AzureOpenAI:AuthMode"] = authMode,
            ["AIServices:AzureOpenAI:ApiKey"] = apiKey,
            // Managed identity names its user-assigned client ID; no secret, no developer-credential chain.
            ["AZURE_CLIENT_ID"] = "44444444-4444-4444-8444-444444444444"
        }).Build();
}
