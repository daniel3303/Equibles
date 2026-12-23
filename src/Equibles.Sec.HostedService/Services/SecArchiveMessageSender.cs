using System.Data;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Equibles.Messaging.Contracts.Sec;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>Explicit bounded recovery of committed, pending archive notifications.</summary>
public sealed class SecArchiveMessageSender(
    IServiceScopeFactory scopes,
    IBus bus,
    ILogger<SecArchiveMessageSender> logger
)
{
    private static readonly Uri Destination = new($"queue:{SecArchiveDocumentSaved.QueueName}");

    public async Task<SecArchiveReplayResult> ReplayPending(
        SecArchiveSelection selection,
        int limit,
        IReadOnlyCollection<string> accessions = null,
        string afterAccession = null,
        CancellationToken token = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var pending = GetPending(scope, selection, accessions);
        if (afterAccession != null)
        {
            var after = RequireAccession(afterAccession);
            pending = pending.Where(a => string.Compare(a.AccessionNumber, after) > 0);
        }

        var batch = await pending
            .OrderBy(a => a.AccessionNumber)
            .Select(a => new { a.DocumentId, a.AccessionNumber })
            .Take(limit)
            .ToListAsync(token);

        var sent = 0;
        var failed = 0;
        foreach (var row in batch)
        {
            switch (await TrySend(row.DocumentId, token))
            {
                case SendOutcome.Sent:
                    sent++;
                    break;
                case SendOutcome.Failed:
                    failed++;
                    break;
            }
        }

        return new(batch.Count, sent, failed, batch.LastOrDefault()?.AccessionNumber);
    }

    internal async Task<bool> HasPending(
        SecArchiveSelection selection,
        IReadOnlyCollection<string> accessions,
        CancellationToken token
    )
    {
        await using var scope = scopes.CreateAsyncScope();
        return await GetPending(scope, selection, accessions).AnyAsync(token);
    }

    private static IQueryable<SecArchiveDocument> GetPending(
        AsyncServiceScope scope,
        SecArchiveSelection selection,
        IReadOnlyCollection<string> accessions
    )
    {
        ArgumentNullException.ThrowIfNull(selection);
        var ciks = selection.Ciks.Select(SecArchiveStorage.RequireFilerCik).Distinct().ToArray();
        var forms = selection.Forms.Distinct(StringComparer.Ordinal).ToArray();
        if (
            ciks.Length == 0
            || forms.Length == 0
            || forms.Any(string.IsNullOrWhiteSpace)
            || selection.FiledFrom > selection.FiledThrough
        )
            throw new ArgumentException("Invalid SEC archive selection", nameof(selection));

        var archive = scope.ServiceProvider.GetRequiredService<SecArchiveDocumentRepository>();
        var pending = archive
            .GetAll()
            .Where(a =>
                a.SentAt == null
                && ciks.Contains(a.FilerCik)
                && forms.Contains(a.Form)
                && a.FilingDate >= selection.FiledFrom
                && a.FilingDate <= selection.FiledThrough
            );
        if (accessions != null)
        {
            var keys = accessions.Select(RequireAccession).Distinct().ToArray();
            pending = pending.Where(a => keys.Contains(a.AccessionNumber));
        }
        return pending;
    }

    internal async Task<SendOutcome> TrySend(Guid documentId, CancellationToken token)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var archive = scope.ServiceProvider.GetRequiredService<SecArchiveDocumentRepository>();
            await using var tx = await archive.CreateTransaction(
                IsolationLevel.ReadCommitted,
                token
            );
            var row = await archive.ClaimPending(documentId, token);
            if (row == null)
                return SendOutcome.Skipped;

            var issuerId = await scope
                .ServiceProvider.GetRequiredService<DocumentRepository>()
                .GetAll()
                .Where(d => d.Id == documentId)
                .Select(d => d.EquityIssuerId)
                .SingleAsync(token);
            var message = new SecArchiveDocumentSaved(
                row.DocumentId,
                issuerId,
                row.FilerCik,
                row.AccessionNumber,
                row.Form,
                row.FilingDate
            );
            var endpoint = await bus.GetSendEndpoint(Destination).WaitAsync(token);
            var identity = Pipe.Execute<SendContext<SecArchiveDocumentSaved>>(ctx =>
                ctx.MessageId = documentId
            );
            await endpoint.Send(message, identity, token);
            token.ThrowIfCancellationRequested();

            row.SentAt = DateTime.UtcNow;
            await archive.SaveChanges(token);
            await tx.CommitAsync(token);
            return SendOutcome.Sent;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Archive notification for document {DocumentId} is pending",
                documentId
            );
            return SendOutcome.Failed;
        }
    }

    private static string RequireAccession(string value) =>
        SecEdgarClient.CanonicalArchiveAccession(value)
        ?? throw new ArgumentException("Invalid SEC accession");

    internal enum SendOutcome
    {
        Skipped,
        Sent,
        Failed,
    }
}
