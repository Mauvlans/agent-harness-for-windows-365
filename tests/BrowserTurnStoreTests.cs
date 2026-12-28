using AgentHarness.Frontend;
using Xunit;

namespace AgentHarness.Tests;

public sealed class BrowserTurnStoreTests
{
    [Fact]
    public void CapacityRefusesBeforeAcceptanceAndKeepsExistingReceiptsReadable()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-capacity-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path, maxBytes: 800000);
            var id = store.Conversation("owner");
            BrowserPolicyException? error = null;
            for (var i = 0; i < 10; i++)
            {
                var before = store.Read("owner", id);
                try
                {
                    var receipt = store.Accept("owner", id, Guid.NewGuid().ToString(), new string('<', 8000));
                    store.Update("owner", id, receipt.TurnId, "completed", new string('<', 32000));
                }
                catch (BrowserPolicyException ex)
                {
                    error = ex;
                    Assert.Equal(before.Sequence, store.Read("owner", id).Sequence);
                    Assert.NotEmpty(store.Read("owner", id).Messages);
                    break;
                }
            }
            Assert.NotNull(error);
            Assert.Equal("storage_capacity", error.Message);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void ConcurrentSubmitsAcceptOnceAndRateLimitPersists()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-test-" + Guid.NewGuid());
        try
        {
            using var store = new BrowserTurnStore(path);
            var id = store.Conversation("owner");
            var key = Guid.NewGuid().ToString();
            var receipts = Enumerable.Range(0, 10).AsParallel().Select(_ => store.Accept("owner", id, key, "hello")).ToArray();
            Assert.Single(receipts.Select(r => r.TurnId).Distinct());
            store.Update("owner", id, receipts[0].TurnId, "completed");
            for (var i = 1; i < 20; i++)
            {
                var receipt = store.Accept("owner", id, Guid.NewGuid().ToString(), "turn");
                store.Update("owner", id, receipt.TurnId, "completed");
            }
            var error = Assert.Throws<BrowserPolicyException>(() => store.Accept("owner", id, Guid.NewGuid().ToString(), "excess"));
            Assert.Equal(429, error.Status);
            Assert.Equal("turn_rate_limit", error.Message);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void ReceiptSurvivesReopenAndNeverReplaysAnInterruptedTurn()
    {
        var path = Path.Combine(Path.GetTempPath(), "studio-test-" + Guid.NewGuid());
        string id, turn;
        var key = Guid.NewGuid().ToString();
        try
        {
            using (var store = new BrowserTurnStore(path))
            {
                id = store.Conversation("owner");
                turn = store.Accept("owner", id, key, "Hello").TurnId;
                Assert.Equal(turn, store.Accept("owner", id, key, "Hello").TurnId);
                Assert.Throws<BrowserPolicyException>(() => store.Accept("owner", id, key, "Different"));
                Assert.Throws<BrowserPolicyException>(() => store.Snapshot("intruder", id));
            }
            using var reopened = new BrowserTurnStore(path);
            Assert.Equal(turn, reopened.Accept("owner", id, key, "Hello").TurnId);
            Assert.Equal("failed", reopened.Read("owner", id).Turn!.Status);
            Assert.Empty(reopened.Pending());
        }
        finally { Directory.Delete(path, true); }
    }
}
