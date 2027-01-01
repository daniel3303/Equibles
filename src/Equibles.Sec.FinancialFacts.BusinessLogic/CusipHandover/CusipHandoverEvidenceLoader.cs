using System.Text.RegularExpressions;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// Reads what the handover rules weigh. Small tables are read whole, so the rules can follow a
/// number to any symbol; cover-page statements, 13F titles and filed reports are read for one slice
/// of issuers at a time.
/// </summary>
[Service]
public partial class CusipHandoverEvidenceLoader
{
    /// <summary>8-K item 1.03, bankruptcy or receivership.</summary>
    public const string BankruptcyItem = "1.03";

    private const string UnitedStates = "US";
    private const string InvestmentCompany = "investment";
    private const int SymbolsPerQuery = 900;
    private const int NumbersPerTitleQuery = 20;

    // Enough for every filer of several quarters; reading all positions moved no verdict.
    private const int TitlePositionsPerNumber = 2000;

    private static readonly DocumentType[] EightKs = [DocumentType.EightK, DocumentType.EightKa];

    private static readonly DocumentType[] Reports =
    [
        DocumentType.TenK,
        DocumentType.TenQ,
        DocumentType.EightK,
        DocumentType.TwentyF,
        DocumentType.SixK,
        DocumentType.FortyF,
    ];

    private readonly EquityIssuerRepository _issuers;
    private readonly EquityIssuerTickerEvidenceRepository _statements;
    private readonly FailToDeliverCusipSpanRepository _spans;
    private readonly IssuerSecurityRegistrationRepository _registrations;
    private readonly BeneficialOwnershipFilingDetailRepository _ownershipFilings;
    private readonly InstitutionalHoldingRepository _holdings;
    private readonly DocumentRepository _documents;

    public CusipHandoverEvidenceLoader(
        EquityIssuerRepository issuers,
        EquityIssuerTickerEvidenceRepository statements,
        FailToDeliverCusipSpanRepository spans,
        IssuerSecurityRegistrationRepository registrations,
        BeneficialOwnershipFilingDetailRepository ownershipFilings,
        InstitutionalHoldingRepository holdings,
        DocumentRepository documents
    )
    {
        _issuers = issuers;
        _statements = statements;
        _spans = spans;
        _registrations = registrations;
        _ownershipFilings = ownershipFilings;
        _holdings = holdings;
        _documents = documents;
    }

    /// <summary>The issuers the rules know: those with a main US line that are no investment company.</summary>
    public static IQueryable<EquityIssuer> InDirectory(IQueryable<EquityIssuer> issuers) =>
        issuers.Where(issuer =>
            UsEquityDirectory.MainLine(issuer).MarketCountryCode == UnitedStates
            && (issuer.EntityType == null || issuer.EntityType.ToLower() != InvestmentCompany)
        );

