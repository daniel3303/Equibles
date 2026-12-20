using System.Text.RegularExpressions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Stores the cover-page details of a parsed Schedule 13D or 13G, replacing any earlier copy of
/// the same accession. Writes run in their own scope so they never touch a caller's change tracker.
/// </summary>
[Service]
public partial class BeneficialOwnershipDetailWriter
{
    private const int CodeListLength = 64;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BeneficialOwnershipDetailWriter> _logger;

    public BeneficialOwnershipDetailWriter(
        IServiceScopeFactory scopeFactory,
        ILogger<BeneficialOwnershipDetailWriter> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public Task Write(Parsed13DGFiling filing, CancellationToken cancellationToken) =>
        Replace(ToEntity(filing), cancellationToken);

    /// <summary>
    /// Updates only the versioned XML share-count fields on an already-stored filing during replay,
    /// leaving the existing filing metadata and reporting persons untouched.
    /// </summary>
    public async Task UpdateXmlReplayFields(
        Parsed13DGFiling filing,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var title = Truncate(filing.SecuritiesClassTitle, 500);
        await dbContext
            .Set<BeneficialOwnershipFiling>()
            .Where(row => row.AccessionNumber == filing.AccessionNumber && !row.IsUnreadable)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(row => row.SecuritiesClassTitle, title)
                        .SetProperty(
                            row => row.IssuerSuppliedSharesOutstanding,
                            filing.IssuerSuppliedSharesOutstanding
                        )
                        .SetProperty(
                            row => row.IssuerSuppliedSharesOutstandingAsOf,
                            filing.IssuerSuppliedSharesOutstandingAsOf
                        )
                        .SetProperty(row => row.XmlParserVersion, filing.XmlParserVersion),
                cancellationToken
            );
    }

