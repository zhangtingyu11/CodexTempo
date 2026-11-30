namespace CodexTempo;

// A full bucket can arrive with a moving reset deadline. A new deadline alone
// does not confirm a refill before the previously reported deadline.
internal sealed class GeminiQuotaWindow
{
    private LimitWindow? _confirmed;
    private DateTimeOffset? _increaseSince;
    private DateTimeOffset _lastRead;
    private double _candidateRemaining;

    public LimitWindow? Observe(LimitWindow? current, DateTimeOffset now)
    {
        var continuous = now >= _lastRead && now - _lastRead <= TimeSpan.FromSeconds(30);
        _lastRead = now;
        if (current is null || current.ResetsAt <= now)
        {
            _increaseSince = null;
            return null;
        }

        if (_confirmed is { } previous && previous.ResetsAt > now &&
            current.RemainingPercent > previous.RemainingPercent + 0.000001)
        {
            if (!continuous || _increaseSince is null || current.RemainingPercent > _candidateRemaining + 0.000001)
                _increaseSince = now;
            _candidateRemaining = current.RemainingPercent;
            if (now - _increaseSince.Value < TimeSpan.FromMinutes(1))
                return previous with { IncreasePending = true };
        }

        _increaseSince = null;
        _confirmed = current;
        return current;
    }

    public static string PercentText(LimitWindow value) =>
        value.RemainingPercent is >= 99.5 and < 100 ? ">99%" : $"{value.RemainingPercent:0}%";

    internal static bool RunSelfTest()
    {
        var now = DateTimeOffset.UnixEpoch;
        var low = new LimitWindow(22, 300, now.AddHours(2));
        var full = new LimitWindow(0, 300, now.AddHours(5));
        var state = new GeminiQuotaWindow();
        state.Observe(low, now);
        var spike = state.Observe(full, now.AddSeconds(10));
        var back = state.Observe(low, now.AddSeconds(20));
        for (var t = 30; t < 90; t += 10)
            if (state.Observe(full with { ResetsAt = full.ResetsAt.AddSeconds(t) }, now.AddSeconds(t))?.IncreasePending != true)
                return false;
        var sustained = state.Observe(full, now.AddSeconds(90));
        state.Observe(low, now.AddSeconds(100));
        return spike is { IncreasePending: true, RemainingPercent: 78 } && back == low &&
            sustained == full && state.Observe(full, low.ResetsAt) == full &&
            PercentText(full with { UsedPercent = .2 }) == ">99%" && PercentText(full) == "100%";
    }
}
