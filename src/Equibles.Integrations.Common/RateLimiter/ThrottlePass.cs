using System.Net;

namespace Equibles.Integrations.Common.RateLimiter;

/// <summary>
/// One request's turn through a <see cref="ThrottleGate"/>. The host's answer is reported as soon as its status
/// and headers arrive, so callers waiting on a probe are not held for the length of its body.
/// </summary>
public sealed class ThrottlePass : IDisposable
{
    private readonly ThrottleGate _gate;
    private bool _settled;

    internal ThrottlePass(ThrottleGate gate, long closure, bool isProbe)
    {
        _gate = gate;
        Closure = closure;
        IsProbe = isProbe;
    }

    internal long Closure { get; }

    internal bool IsProbe { get; }

    /// <summary>
    /// Reports the host's answer. A 429 closes the gate; the closure it opened is returned, or null when the gate
    /// had already closed since this request was let through.
    /// </summary>
    public ThrottleClosure? Answer(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (_settled)
            return null;
        _settled = true;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return _gate.Refused(this, response.Headers.RetryAfter);
        _gate.Answered(this);
        return null;
    }

    public void Dispose()
    {
        if (_settled)
            return;
        _settled = true;
        _gate.Released(this);
    }
}