    /// <summary>
    /// Advances <c>XmlParserVersion</c> on an already-stored filing whose replay failed (404, empty,
    /// or unparseable) without wiping the good filing or its reporting persons and without starving
    /// the replay queue.
    /// </summary>
    public async Task MarkXmlReplayAttempted(
        string accessionNumber,
        int xmlParserVersion,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await dbContext
            .Set<BeneficialOwnershipFiling>()
            .Where(row => row.AccessionNumber == accessionNumber && !row.IsUnreadable)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.XmlParserVersion, xmlParserVersion),
                cancellationToken
            );
    }

    /// <summary>
    /// Records one title-only read of a stored filing that has no title: the title, how the read
    /// ended, when a failed one is due again and how many failed, and nothing else. A filing that carries an
    /// issuer-supplied share count is never written, because only its count makes
    /// <c>SharesOutstandingProvider</c> read a title.
    /// </summary>
    public async Task WriteClassTitle(
        string accessionNumber,
        ClassTitleReadStatus status,
        string title,
        DateTime? retryAt,
        int failedReads,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var stored = Truncate(title, 500);
        await dbContext
            .Set<BeneficialOwnershipFiling>()
            .Where(row =>
                row.AccessionNumber == accessionNumber
                && row.SecuritiesClassTitle == null
                && row.IssuerSuppliedSharesOutstanding == null
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(row => row.SecuritiesClassTitle, stored)
                        .SetProperty(row => row.ClassTitleReadStatus, status)
                        .SetProperty(row => row.ClassTitleRetryAt, retryAt)
                        .SetProperty(row => row.ClassTitleFailedReads, failedReads),
                cancellationToken
            );
    }

    /// <summary>Records an accession whose document EDGAR no longer serves or that cannot be parsed.</summary>
    public Task WriteUnreadable(
        string accessionNumber,
        FilingType filingType,
        DateOnly filingDate,
        string filerCik,
        CancellationToken cancellationToken,
        int? xmlParserVersion = null
    ) =>
        Replace(
            new BeneficialOwnershipFiling
            {
                AccessionNumber = accessionNumber,
                FilingType = filingType,
                FilingDate = filingDate,
                FilerCik = filerCik?.TrimStart('0'),
                // No title outcome: a pre-XML filing also lands here under the XML document's name,
                // so the title replay still has to try both documents.
                IsUnreadable = true,
                XmlParserVersion = xmlParserVersion,
            },
            cancellationToken
        );

    /// <summary>
    /// Parks a pre-XML filing the text reader refused: the header facts it could read, the reason
    /// and the reader version, with no reporting persons, so nothing imports it until a later
    /// reader version reads it again.
    /// </summary>
    public Task WriteRefused(Schedule13DGTextParse parse, CancellationToken cancellationToken)
    {
        var filing = parse.Filing;
        return Replace(
            new BeneficialOwnershipFiling
            {
                AccessionNumber = filing.AccessionNumber,
                FilingType = filing.FilingType,
                IsAmendment = filing.IsAmendment,
                FilingDate = filing.FilingDate,
                FilerCik = Truncate(filing.FilerCik?.TrimStart('0'), 16),
                IssuerCik = Truncate(filing.IssuerCik?.TrimStart('0'), 16),
                IsUnreadable = true,
                ClassTitleReadStatus = ClassTitleReadStatus.Refused,
                ParserVersion = filing.TextParserVersion,
                RefusalReason = Truncate(parse.RefusalReason, 128),
            },
            cancellationToken
        );
    }

    /// <summary>
    /// The realtime path's write: a failure is logged and left to the detail sync, so it never
    /// costs the filing's holdings import.
    /// </summary>
    public async Task TryWrite(Parsed13DGFiling filing, CancellationToken cancellationToken)
    {
        try
        {
            await Write(filing, cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogWarning(
                exception,
                "Could not store 13D/13G details for {Accession}; the detail sync will retry",
                filing.AccessionNumber
            );
        }
    }

    internal static BeneficialOwnershipFiling ToEntity(Parsed13DGFiling filing)
    {
        var lead = Realtime13DGArchiveBuilder.SelectLeadPerson(filing);
        var entity = new BeneficialOwnershipFiling
        {
            AccessionNumber = filing.AccessionNumber,
            FilingType = filing.FilingType,
            IsAmendment = filing.IsAmendment,
            FilingDate = filing.FilingDate,
            DateOfEvent = filing.DateOfEvent == DateOnly.MinValue ? null : filing.DateOfEvent,
            FilerCik = Truncate(filing.FilerCik, 16),
            IssuerCik = Truncate(filing.IssuerCik, 16),
            IssuerCusip = Truncate(filing.IssuerCusip, 16),
            SecuritiesClassTitle = Truncate(filing.SecuritiesClassTitle, 500),
            ClassTitleReadStatus = string.IsNullOrEmpty(filing.SecuritiesClassTitle)
                ? ClassTitleReadStatus.NotStated
                : ClassTitleReadStatus.Stated,
            IssuerSuppliedSharesOutstanding = filing.IssuerSuppliedSharesOutstanding,
            IssuerSuppliedSharesOutstandingAsOf = filing.IssuerSuppliedSharesOutstandingAsOf,
            XmlParserVersion = filing.XmlParserVersion,
            Rules = ParseRules(filing.RuleDesignations),
            FilingPersonTypes = ReportingPersonTypeCodes.Parse(
                filing.FilingPersonTypeCodes,
                out var unrecognizedFilingCodes
            ),
            UnrecognizedFilingPersonTypeCodes = Truncate(unrecognizedFilingCodes, CodeListLength),
            ParserVersion = filing.TextParserVersion,
        };

        for (var ordinal = 0; ordinal < filing.ReportingPersons.Count; ordinal++)
        {
            var person = filing.ReportingPersons[ordinal];
            entity.ReportingPersons.Add(
                new BeneficialOwnershipReportingPerson
                {
                    Ordinal = ordinal,
                    Cik = Truncate(person.Cik, 16),
                    Name = Truncate(person.Name, 512),
                    Types = ReportingPersonTypeCodes.Parse(person.TypeCodes, out var unrecognized),
                    UnrecognizedTypeCodes = Truncate(unrecognized, CodeListLength),
                    CitizenshipOrOrganization = Truncate(person.CitizenshipOrOrganization, 64),
                    SoleVotingPower = person.SoleVotingPower,
                    SharedVotingPower = person.SharedVotingPower,
                    SoleDispositivePower = person.SoleDispositivePower,
                    SharedDispositivePower = person.SharedDispositivePower,
                    AggregateAmountOwned = person.AggregateAmountOwned,
                    PercentOfClass = person.PercentOfClass,
                    IsLead = ReferenceEquals(person, lead),
                }
            );
        }

        return entity;
    }

    internal static Schedule13GRules ParseRules(IEnumerable<string> designations)
    {
        var rules = Schedule13GRules.None;
        foreach (var designation in designations ?? [])
        {
            foreach (Match match in RulePattern().Matches(designation ?? ""))
            {
                rules |= char.ToLowerInvariant(match.Groups[1].Value[0]) switch
                {
                    'b' => Schedule13GRules.QualifiedInstitution,
                    'c' => Schedule13GRules.PassiveInvestor,
                    _ => Schedule13GRules.ExemptInvestor,
                };
            }
        }

        return rules;
    }

    private async Task Replace(
        BeneficialOwnershipFiling entity,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var strategy = dbContext.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                dbContext.ChangeTracker.Clear();
                await using var transaction = await dbContext.Database.BeginTransactionAsync(
                    cancellationToken
                );
                // Persons go with their filing through the foreign key's ON DELETE CASCADE.
                await dbContext
                    .Set<BeneficialOwnershipFiling>()
                    .Where(row => row.AccessionNumber == entity.AccessionNumber)
                    .ExecuteDeleteAsync(cancellationToken);
                dbContext.Add(entity);
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
        }
        catch (DbUpdateException exception)
            when (exception.InnerException
                    is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
            )
        {
            // A concurrent writer stored the same accession first; both read the same document.
            _logger.LogDebug(
                "13D/13G details for {Accession} were stored concurrently",
                entity.AccessionNumber
            );
        }
    }

    private static string Truncate(string value, int length) =>
        string.IsNullOrEmpty(value) ? null : value.TruncateToFit(length);

    [GeneratedRegex(@"13d-1\s*\(\s*([bcd])\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex RulePattern();
}
