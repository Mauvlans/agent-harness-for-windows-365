using AgentHarness.Frontend;
using Xunit;
namespace AgentHarness.Tests;
public sealed class PresenterRequestBudgetTests
{
    [Fact]
    public void ThreeSecondPollingAndSseChatBurstsFitButAnotherPresenterIsIndependent()
    {
        var now=DateTimeOffset.UtcNow;var budget=new PresenterRequestBudget(120,()=>now);
        for(var n=0;n<20;n++){budget.Consume("presenter-a");budget.Consume("presenter-a");now=now.AddSeconds(3);}
        for(var n=0;n<80;n++)budget.Consume("presenter-a");
        // Rolling cutoff removes the earliest two admissions; pin the absolute cap.
        budget.Consume("presenter-a");budget.Consume("presenter-a");
        Assert.Equal("presenter_rate_limited",Assert.Throws<BrowserPolicyException>(()=>budget.Consume("presenter-a")).Message);
        budget.Consume("presenter-b");now=now.AddMinutes(1);budget.Consume("presenter-a");
    }
    [Fact]
    public void FrameBudgetAllowsTwentyThreeSecondReadsAndTenBurstAdmissions()
    {
        var now=DateTimeOffset.UtcNow;var budget=new PresenterRequestBudget(30,()=>now);
        for(var n=0;n<30;n++)budget.Consume("owner");
        Assert.Equal(429,Assert.Throws<BrowserPolicyException>(()=>budget.Consume("owner")).Status);
        now=now.AddSeconds(59);Assert.Throws<BrowserPolicyException>(()=>budget.Consume("owner"));
        now=now.AddSeconds(1);budget.Consume("owner");
    }
}
