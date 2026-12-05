using System.Text.Json;

namespace FactoryFileRelay;

internal enum DiscoveryRetryDecision { Attempt, Waiting, Exhausted }
internal sealed record DiscoveryRetryPolicy(int MaxAttempts, TimeSpan Delay);
internal sealed record DiscoveryRetryState(int Attempts, DateTimeOffset NextAttempt);

internal sealed class DiscoveryRetryBudget(WorkStore store, DiscoveryRetryPolicy policy, TimeProvider clock,
    string taskId, string scope)
{
    private readonly WorkKey key = new(WorkOperation.DiscoveryRetry, taskId, "discovery", scope);

    public DiscoveryRetryDecision TryReserve()
    {
        if (policy.MaxAttempts <= 0 || policy.Delay <= TimeSpan.Zero)
            throw new ArgumentException("Invalid discovery retry policy.");

        var saved = store.Find(key);
        var previous = saved is null ? new DiscoveryRetryState(0, DateTimeOffset.MinValue) :
            JsonSerializer.Deserialize<DiscoveryRetryState>(saved.Intent)
            ?? throw new InvalidDataException("Saved discovery retry state is invalid.");
        if (previous.Attempts < 0)
            throw new InvalidDataException("Saved discovery retry count is invalid.");
        if (previous.Attempts >= policy.MaxAttempts)
            return DiscoveryRetryDecision.Exhausted;

        var now = clock.GetUtcNow();
        if (now < previous.NextAttempt)
            return DiscoveryRetryDecision.Waiting;

        // Reserve before I/O, so termination during discovery does not refund an attempt.
        store.SaveDiscoveryRetry(key, new DiscoveryRetryState(previous.Attempts + 1, now + policy.Delay));
        return DiscoveryRetryDecision.Attempt;
    }

    public void Reset() => store.SaveDiscoveryRetry(key, new DiscoveryRetryState(0, DateTimeOffset.MinValue));
}
