using System.Data;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Comparisons for a single guarded metadata transaction. Discard the scope and prepare again
/// after a concurrency exception. The caller owns the transaction and its commit or rollback.
/// </summary>
public sealed class PreparedReportMoves
{
    private readonly RepeatedReportMarker _marker;
    private readonly RepeatedReportRepository _repository;
    private readonly Dictionary<Guid, ReportMove> _changes;
    private readonly ReportKey[] _groups;
    private ReportCopy[] _before;
    private ReportCopy[] _after;
    private ReportLink[] _links;
    private Dictionary<Guid, string> _digests;

    internal PreparedReportMoves(
        RepeatedReportMarker marker,
        RepeatedReportRepository repository,
        IReadOnlyCollection<ReportMove> changes
    )
    {
        _marker = marker;
        _repository = repository;
        _changes = changes.ToDictionary(change => change.DocumentId);
        _groups = changes
            .SelectMany(change => new[] { change.Before, change.After })
            .Where(key => key.Eligible)
            .Distinct()
            .ToArray();
    }

    internal async Task Prepare(CancellationToken cancellationToken)
    {
        if (_repository.HasActiveTransaction())
            throw new InvalidOperationException(
                "Prepare report moves before opening the transaction."
            );

        _before = await ReadCopies(cancellationToken);
        var byId = _before.ToDictionary(copy => copy.DocumentId);
        foreach (var change in _changes.Values)
            if (!byId.TryGetValue(change.DocumentId, out var copy) || copy.Key != change.Before)
                throw Changed();

        _after = _before
            .Select(copy =>
                _changes.TryGetValue(copy.DocumentId, out var change)
                    ? copy with
                    {
                        Key = change.After,
                    }
                    : copy
            )
            .ToArray();
        _links = await ReadLinks(cancellationToken);
        _digests = await _marker.ReadDigests(
            _after.Where(copy => copy.Key.Eligible),
            _links
                .Where(link => link.Valid)
                .Select(link => (link.DocumentId, link.StandingDocumentId, link.ContentVersion)),
            cancellationToken
        );
    }

    /// <summary>
    /// Call first inside the same scope's read-committed transaction, after any external issuer
    /// lease. The callback must guard its own evidence and persist just the expected metadata
    /// changes on this connection. Roll back on any exception, including a changed group.
    /// </summary>
    /// <exception cref="DbUpdateConcurrencyException">
    /// The groups, inputs or marks changed. Roll back and prepare again from a fresh scope.
    /// </exception>
    public async Task Apply(
        Func<CancellationToken, Task> writeMetadata,
        CancellationToken cancellationToken
    )
    {
        var transaction = _repository.GetCurrentTransaction();
        if (
            transaction == null
            || transaction.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted
        )
            throw new InvalidOperationException(
                "Report moves require a read-committed transaction."
            );

        var identities = _changes
            .Values.SelectMany(change => new[] { change.Before, change.After })
            .Concat(_links.SelectMany(link => new[] { link.Copy, link.Standing }));
        var ids = _before
            .Select(copy => copy.DocumentId)
            .Concat(_links.SelectMany(link => new[] { link.DocumentId, link.StandingDocumentId }))
            .Distinct()
            .ToArray();
        await _repository.Lock(identities, ids, cancellationToken);

        // A newly discovered member could sort before a lock we already hold. Never extend
        // the lock set after waiting, even if the new copy has the same text.
        if (
            !(await ReadCopies(cancellationToken)).SequenceEqual(_before)
            || !(await ReadLinks(cancellationToken)).SequenceEqual(_links)
        )
            throw Changed();

        await writeMetadata(cancellationToken);
        if (
            !ReferenceEquals(_repository.GetCurrentTransaction(), transaction)
            || !(await ReadCopies(cancellationToken)).SequenceEqual(_after)
        )
            throw Changed();

        // A pair must have belonged together on both sides of the move to retain the
        // one-reader rewrite exception. Newly reunited documents need direct text proof.
        var current = await ReadLinks(cancellationToken);
        if (current.Length != _links.Length)
            throw Changed();
        for (var index = 0; index < current.Length; index++)
        {
            var link = current[index];
            var prior = _links[index];
            var expected = prior with
            {
                Copy = _changes.GetValueOrDefault(prior.DocumentId)?.After ?? prior.Copy,
                Standing =
                    _changes.GetValueOrDefault(prior.StandingDocumentId)?.After ?? prior.Standing,
            };
            if (link != expected)
                throw Changed();
            if (
                (!prior.Valid || !link.Valid)
                && await _repository.Clear(link, cancellationToken) != 1
            )
                throw Changed();
        }

        foreach (var key in _groups)
            await _marker.Compare(
                key,
                _after.Where(copy => copy.Key == key).ToList(),
                rebuildOlderTexts: false,
                _digests,
                cancellationToken
            );
    }

    private async Task<ReportCopy[]> ReadCopies(CancellationToken cancellationToken)
    {
        var copies = await _repository
            .GetCopies(_changes.Keys.ToArray())
            .ToDictionaryAsync(copy => copy.DocumentId, cancellationToken);
        foreach (var key in _groups)
        {
            foreach (var copy in await _repository.GetCopies(key).ToListAsync(cancellationToken))
                copies[copy.DocumentId] = copy;
        }
        return copies.Values.OrderBy(copy => copy.DocumentId).ToArray();
    }

    private Task<ReportLink[]> ReadLinks(CancellationToken cancellationToken)
    {
        var ids = _before.Select(copy => copy.DocumentId).ToArray();
        var touching = _repository
            .GetAll()
            .Where(mark => ids.Contains(mark.DocumentId) || ids.Contains(mark.StandingDocumentId));
        return _repository
            .GetLinks(touching.OrderBy(mark => mark.DocumentId))
            .ToArrayAsync(cancellationToken);
    }

    private static DbUpdateConcurrencyException Changed() =>
        new("Report groups changed. Roll back and prepare the moves again.");
}
