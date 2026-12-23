namespace Equibles.Integrations.Sec;

/// <summary>
/// A second, lower ceiling for background archive requests, taken before the shared SEC limiter:
/// that limiter alone would let a backlog use every slot live work leaves free.
/// </summary>
internal sealed class SecBackgroundAdmission
{
    private static readonly TimeSpan LookAgain = TimeSpan.FromMilliseconds(50);
    private readonly Lock _lock = new();
    private int _outstanding;
    private bool _starting;
    private DateTime _nextStart = DateTime.MinValue;

    public async Task<Slot> Enter(
        double requestsPerSecond,
        int maxOutstanding,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan wait;
            lock (_lock)
            {
                wait = _nextStart - DateTime.UtcNow;
                // One at a time up to the send: two that waited for the shared limiter together would
                // otherwise start together, however far apart they were let in here.
                if (_starting || _outstanding >= maxOutstanding)
                    wait = wait > LookAgain ? wait : LookAgain;
                else if (wait <= TimeSpan.Zero)
                {
                    _outstanding++;
                    _starting = true;
                    return new Slot(this, TimeSpan.FromSeconds(1 / requestsPerSecond));
                }
            }
            await Task.Delay(wait, cancellationToken);
        }
    }

    internal sealed class Slot(SecBackgroundAdmission owner, TimeSpan interval) : IDisposable
    {
        private int _released;
        private bool _sent;

        /// <summary>Starts the pause to the next request; an admission that was abandoned costs none.</summary>
        public void MarkSent()
        {
            lock (owner._lock)
            {
                _sent = true;
                owner._starting = false;
                owner._nextStart = DateTime.UtcNow + interval;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            lock (owner._lock)
            {
                owner._outstanding--;
                if (!_sent)
                    owner._starting = false;
            }
        }
    }
}