    public async Task<CusipHandoverDirectory> LoadDirectory(CancellationToken cancellationToken)
    {
        var presentations = await InDirectory(_issuers.GetIssuerRows().AsNoTracking())
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Cik,
                issuer.SecondaryCiks,
                UsEquityDirectory.MainLine(issuer).Ticker,
                UsEquityDirectory.MainLine(issuer).EquitySecurityId,
                UsEquityDirectory.MainLine(issuer).Security.Cusip,
            })
            .ToListAsync(cancellationToken);
        var issuers = presentations.ToDictionary(
            row => row.Id,
            row => new CusipHandoverIssuer(
                row.Ticker,
                row.Cusip?.ToUpperInvariant(),
                CusipHandoverIssuer.CiksOf(row.Cik, row.SecondaryCiks)
            )
        );
        var mainSecurities = presentations.Select(row => row.EquitySecurityId).ToHashSet();

        var claims = await _issuers
            .GetListedCusips()
            .AsNoTracking()
            .Select(claim => new
            {
                claim.EquityIssuerId,
                claim.ListedTicker,
                Cusip = claim.Cusip.ToUpper(),
            })
            .ToListAsync(cancellationToken);
        var aliases = await _issuers
            .GetCusipAliases()
            .AsNoTracking()
            .Select(alias => new { alias.EquityIssuerId, Cusip = alias.Cusip.ToUpper() })
            .ToListAsync(cancellationToken);
        var listings = await _issuers
            .GetListings()
            .AsNoTracking()
            .Where(listing => listing.MarketCountryCode == UnitedStates)
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.EquitySecurityId,
                Cusip = listing.Security.Cusip.ToUpper(),
                listing.Ticker,
                listing.DelistedOn,
            })
            .ToListAsync(cancellationToken);
        var securities = await _issuers
            .GetSecurities()
            .AsNoTracking()
            .Where(security => security.Cusip != null)
            .Select(security => new { security.EquityIssuerId, Cusip = security.Cusip.ToUpper() })
            .ToListAsync(cancellationToken);
        var holders = claims
            .Select(row => (row.EquityIssuerId, row.Cusip))
            .Concat(aliases.Select(row => (row.EquityIssuerId, row.Cusip)))
            .Concat(securities.Select(row => (row.EquityIssuerId, row.Cusip)))
            .Distinct()
            .ToList();

        var cases = claims
            .Select(row => new CusipHandoverCase(
                row.EquityIssuerId,
                row.ListedTicker,
                row.Cusip,
                IsClaim: true
            ))
            .Concat(
                listings
                    .Where(row =>
                        row.Cusip != null && !mainSecurities.Contains(row.EquitySecurityId)
                    )
                    .Select(row => new CusipHandoverCase(
                        row.EquityIssuerId,
                        row.Ticker,
                        row.Cusip,
                        IsClaim: false
                    ))
            )
            .Where(row =>
                issuers.TryGetValue(row.IssuerId, out var issuer)
                && TickerNormalizer.ArchiveSymbol(row.ListedTicker)
                    != TickerNormalizer.ArchiveSymbol(issuer.MainTicker)
            )
            .DistinctBy(row => (row.IssuerId, row.ListedTicker, row.Cusip));

        return new CusipHandoverDirectory
        {
            Archive = await LoadArchive(cancellationToken),
            Issuers = issuers,
            Cases = cases.ToLookup(row => row.IssuerId),
            Aliases = aliases.ToLookup(row => row.EquityIssuerId, row => row.Cusip),
            OwnCusips = holders.ToLookup(row => row.EquityIssuerId, row => row.Cusip),
            CusipHolders = holders.ToLookup(
                row => row.Cusip,
                row => row.EquityIssuerId,
                StringComparer.Ordinal
            ),
            Listings = listings.ToLookup(
                row => row.EquityIssuerId,
                row => (row.Ticker, row.DelistedOn)
            ),
            Registrations = await LoadRegistrations(cancellationToken),
            OwnershipSubjects = await LoadOwnershipSubjects(cancellationToken),
            Successions = await LoadSuccessions(cancellationToken),
        };
    }

    /// <summary>
    /// The complete evidence of the given issuers, but for what only EDGAR's own filing lists say.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, CusipHandoverEvidence>> LoadEvidence(
        CusipHandoverDirectory directory,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var evidence = issuerIds.ToDictionary(id => id, directory.Evidence);
        var numbers = evidence.ToDictionary(
            entry => entry.Key,
            entry => ReachableNumbers(entry.Value)
        );

        var symbols = evidence
            .Values.SelectMany(issuer => issuer.Listings.Select(listing => listing.Key))
            .Concat(
                numbers
                    .Values.SelectMany(reachable => reachable)
                    .SelectMany(directory.Archive.OfCusip)
                    .Select(span => span.Symbol)
            )
            .Concat(
                issuerIds
                    .SelectMany(id =>
                        directory
                            .Listings[id]
                            .Select(listing => listing.Ticker)
                            .Concat(directory.Cases[id].Select(judged => judged.ListedTicker))
                            .Append(directory.Issuers[id].MainTicker)
                    )
                    .SelectMany(Spellings)
            )
            .Where(symbol => symbol.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var statements = await LoadStatements(symbols, cancellationToken);
        var titles = await LoadFiledTitles(numbers, cancellationToken);
        var eightKs = await LoadEightKs(issuerIds, cancellationToken);
        var oldestReports = await _documents
            .GetAll()
            .Where(document =>
                issuerIds.Contains(document.EquityIssuerId)
                && Reports.Contains(document.DocumentType)
            )
            .GroupBy(document => document.EquityIssuerId)
            .Select(group => new
            {
                IssuerId = group.Key,
                On = group.Min(document => document.ReportingDate),
            })
            .ToDictionaryAsync(row => row.IssuerId, row => row.On, cancellationToken);

        return evidence.ToDictionary(
            entry => entry.Key,
            entry =>
                entry.Value with
                {
                    Statements = statements,
                    FiledTitles = titles[entry.Key]
                        .ToLookup(title => title.Cusip, StringComparer.Ordinal),
                    StoredEightKs = eightKs[entry.Key].Select(filing => filing.On).ToList(),
                    StoredBankruptcies = eightKs[entry.Key]
                        .Where(filing => filing.Bankruptcy)
                        .Select(filing => filing.On)
                        .ToList(),
                    OldestStoredReportOn = oldestReports.TryGetValue(entry.Key, out var oldest)
                        ? oldest
                        : null,
                }
        );
    }

    /// <summary>
    /// The titles 13F filers give the numbers the issuers hold, and the issuers' stored 8-Ks: all
    /// that the verdicts on unrecorded numbers need beside the directory and the cover pages.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, CusipHandoverEvidence>> LoadOwnEvidence(
        CusipHandoverDirectory directory,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var titles = await LoadFiledTitles(
            issuerIds.ToDictionary(
                id => id,
                id => directory.OwnCusips[id].ToHashSet(StringComparer.Ordinal)
            ),
            cancellationToken
        );
        var eightKs = await LoadEightKs(issuerIds, cancellationToken);
        return issuerIds.ToDictionary(
            id => id,
            id =>
                directory.Evidence(id) with
                {
                    FiledTitles = titles[id].ToLookup(title => title.Cusip, StringComparer.Ordinal),
                    StoredEightKs = eightKs[id].Select(filing => filing.On).ToList(),
                    StoredBankruptcies = eightKs[id]
                        .Where(filing => filing.Bankruptcy)
                        .Select(filing => filing.On)
                        .ToList(),
                }
        );
    }

    // The numbers a handover of this issuer can pass through: its own, those that traded under its
    // main symbol, and those of the same issuer number under any symbol either traded under.
    private static HashSet<string> ReachableNumbers(CusipHandoverEvidence evidence)
    {
        var archive = evidence.Archive;
        var numbers = evidence
            .OwnCusips.Concat(
                archive
                    .OfSymbol(TickerNormalizer.ArchiveSymbol(evidence.MainTicker))
                    .Select(span => span.Cusip)
            )
            .ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(numbers);
        while (pending.TryDequeue(out var number))
        {
            var kin = archive
                .OfCusip(number)
                .SelectMany(span => archive.OfSymbol(span.Symbol))
                .Select(span => span.Cusip)
                .Where(other => CusipIdentity.SameIssuer(other, number));
            foreach (var other in kin)
            {
                if (numbers.Add(other))
                    pending.Enqueue(other);
            }
        }
        return numbers;
    }

    // A cover page states a class symbol as "BRK-B", "BRK.B" or "BRKB"; the archive only as "BRKB".
    private static IEnumerable<string> Spellings(string ticker)
    {
        var upper = ticker.ToUpperInvariant();
        return
        [
            upper,
            upper.Replace('.', '-'),
            upper.Replace('-', '.'),
            TickerNormalizer.ArchiveSymbol(ticker),
        ];
    }

    private async Task<CusipSpanArchive> LoadArchive(CancellationToken cancellationToken) =>
        new(
            await _spans
                .GetAll()
                .AsNoTracking()
                .Select(span => new CusipSpan(
                    span.Cusip,
                    span.Symbol,
                    span.FirstSettledOn,
                    span.LastSettledOn
                ))
                .ToListAsync(cancellationToken)
        );

    private async Task<ILookup<Guid, RegisteredSecurity>> LoadRegistrations(
        CancellationToken cancellationToken
    )
    {
        var rows = await _registrations
            .GetAll()
            .AsNoTracking()
            .OrderByDescending(row => row.FiledDate)
            .ThenBy(row => row.TradingSymbol)
            .Select(row => new
            {
                row.Id,
                row.EquityIssuerId,
                row.TradingSymbol,
                row.Title,
                row.AccessionNumber,
            })
            .ToListAsync(cancellationToken);
        var readInFull = (
            await _registrations
                .GetCommonTitlesReadInFull()
                .Select(row => row.Id)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        return rows.ToLookup(
            row => row.EquityIssuerId,
            row => new RegisteredSecurity(
                TickerNormalizer.ArchiveSymbol(row.TradingSymbol),
                row.Title ?? string.Empty,
                StoredRegistrationTitle.Classify(row.Title, readInFull.Contains(row.Id)),
                AmericanDepositary().IsMatch(row.Title ?? string.Empty),
                row.AccessionNumber
            )
        );
    }

    private async Task<ILookup<string, OwnershipSubject>> LoadOwnershipSubjects(
        CancellationToken cancellationToken
    )
    {
        var rows = await _ownershipFilings
            .GetAll()
            .Where(filing => filing.IssuerCusip != null && filing.IssuerCik != null)
            .GroupBy(filing => new { Cusip = filing.IssuerCusip.ToUpper(), filing.IssuerCik })
            .Select(group => new
            {
                group.Key.Cusip,
                group.Key.IssuerCik,
                Filers = group.Select(filing => filing.FilerCik).Distinct().Count(),
                Filings = group.Count(),
            })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(
            row => row.Cusip,
            row => new OwnershipSubject(row.IssuerCik.TrimStart('0'), row.Filers, row.Filings),
            StringComparer.Ordinal
        );
    }

    private async Task<ILookup<Guid, RegistrantSuccession>> LoadSuccessions(
        CancellationToken cancellationToken
    )
    {
        var rows = await _issuers
            .GetSuccessions()
            .AsNoTracking()
            .Select(row => new
            {
                row.EquityIssuerId,
                row.HandoverOn,
                row.ReleasedCusip,
                row.SuccessorCik,
            })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(
            row => row.EquityIssuerId,
            row => new RegistrantSuccession(
                row.HandoverOn,
                row.ReleasedCusip?.ToUpperInvariant(),
                row.SuccessorCik?.TrimStart('0')
            )
        );
    }

    private async Task<SymbolStatements> LoadStatements(
        IReadOnlyCollection<string> symbols,
        CancellationToken cancellationToken
    )
    {
        var statements = new SymbolStatements();
        foreach (var chunk in symbols.Chunk(SymbolsPerQuery))
        {
            var rows = await _statements
                .GetByTickers(chunk)
                .Select(row => new
                {
                    row.EquityIssuerId,
                    row.Ticker,
                    row.FiledDate,
                })
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
                statements.Add(
                    TickerNormalizer.ArchiveSymbol(row.Ticker),
                    row.EquityIssuerId,
                    row.FiledDate
                );
        }
        return statements;
    }

    private async Task<ILookup<Guid, FiledTitleCount>> LoadFiledTitles(
        IReadOnlyDictionary<Guid, HashSet<string>> numbers,
        CancellationToken cancellationToken
    )
    {
        var pairs = numbers.SelectMany(entry =>
            entry.Value.Select(cusip => (IssuerId: entry.Key, Cusip: cusip))
        );
        var titles = new List<(Guid IssuerId, FiledTitleCount Title)>();
        foreach (var chunk in pairs.Chunk(NumbersPerTitleQuery))
        {
            var rows = await _holdings.Get13FClassTitles(
                chunk.Select(pair => pair.IssuerId).ToList(),
                chunk.Select(pair => pair.Cusip).ToList(),
                TitlePositionsPerNumber,
                cancellationToken
            );
            titles.AddRange(
                rows.Select(row =>
                    (row.EquityIssuerId, new FiledTitleCount(row.Cusip, row.Title, row.Filers))
                )
            );
        }
        return titles.ToLookup(entry => entry.IssuerId, entry => entry.Title);
    }

    private async Task<ILookup<Guid, (DateOnly On, bool Bankruptcy)>> LoadEightKs(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var rows = await _documents
            .GetAll()
            .Where(document =>
                issuerIds.Contains(document.EquityIssuerId)
                && EightKs.Contains(document.DocumentType)
                && document.Items != null
            )
            .Select(document => new
            {
                document.EquityIssuerId,
                document.ReportingDate,
                Bankruptcy = document.Items.Contains(BankruptcyItem),
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        return rows.ToLookup(row => row.EquityIssuerId, row => (row.ReportingDate, row.Bankruptcy));
    }

    [GeneratedRegex(
        @"\bamerican deposit[ao]ry (?:shares?|receipts?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex AmericanDepositary();
}
