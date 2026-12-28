using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class CredentialExpiryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => "Studio:CredentialExpiry:" + v.Key, v => v.Value)).Build();

    [Fact]
    public void NoRecordedExpiriesIsUnknownNotHealthy()
    {
        var report = CredentialExpiry.Evaluate(Config(), Now);
        Assert.Equal("unknown", report.Status);
        Assert.Empty(report.Items);
    }

    [Fact]
    public void ClassifiesEachCredentialAndReportsWorstStatus()
    {
        var report = CredentialExpiry.Evaluate(Config(
            ("Model", "2027-06-30T00:00:00Z"),
            ("Blueprint", "2027-01-05T00:00:00Z"),
            ("Viewer", "2026-12-16T00:00:00Z")), Now);
        Assert.Equal("critical", report.Status);
        Assert.Equal("ok", report.Items.Single(i => i.Name == "Model").Status);
        Assert.Equal("warning", report.Items.Single(i => i.Name == "Blueprint").Status);
        Assert.Equal("critical", report.Items.Single(i => i.Name == "Viewer").Status);
        Assert.Equal(2, report.Items.Single(i => i.Name == "Viewer").DaysLeft);
    }

    [Fact]
    public void PastExpiryIsExpired()
    {
        var report = CredentialExpiry.Evaluate(Config(("Model", "2026-12-04T01:21:48Z")), Now);
        Assert.Equal("expired", report.Status);
        Assert.Equal("expired", report.Items.Single().Status);
    }

    [Theory]
    [InlineData("Model", "soon")]
    [InlineData("bad name!", "2027-01-01T00:00:00Z")]
    public void MalformedEntriesAreReportedAsInvalidNotIgnored(string name, string value)
    {
        var report = CredentialExpiry.Evaluate(Config((name, value)), Now);
        Assert.Equal("invalid", report.Status);
    }
}
