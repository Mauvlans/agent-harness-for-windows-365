using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserModelTransportTests
{
    [Fact]
    public void IdlePoolExpiresBeforeSlowDesktopGapAndKeepsRedirectsDisabled()
    {
        using var handler = BrowserModelTransport.CreateHandler();
        Assert.InRange(handler.PooledConnectionIdleTimeout.TotalSeconds, 1, 5);
        Assert.False(handler.AllowAutoRedirect);
    }
    [Fact]
    public async Task OnlyOnePreHeaderResetRetryWithIdenticalBodyAndAuthentication()
    {
        var handler = new FailureHandler(Reset);
        using var client = new HttpClient(handler);
        using var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => BrowserModelTransport.SendAsync(client, request, default));
        Assert.Equal(2, handler.Calls);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        Assert.All(handler.Keys, key => Assert.Equal("offline-key", key));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherTransportFailuresAndHttpErrorStatusesAreNotRetried(bool status)
    {
        var handler = new FailureHandler(() => status ? new HttpRequestException("private", Reset(), HttpStatusCode.BadRequest) : new HttpRequestException("private"));
        using var client = new HttpClient(handler);
        using var request = Request();
        await Assert.ThrowsAsync<HttpRequestException>(() => BrowserModelTransport.SendAsync(client, request, default));
        Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task CancelledTurnIsNotRetried()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new FailureHandler(() => { cancellation.Cancel(); return Reset(); });
        using var client = new HttpClient(handler);
        using var request = Request();
        await Assert.ThrowsAnyAsync<Exception>(() => BrowserModelTransport.SendAsync(client, request, cancellation.Token));
        Assert.Equal(1, handler.Calls);
    }
    [Theory]
    [InlineData("upstream_connection_reset")]
    [InlineData("upstream_http_error")]
    [InlineData("upstream_io_error")]
    [InlineData("turn_cancelled_or_timeout")]
    [InlineData("opaqueCredential")]
    public void FailureActivityUsesClosedVocabularyWithoutProviderDetail(string value)
    {
        var activity = ActivityProjection.Create(1, ActivityKind.ChatFailed, value);
        Assert.Equal(value == "opaqueCredential" ? "chat_upstream" : value, activity.Category);
        Assert.Null(activity.Detail);
    }
    private static HttpRequestException Reset() => new("private", new IOException("private", new SocketException((int)SocketError.ConnectionReset)));
    private static HttpRequestMessage Request()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://fixture.invalid/responses") { Content = JsonContent.Create(new { input = "completed desktop result", store = false }) };
        request.Headers.Add("api-key", "offline-key");
        return request;
    }
    private sealed class FailureHandler(Func<Exception> failure) : HttpMessageHandler
    {
        internal int Calls;
        internal List<string> Bodies = [], Keys = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            Keys.Add(request.Headers.GetValues("api-key").Single());
            throw failure();
        }
    }
}
