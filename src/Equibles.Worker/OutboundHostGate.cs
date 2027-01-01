using System.Collections.Concurrent;
using Equibles.Core.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Worker;

/// <summary>
/// Process-wide politeness gate for outbound scraping. Two jobs, both keyed by registrable domain:
/// <list type="bullet">
/// <item>throttle — space requests to a host by <see cref="OutboundHostGateOptions.MinIntervalMilliseconds"/>
/// so a burst from our single egress IP (e.g. the IR probe's 11 path/subdomain candidates) doesn't trip
/// the host's rate limiter;</item>
/// <item>cooldown — when a host DID rate-limit us (Cloudflare 1015 / HTTP 429), park it for
/// <see cref="OutboundHostGateOptions.CooldownMinutes"/> so every lane stops hitting it.</item>
/// </list>
/// Registered as a singleton and shared across all scraper lanes (IR discovery, webcast/slides capture,
/// IR-flow) because the ban is IP-wide. In-memory: a cooldown does not survive a worker restart, which
/// is acceptable — the throttle prevents re-tripping it quickly anyway; a caller that keeps a cooldown
/// of its own restores it with <see cref="ParkUntil"/>. A park only ever extends: no call shortens one in force.
/// </summary>
public sealed class OutboundHostGate
{
    private readonly OutboundHostGateOptions _options;
    private readonly ILogger<OutboundHostGate> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, HostState> _hosts = new();

    public OutboundHostGate(
        IOptions<OutboundHostGateOptions> options,
        ILogger<OutboundHostGate> logger
    )
        : this(options, logger, TimeProvider.System) { }

    public OutboundHostGate(
        IOptions<OutboundHostGateOptions> options,
        ILogger<OutboundHostGate> logger,
        TimeProvider timeProvider
    )
    {
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Waits until a request to <paramref name="url"/>'s host is allowed (at least the min interval
    /// since the last one), or throws <see cref="HostCoolingDownException"/> when the host is parked in
    /// a rate-limit cooldown. Call immediately before each outbound request.
    /// </summary>
    public async Task WaitForTurn(string url, CancellationToken cancellationToken)
    {
        var key = HostKey(url);
        if (key == null)
            return;

        var state = _hosts.GetOrAdd(key, _ => new HostState());

        ThrowIfCoolingDown(key, state);

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            // Re-check under the lock: another caller may have recorded a cooldown while we queued.
            ThrowIfCoolingDown(key, state);

            var minInterval = TimeSpan.FromMilliseconds(
                Math.Max(0, _options.MinIntervalMilliseconds)
            );
            var elapsed = _timeProvider.GetUtcNow() - state.LastRequest;
            if (elapsed < minInterval)
            {
                await Task.Delay(minInterval - elapsed, _timeProvider, cancellationToken);

                // Re-check before advancing LastRequest: an in-flight caller on the same domain
                // can record a cooldown during the throttle delay, and a refused turn must not
                // push back the next allowed request once cooldown expires.
                ThrowIfCoolingDown(key, state);
            }

            state.LastRequest = _timeProvider.GetUtcNow();
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>Parks <paramref name="url"/>'s host for the cooldown window after it rate-limited us.</summary>
    public void RecordRateLimited(string url)
    {
        var key = HostKey(url);
        if (key == null)
            return;

        var state = _hosts.GetOrAdd(key, _ => new HostState());
        var until = Extend(
            state,
            _timeProvider.GetUtcNow().AddMinutes(Math.Max(1, _options.CooldownMinutes))
        );
        _logger.LogWarning(
            "Outbound host {Host} rate-limited us; cooling down until {Until:u}",
            key,
            until
        );
    }

    /// <summary>
    /// Parks <paramref name="url"/>'s host until <paramref name="until"/>, for a caller that sets the end
    /// itself, such as one restoring a cooldown it kept across a restart. A longer cooldown already in
    /// force is kept, and a time that is not in the future parks nothing.
    /// </summary>
    public void ParkUntil(string url, DateTimeOffset until)
    {
        var key = HostKey(url);
        if (key == null || until <= _timeProvider.GetUtcNow())
            return;

        var state = _hosts.GetOrAdd(key, _ => new HostState());
        var parked = Extend(state, until);
        _logger.LogInformation(
            "Outbound host {Host} parked by its caller until {Until:u}",
            key,
            parked
        );
    }

    /// <summary>True when the host is currently parked in a rate-limit cooldown.</summary>
    public bool IsCoolingDown(string url)
    {
        var key = HostKey(url);
        return key != null
            && _hosts.TryGetValue(key, out var state)
            && ReadCooldownUntil(state) is { } until
            && _timeProvider.GetUtcNow() < until;
    }

    // Under the host's lock, so a concurrent call can never replace a later end with an earlier one.
    private static DateTimeOffset Extend(HostState state, DateTimeOffset until)
    {
        lock (state.CooldownLock)
        {
            if (state.CooldownUntil is not { } current || current < until)
                state.CooldownUntil = until;
            return state.CooldownUntil.Value;
        }
    }

    // DateTimeOffset? is larger than a machine word, so read under CooldownLock to prevent torn reads.
    private static DateTimeOffset? ReadCooldownUntil(HostState state)
    {
        lock (state.CooldownLock)
            return state.CooldownUntil;
    }

    private void ThrowIfCoolingDown(string key, HostState state)
    {
        if (ReadCooldownUntil(state) is { } until && _timeProvider.GetUtcNow() < until)
            throw new HostCoolingDownException(key, until);
    }

    /// <summary>
    /// Keyed by who runs the server: a rate-limit ban is per Cloudflare zone (apex), so
    /// investors.bjs.com and bjs.com share one cooldown, and so do all buckets of one storage platform,
    /// while one blocked site never parks every company under its registry's suffix.
    /// </summary>
    internal static string HostKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return null;

        return RegistrableDomain.OperatorOf(uri.Host);
    }

    private sealed class HostState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public object CooldownLock { get; } = new();
        public DateTimeOffset LastRequest { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset? CooldownUntil { get; set; }
    }
}
