using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Looks up, in the company's own stored releases, the fourth quarter of revenue of each year a reader would
/// show as first filed (<see cref="FirstFiledRevenueYears"/>). The years are found again on every sweep, so a
/// newly restated one needs no one to name it. Purely local, no model and no EDGAR.
/// </summary>
[Service]
public class ReleaseStatedRevenueService
{
    // As the reader takes it: a later release reports a later quarter.
    private const int ReleaseWindowDays = 130;

    private readonly EquityIssuerRepository _issuerRepository;
    private readonly FinancialFactRepository _factRepository;
    private readonly StatementFactRepository _statementFactRepository;
    private readonly FinancialConceptRepository _conceptRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly ReleaseStatedRevenueRepository _statedRepository;
    private readonly RestatedRevenueCheckRepository _checkRepository;
    private readonly IFileManager _fileManager;

    public ReleaseStatedRevenueService(
        EquityIssuerRepository issuerRepository,
        FinancialFactRepository factRepository,
        StatementFactRepository statementFactRepository,
        FinancialConceptRepository conceptRepository,
        DocumentRepository documentRepository,
        ReleaseStatedRevenueRepository statedRepository,
        RestatedRevenueCheckRepository checkRepository,
        IFileManager fileManager
    )
    {
        _issuerRepository = issuerRepository;
        _factRepository = factRepository;
        _statementFactRepository = statementFactRepository;
        _conceptRepository = conceptRepository;
        _documentRepository = documentRepository;
        _statedRepository = statedRepository;
        _checkRepository = checkRepository;
        _fileManager = fileManager;
    }

