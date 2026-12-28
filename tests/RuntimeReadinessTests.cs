using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Microsoft.Identity.Client;
using Xunit;

namespace AgentHarness.Tests;

public sealed class RuntimeReadinessTests
{
    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Frontend:McpAudience"]="da81128c-e5b5-4f9e-8d89-50d906f107c5",
        ["TokenValidation:TenantId"]="11111111-1111-4111-8111-111111111111",
        ["Frontend:AgentUserId"]="22222222-2222-4222-8222-222222222222",
        ["AIServices:AzureOpenAI:Endpoint"]="https://fixture.openai.azure.com/",
        ["AIServices:AzureOpenAI:DeploymentName"]="fixture-model"
    }).Build();
    private static string Token(string audience="da81128c-e5b5-4f9e-8d89-50d906f107c5") => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
        aud=audience, tid="11111111-1111-4111-8111-111111111111", oid="22222222-2222-4222-8222-222222222222", scp="Tools.ListInvoke.All"
    }))).TrimEnd('=').Replace('+','-').Replace('/','_') + ".test";
    [Fact]
    public async Task DiscoveryReceiptRequiresExpectedAgentUserAndAudienceBeforeMcp()
    {
        var calls=0;
        var result=await RuntimeReadiness.CheckMcpAsync(Config(), () => Task.FromResult(Token("wrong")), () => {calls++;return Task.FromResult(new[]{"tool"});});
        Assert.False(result.Pass);Assert.Equal("token_claim_mismatch",result.Error);Assert.Equal(0,calls);
        var good=await RuntimeReadiness.CheckMcpAsync(Config(), () => Task.FromResult(Token()), () => Task.FromResult(new[]{"a","b"}));
        Assert.True(good.Pass);Assert.Equal(2,good.ToolCount);
    }
    [Fact]
    public async Task FailureReceiptsNeverEchoRawProviderErrorsOrAcceptEmptyTools()
    {
        var result=await RuntimeReadiness.CheckMcpAsync(Config(), () => throw new MsalServiceException("invalid_client", "secret-error-text"), () => Task.FromResult(new[]{"a"}));
        Assert.False(result.Pass);Assert.Equal("identity_error",result.Error);
        Assert.DoesNotContain("secret-error-text",JsonSerializer.Serialize(result));
        var empty=await RuntimeReadiness.CheckMcpAsync(Config(), () => Task.FromResult(Token()), () => Task.FromResult(Array.Empty<string>()));
        Assert.False(empty.Pass);Assert.Equal("empty_tools",empty.Error);
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task ModelUsesTinyNonstoredResponsesRequestWithoutToolsAndRequiresRealOutput(bool success)
    {
        var handler=new Handler(success);using var http=new HttpClient(handler);
        var result=await RuntimeReadiness.CheckModelAsync(Config(),http,()=>Task.FromResult("synthetic-model-token"),CancellationToken.None);
        Assert.Equal(success,result.Pass);
        Assert.Equal(success,null==result.Error);
        Assert.Equal(success,result.ReplyOk);
        Assert.True(handler.Called);
        Assert.DoesNotContain("synthetic-model-token",JsonSerializer.Serialize(result));
    }
    private sealed class Handler(bool success):HttpMessageHandler
    {
        public bool Called;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Called=true;
            Assert.Equal("https://fixture.openai.azure.com/openai/v1/responses",request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer synthetic-model-token",request.Headers.Authorization!.ToString());
            var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.Equal(32,body.GetProperty("max_output_tokens").GetInt32());
            Assert.False(body.TryGetProperty("tools",out _));
            Assert.Equal("fixture-model",body.GetProperty("model").GetString());
            return new HttpResponseMessage(success?HttpStatusCode.OK:HttpStatusCode.Forbidden) {Content=new StringContent(success?"{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}]}":"secret-error-text")};
        }
    }
}
