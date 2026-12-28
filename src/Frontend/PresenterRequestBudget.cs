namespace AgentHarness.Frontend;

// Rolling per-presenter budget, not a proxy-IP/global quota. SSE consumes one
// admission, not one per event; End/lease retirement never spend this budget.
internal sealed class PresenterRequestBudget(int limit, Func<DateTimeOffset>? clock = null)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> windows = new();
    internal void Consume(string owner)
    {
        lock (gate)
        {
            var now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
            foreach (var key in windows.Where(p => p.Value.Count == 0 || p.Value.Last() <= now.AddMinutes(-1)).Select(p => p.Key).ToArray()) windows.Remove(key);
            if (!windows.TryGetValue(owner, out var queue))
            {
                if (windows.Count >= 128) throw new BrowserPolicyException(429, "presenter_budget_capacity");
                windows.Add(owner, queue = new());
            }
            while(queue.TryPeek(out var first) && first <= now.AddMinutes(-1)) queue.Dequeue();
            if(queue.Count >= limit) throw new BrowserPolicyException(429, "presenter_rate_limited");
            queue.Enqueue(now);
        }
    }
}