    /// <summary>
    /// The issuers not looked at since <paramref name="since"/>, the longest ago first, and those of them whose
    /// annual reports state a year of revenue at two figures: the others have no year to look up.
    /// </summary>
    /// <param name="waiting">Issuers whose last lookup failed and whose next try is still ahead.</param>
    public async Task<(List<Guid> Page, List<Guid> Restated)> NextIssuers(
        DateTime since,
        int count,
        IReadOnlyCollection<Guid> waiting,
        CancellationToken cancellationToken
    )
    {
        var page = await (
            from issuer in _issuerRepository.GetAll()
            join check in _checkRepository.GetAll()
                on issuer.Id equals check.EquityIssuerId
                into checks
            from check in checks.DefaultIfEmpty()
            where
                !waiting.Contains(issuer.Id)
                && ((DateTime?)check.CheckedAt == null || check.CheckedAt < since)
            orderby (DateTime?)check.CheckedAt != null, check.CheckedAt, issuer.Id
            select issuer.Id
        )
            .Take(count)
            .ToListAsync(cancellationToken);
        if (page.Count == 0)
            return (page, []);

        var tags = new[]
        {
            BankTopLine.RevenueAlias,
            BankTopLine.NetInterestIncomeAlias,
            BankTopLine.NoninterestIncomeAlias,
        }
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var refs) ? refs : []
            )
            .Select(concept => concept.Tag)
            .Distinct()
            .ToList();
        var conceptIds = await _conceptRepository
            .GetAll()
            .Where(concept => tags.Contains(concept.Tag))
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
        var years = await _factRepository
            .GetByIssuerIds(page)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.DimensionsKey == ""
                && f.PeriodEnd >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinAnnual)
                // The forms FinancialFactSourcePriority.IsAnnualPeriodicForm names.
                && (
                    f.Form == DocumentType.TenK
                    || f.Form == DocumentType.TenKa
                    || f.Form == DocumentType.TwentyF
                    || f.Form == DocumentType.TwentyFa
                    || f.Form == DocumentType.FortyF
                    || f.Form == DocumentType.FortyFa
                )
            )
            .Select(f => new
            {
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.Unit,
                f.PeriodStart,
                f.PeriodEnd,
                f.Value,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        // A later report restates a year under the same tag or under another one, and a year's two tags alone
        // already differ where one covers a part; those issuers are looked at and found to have no such year.
        var restated = years
            .GroupBy(f => (f.EquityIssuerId, f.Unit, f.PeriodStart, f.PeriodEnd))
            .Where(year => year.Select(f => f.Value).Distinct().Skip(1).Any())
            .Select(year => year.Key.EquityIssuerId)
            .ToHashSet();
        return (page, page.FindAll(restated.Contains));
    }

    /// <summary>Records that the issuers were looked at, so that the sweep takes the others first.</summary>
    public async Task MarkChecked(
        IReadOnlyCollection<Guid> issuerIds,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var known = await _checkRepository
            .GetAll()
            .Where(check => issuerIds.Contains(check.EquityIssuerId))
            .ToListAsync(cancellationToken);
        foreach (var check in known)
            check.CheckedAt = now;
        _checkRepository.AddRange(
            issuerIds
                .Except(known.Select(check => check.EquityIssuerId))
                .Select(id => new RestatedRevenueCheck { EquityIssuerId = id, CheckedAt = now })
        );
        await _checkRepository.SaveChanges();
    }

    /// <summary>Looks up the issuer's years that need it and returns how many it looked up.</summary>
    public async Task<int> LookUp(Guid issuerId, CancellationToken cancellationToken)
    {
        var issuer = await _issuerRepository
            .GetAll()
            .AsNoTracking()
            .FirstAsync(stock => stock.Id == issuerId, cancellationToken);
        var years = await FirstFiledRevenueYears.Load(
            _statementFactRepository,
            _conceptRepository,
            issuerId,
            issuer.FiscalYearsFromReports,
            cancellationToken
        );
        if (years.Count == 0)
            return 0;

        var stored = await _statedRepository.GetByIssuerId(issuerId).ToListAsync(cancellationToken);
        var lookedUp = 0;
        foreach (var (end, currency) in years)
        {
            var until = end.AddDays(ReleaseWindowDays);
            var releases = await _documentRepository
                .GetEarningsReleasesByIssuerId(issuerId)
                .Where(release => release.ReportingDate > end && release.ReportingDate <= until)
                .OrderBy(release => release.ReportingDate)
                .ThenBy(release => release.Id)
                .ToListAsync(cancellationToken);
            var fingerprint = Fingerprint(releases);
            var known = stored.Where(row => row.PeriodEnd == end).ToList();
            // The unit a year is filed in can change without any release text changing, so the row is read for one unit.
            if (
                known is [{ Version: ReleaseStatedRevenue.CurrentVersion } row]
                && row.TextsFingerprint == fingerprint
                && row.Unit == currency
            )
                continue;

            var looked = await Read(issuerId, end, currency, releases, cancellationToken);
            looked.TextsFingerprint = fingerprint;
            _statedRepository.Delete(known);
            _statedRepository.Add(looked);
            await _statedRepository.SaveChanges();
            lookedUp++;
        }
        return lookedUp;
    }

    // A replaced text comes as another file under the same document.
    private static string Fingerprint(IEnumerable<Document> releases) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        '\n',
                        releases.Select(release =>
                            $"{release.Id}|{release.ContentId}|{release.LineCount > 0}"
                        )
                    )
                )
            )
        );

    // LookUp skips a stored row only when row.Unit matches currency, so Read must store the unit it was given.
    private async Task<ReleaseStatedRevenue> Read(
        Guid issuerId,
        DateOnly end,
        string currency,
        List<Document> releases,
        CancellationToken cancellationToken
    )
    {
        var row = new ReleaseStatedRevenue
        {
            EquityIssuerId = issuerId,
            PeriodEnd = end,
            Version = ReleaseStatedRevenue.CurrentVersion,
            Unit = currency,
        };
        // The one still without its text may state another figure, so the year stays unchecked until it is read.
        if (releases.Exists(release => release.LineCount == 0))
            return row;

        var stated = new List<(Guid Document, ReleaseFourthQuarterRevenue Revenue)>();
        foreach (var release in releases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await _fileManager.GetContent(release.Content);
            var text = bytes is { Length: > 0 } ? Encoding.UTF8.GetString(bytes) : string.Empty;
            var revenue = ReleaseFourthQuarterReader.ReadRevenue(
                text,
                release.ReportingDate,
                currency
            );
            if (
                revenue != null
                && Math.Abs(revenue.PeriodEnd.DayNumber - end.DayNumber)
                    <= ReleaseFourthQuarterRevenue.YearEndToleranceDays
            )
                stated.Add((release.Id, revenue));
        }

        // Two releases that differ state neither.
        if (
            ReleaseFourthQuarterRevenue.Single([.. stated.Select(one => one.Revenue)])
            is not { } first
        )
            return row;
        row.Quarter = first.Quarter;
        row.Year = first.Year;
        row.QuarterRounding = first.QuarterRounding;
        row.YearRounding = first.YearRounding;
        row.DocumentId = stated.First(one => ReferenceEquals(one.Revenue, first)).Document;
        row.SourceLine = first.SourceLine;
        row.SourceRow = first.SourceRow;
        return row;
    }
}
