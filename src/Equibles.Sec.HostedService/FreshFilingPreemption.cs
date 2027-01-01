using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.HostedService.Contracts;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Orders one scraping cycle so no backlog filing is read while a flagged filing waits. A full pass reads every
/// unread filing and polls the feed between them; each company the poll flags gets a fresh pass, which reads only
/// recent filings and never polls. A company a fresh pass left older filings for gets its full pass later, between
/// companies. Running whole passes inside one another starved early-flagged filings behind fund-trust backlogs.
/// </summary>
internal sealed class FreshFilingPreemption
{
    private readonly Func<Task<List<EquityIssuer>>> _pollFresh;
    private readonly Func<EquityIssuer, Task> _processFull;
    private readonly Func<EquityIssuer, Task<bool>> _processFresh;
    private readonly CancellationToken _cancellationToken;
    private readonly ISecArchiveWorkSignal _archiveSignal;
    private readonly HashSet<Guid> _processed = [];
    private readonly List<EquityIssuer> _awaitingFullPass = [];
    private bool _freshPassInFlight;
    private bool _pollInFlight;

    /// <param name="processFresh">Reads only recent filings; true when it left older filings unread.</param>
    public FreshFilingPreemption(
        Func<Task<List<EquityIssuer>>> pollFresh,
        Func<EquityIssuer, Task> processFull,
        Func<EquityIssuer, Task<bool>> processFresh,
        CancellationToken cancellationToken,
        ISecArchiveWorkSignal archiveSignal = null
    )
    {
        _pollFresh = pollFresh;
        _processFull = processFull;
        _processFresh = processFresh;
        _cancellationToken = cancellationToken;
        _archiveSignal = archiveSignal;
    }

    public bool WasProcessed(EquityIssuer company) => _processed.Contains(company.Id);

    /// <summary>Lets background archive work run beside the backlog that follows the first fresh passes.</summary>
    public void CompleteInitialFreshPass() => _archiveSignal?.CompleteInitialFreshPass();

    public async Task Process(EquityIssuer company)
    {
        _processed.Add(company.Id);
        _awaitingFullPass.RemoveAll(c => c.Id == company.Id);
        await _processFull(company);
    }

    public async Task ProcessFresh(EquityIssuer company)
    {
        _freshPassInFlight = true;
        bool leftOlderFilings;
        try
        {
            leftOlderFilings = await _processFresh(company);
        }
        finally
        {
            _freshPassInFlight = false;
        }

        if (!leftOlderFilings)
            _processed.Add(company.Id);
        else if (!_processed.Contains(company.Id) && _awaitingFullPass.All(c => c.Id != company.Id))
            _awaitingFullPass.Add(company);
    }

    /// <summary>
    /// Gives every company the feed flags now a fresh pass, the company whose full pass is running included: its
    /// enumeration predates the flag, and its own backlog must not hold its new filing. Inside a fresh pass or
    /// its own poll, whose requests can wait out a failure and call it again, it does nothing, so passes nest one
    /// level at most.
    /// </summary>
    public async Task RunFresh()
    {
        if (_cancellationToken.IsCancellationRequested || _freshPassInFlight || _pollInFlight)
            return;

        using var freshWork = _archiveSignal?.EnterFreshWork();
        // Any poll failure during shutdown must not escape into the filing loop: its per-type catch would skip
        // the rest of the company's filings, and the company would still be stamped as synced.
        List<EquityIssuer> fresh;
        _pollInFlight = true;
        try
        {
            fresh = await _pollFresh();
        }
        catch (Exception) when (_cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            _pollInFlight = false;
        }

        foreach (var company in fresh)
        {
            if (_cancellationToken.IsCancellationRequested)
                return;
            await ProcessFresh(company);
        }
    }

    public async Task DrainFullPasses()
    {
        while (_awaitingFullPass.Count > 0 && !_cancellationToken.IsCancellationRequested)
        {
            await RunFresh();
            if (_awaitingFullPass.Count == 0)
                return;
            await Process(_awaitingFullPass[0]);
        }
    }
}
