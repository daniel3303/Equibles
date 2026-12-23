using System.Net.Http.Headers;

namespace Equibles.Integrations.Common.RateLimiter;

/// <summary>A closure of a <see cref="ThrottleGate"/>: the refusals in a row, how long the gate stays closed, and
/// what the host stated.</summary>
public readonly record struct ThrottleClosure(
    int Refusals,
    TimeSpan Pause,
    RetryConditionHeaderValue RetryAfter
);
