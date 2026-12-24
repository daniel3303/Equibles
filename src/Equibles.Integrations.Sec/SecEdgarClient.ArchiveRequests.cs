using System.Globalization;
using System.Net.Http;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec.Contracts;
using Microsoft.Extensions.Configuration;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    // Set for the length of a slice. It flows into the storage callback too, so an asset the
    // callback fetches waits behind live work like every other request of the slice.
    private static readonly AsyncLocal<ArchiveRequestLane> ArchiveLane = new();
    private static readonly SecBackgroundAdmission ArchiveAdmission = new();

    private readonly double _archiveRequestsPerSecond;
    private readonly int _archiveMaxOutstanding;

    private static double ReadArchiveRate(IConfiguration configuration) =>
        double.TryParse(
            configuration["Sec:ArchiveRequestsPerSecond"],
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var rate
        )
        && double.IsFinite(rate)
        && rate > 0
            ? rate
            : 1;

    private static int ReadArchiveMaxOutstanding(IConfiguration configuration) =>
        int.TryParse(configuration["Sec:ArchiveMaxOutstandingRequests"], out var count) && count > 0
            ? count
            : 1;

    /// <summary>Live work took over; the slice returns with what it has saved.</summary>
    private sealed class ArchiveYieldException : Exception;

    /// <summary>
    /// The slice may send no further listing request. <paramref name="retryAfter"/> is the wait SEC's
    /// last answer calls for, null when it answered well.
    /// </summary>
    private sealed class ArchiveListingSpentException(TimeSpan? retryAfter) : Exception
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private sealed class ArchiveRequestLane(
        ISecArchiveRequestGate gate,
        int maxListingRequests,
        double requestsPerSecond,
        int maxOutstanding
    )
    {
        private int _listingRequests;
        private IDisposable _reading;
        private volatile bool _closed;

        public int ListingRequests => Volatile.Read(ref _listingRequests);
        public int RemainingListingRequests => maxListingRequests - ListingRequests;

        public void ThrowIfEnded()
        {
            if (Ended.IsCancellationRequested)
                throw new ArchiveYieldException();
        }

        /// <summary>Null once the slice is over, so work it left running requests like anyone else.</summary>
        public ArchiveRequest Start(string url, HttpCompletionOption completion) =>
            _closed ? null : new(this, url, completion);

        public void Close()
        {
            _closed = true;
            FinishReading();
        }

        /// <summary>Frees the slot of a response whose body the slice reads itself.</summary>
        public void FinishReading() => Interlocked.Exchange(ref _reading, null)?.Dispose();

        /// <summary>One request with its retries. Holds an admission slot only while it is outstanding.</summary>
        internal sealed class ArchiveRequest(
            ArchiveRequestLane lane,
            string url,
            HttpCompletionOption completion
        ) : IDisposable
        {
            private readonly bool _isListing = url.StartsWith(
                BaseUrl + "/submissions/",
                StringComparison.Ordinal
            );
            private SecBackgroundAdmission.Slot _slot;

            public async Task Admit(RateLimiter rateLimiter, CancellationToken cancellationToken)
            {
                Release();
                RequireListingAllowance(null);
                while (true)
                {
                    var turn =
                        lane.Gate == null
                            ? CancellationToken.None
                            : await lane.Gate.WaitForTurn(cancellationToken)
                                ?? throw new ArchiveYieldException();
                    using var admission = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        turn,
                        lane.Ended
                    );
                    try
                    {
                        _slot = await ArchiveAdmission.Enter(
                            lane.RequestsPerSecond,
                            lane.MaxOutstanding,
                            admission.Token
                        );
                        await rateLimiter.WaitAsync(urgent: false, admission.Token);
                        _slot.MarkSent();
                        if (_isListing)
                            Interlocked.Increment(ref lane._listingRequests);
                        return;
                    }
                    catch (OperationCanceledException)
                        when (!cancellationToken.IsCancellationRequested)
                    {
                        // Live work started while this request was still waiting.
                        Release();
                    }
                }
            }

            public async Task Pause(TimeSpan delay, CancellationToken cancellationToken)
            {
                Release();
                RequireListingAllowance(delay);
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    lane.Ended
                );
                try
                {
                    await Task.Delay(delay, pause.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ArchiveYieldException();
                }
            }

            public void Dispose()
            {
                if (completion == HttpCompletionOption.ResponseHeadersRead)
                    lane._reading = Interlocked.Exchange(ref _slot, null);
                else
                    Release();
            }

            // Every request counts, a retry like a first attempt.
            private void RequireListingAllowance(TimeSpan? retryAfter)
            {
                if (_isListing && lane.RemainingListingRequests <= 0)
                    throw new ArchiveListingSpentException(retryAfter);
            }

            private void Release() => Interlocked.Exchange(ref _slot, null)?.Dispose();
        }

        private ISecArchiveRequestGate Gate { get; } = gate;
        private CancellationToken Ended { get; } = gate?.Ended ?? CancellationToken.None;
        private double RequestsPerSecond { get; } = requestsPerSecond;
        private int MaxOutstanding { get; } = maxOutstanding;
    }
}
