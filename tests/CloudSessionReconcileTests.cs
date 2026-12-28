using System.Text.Json;
using Microsoft.Extensions.Configuration;
using AgentHarness.Frontend;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
namespace AgentHarness.Tests;
public sealed class CloudSessionReconcileTests
{
    [Theory]
    [InlineData("valid", true)]
    [InlineData("active", false)]
    [InlineData("resetting", false)]
    [InlineData("no-id", false)]
    [InlineData("no-end", false)]
    [InlineData("no-end-intent", false)]
    [InlineData("not-attempted", false)]
    [InlineData("old", false)]
    [InlineData("before-end", false)]
    [InlineData("end-before-request", false)]
    [InlineData("not-unknown", false)]
    [InlineData("wrong-pool", false)]
    [InlineData("enabled", false)]
    [InlineData("locked", false)]
    [InlineData("legacy", true)]
    [InlineData("future", false)]
    [InlineData("source", false)]
    [InlineData("operator", false)]
    [InlineData("missing-end", false)]
    [InlineData("end-mismatch", false)]
    public void ReleasedKnownIdRequiresPostEndAuthorityAndReopensWithoutReservation(string variant, bool pass)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-release-" + Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["Frontend:SessionStatePath"] = path, ["Frontend:SessionCheckoutEnabled"] = (variant == "enabled").ToString()
        }).Build();
        try
        {
            CloudSessionReceipt original;
            using (var journal = new CloudSessionJournal(path))
            {
                var row = journal.Reserve("o","c","pool","agent",key);
                original = journal.Update(row with { State = variant == "not-unknown" ? "Ending" : "Unknown", Attempted = variant != "not-attempted",
                    SessionId = variant == "no-id" ? null : "exact-known-id", EndRequested = variant != "no-end-intent", EndAttempted = variant != "no-end", Error = "release_readback_unverified", ReleaseReads = 10 });
            }
            var endAt = original.EndAttemptedAt ?? DateTimeOffset.UtcNow;
            if (variant == "legacy")
            {
                original = original with { EndAttemptedAt = null };
                File.WriteAllText(Path.Combine(path,"sessions.json"),JsonSerializer.Serialize(new[] { original },new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
            var observed = DateTimeOffset.UtcNow.AddMilliseconds(1);
            // Wait until observation is not future relative to command recording.
            Thread.Sleep(10);
            var args = new[] { "--key",key,"--pool",variant == "wrong-pool" ? "other" : "pool", "--active",variant == "active" ? "1" : "0",
                "--available",variant == "resetting" ? "0" : "1", "--observed-at",(variant == "old" ? original.RequestedAt : variant == "before-end" ? endAt.AddTicks(-1) : variant == "future" ? observed.AddDays(1) : observed).ToString("O"),
                "--operator",variant == "operator" ? "" : "Adam", "--source",variant == "source" ? "guess" : "graph-pool-sessionUsage", "--end-at",(variant == "end-before-request" ? original.RequestedAt.AddMinutes(-1) : variant == "end-mismatch" ? endAt.AddTicks(1) : endAt).ToString("O") };
            if (variant == "missing-end") args = args[..14];
            var before = File.ReadAllText(Path.Combine(path,"sessions.json"));
            using var held = variant == "locked" ? new CloudSessionJournal(path) : null;
            Assert.Equal(pass ? 0 : 1, CloudSessionReconcile.Run(config,args,new StringWriter(), released: true));
            if (!pass) Assert.Equal(before,File.ReadAllText(Path.Combine(path,"sessions.json")));
            else
            {
                using var reopened = new CloudSessionJournal(path);
                var row = reopened.Read("o","c")!;
                Assert.Equal("Ended-Released",row.State);
                Assert.Equal(original,row with { State = original.State, Reconciliation = null });
                Assert.NotNull(row.Reconciliation);
                Assert.Empty(reopened.Outstanding());
                Assert.Throws<BrowserPolicyException>(()=>reopened.Update(row with { State = "Starting" }));
                var services = new ServiceCollection().AddSingleton(reopened).BuildServiceProvider();
                using var snapshot = JsonDocument.Parse(JsonSerializer.Serialize(CloudSessions.Snapshot(services,"o","c")));
                Assert.Equal("ended",snapshot.RootElement.GetProperty("status").GetString());
                Assert.False(snapshot.RootElement.GetProperty("canEnd").GetBoolean());
                Assert.True(snapshot.RootElement.GetProperty("releaseVerified").GetBoolean());
                reopened.Reserve("o","next","pool","agent",Guid.NewGuid().ToString());
            }
        }
        finally { Directory.Delete(path,true); }
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("active", false)]
    [InlineData("wrong-pool", false)]
    [InlineData("old", false)]
    [InlineData("future", false)]
    [InlineData("source", false)]
    [InlineData("operator", false)]
    [InlineData("known-id", false)]
    [InlineData("not-unknown", false)]
    [InlineData("enabled", false)]
    [InlineData("locked", false)]
    public void OwnerCliRequiresAuthorityAndExclusiveLeaseAndPersistsTerminalEvidence(string variant, bool pass)
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-reconcile-" + Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["Frontend:SessionStatePath"] = path, ["Frontend:SessionCheckoutEnabled"] = (variant == "enabled").ToString()
        }).Build();
        try
        {
            using (var journal = new CloudSessionJournal(path))
            {
                var row = journal.Reserve("o", "c", "pool", "agent", key);
                journal.Update(row with { State = variant == "not-unknown" ? "Starting" : "Unknown", RequestedAt = row.RequestedAt,
                    Attempted = true, SessionId = variant == "known-id" ? "known-id" : null });
            }
            // Evidence must be newer than request; use current time for the valid fixture.
            var args = new[] {"--key",key,"--pool",variant == "wrong-pool" ? "other" : "pool", "--active",variant == "active" ? "1" : "0",
                "--available","1","--observed-at", (variant == "old" ? at : variant == "future" ? DateTimeOffset.UtcNow.AddDays(1) : DateTimeOffset.UtcNow).ToString("O"),
                "--operator",variant == "operator" ? "" : "Adam", "--source",variant == "source" ? "guess" : "graph-pool-sessionUsage"};
            var before = File.ReadAllText(Path.Combine(path,"sessions.json"));
            using var held = variant == "locked" ? new CloudSessionJournal(path) : null;
            var output = new StringWriter();
            Assert.Equal(pass ? 0 : 1, CloudSessionReconcile.Run(config, args, output));
            Assert.DoesNotContain("Exception", output.ToString());
            var after = File.ReadAllText(Path.Combine(path,"sessions.json"));
            if (!pass) Assert.Equal(before, after);
            else
            {
                Assert.Contains("Ended-NotAllocated", after);
                Assert.Contains("graph-pool-sessionUsage", after);
                Assert.Contains("Adam", after);
                using var reopened = new CloudSessionJournal(path);
                Assert.Empty(reopened.Outstanding());
                Assert.Equal(key, reopened.Read("o","c")!.Key);
                Assert.True(reopened.Read("o","c")!.Attempted);
                Assert.Null(reopened.Read("o","c")!.SessionId);
                reopened.Reserve("o","c2","pool","agent",Guid.NewGuid().ToString());
            }
        }
        finally { Directory.Delete(path,true); }
    }
}
