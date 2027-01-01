using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Whether a number refused as another registrant's would be admitted because each share of that
/// registrant became one share of the issuer. A spin-off whose parent is bought the same week passes
/// every test but the last, so only a filing that states the exchange can carry it. It is judged for
/// comparison and changes no verdict.
/// </summary>
public static class OneForOneContinuityRule
{
    /// <summary>Raise it with any change that can move a result.</summary>
    public const int Version = 4;

    private const int MinimumCommonFilers = 20;
    private const int WindowDays = CusipHandoverRule.WindowDays;

    /// <param name="judged">The number as <see cref="UnrecordedVerdictRule"/> judged it.</param>
    /// <param name="verdicts">Every verdict of the same pass, which say what else is the issuer's.</param>
    /// <param name="filings">What the filings read for the number state, whatever they were read for.</param>
    public static OneForOneContinuity Judge(
        UnrecordedVerdictEvidence evidence,
        UnrecordedVerdictCase judged,
        UnrecordedVerdict verdict,
        IEnumerable<UnrecordedVerdict> verdicts,
        LateCusipSequence late,
        IReadOnlyCollection<ReorgExchangeFiling> filings
    )
    {
        var last = verdict.LastSettledOn;
        var issuer = evidence.Issuers[judged.IssuerId];
        var proven = verdicts
            .Where(row =>
                row.IssuerId == judged.IssuerId && row.Outcome == CusipHandoverOutcome.Proven
            )
            .ToList();
        var ciks = OtherRegistrant.CiksAt(
            issuer.OwnCiks,
            proven.Select(row => new OtherRegistrant.ProvenStep(
                row.Cusip,
                row.NextCusip,
                row.Path,
                row.PredecessorCik
            )),
            verdict.NextCusip
        );

        // Part of the hits says no more than none.
        var isSearched = evidence.SearchedCusips.Contains(judged.Cusip);
        var other = OtherRegistrant.Read(
            isSearched ? evidence.OwnershipFilings[judged.Cusip].ToList() : [],
            last,
            ciks,
            OtherRegistrant.StatedBy(
                evidence.Statements,
                evidence.Archive,
                judged.IssuerId,
                judged.Cusip,
                judged.Symbol
            ),
            (issuerId, cik) => evidence.CikHolders[cik].Contains(issuerId)
        );
        var company = other.Named.Company;
        var (marketExit, exitOn, exitUnread) = MarketExit(evidence, company, last);
        var lastSeenOn = evidence.Archive.OfCusip(judged.Cusip).Max(span => span.Last);
        if (lastSeenOn > last.AddDays(WindowDays))
            marketExit = OneForOneTestResult.Failed;
        var ended = OwnNumberEnded(
            evidence,
            issuer,
            proven.Select(row => row.Cusip),
            judged.Cusip,
            last
        );
        var (solvency, bankruptcyOn, solvencyUnread) = Solvency(
            evidence,
            issuer,
            ciks,
            company,
            verdict
        );
        // A filing read for another registrant, class or last day says nothing for or against this one,
        // and nothing can be read for a class nobody knows.
        var oldClass = CusipClassKey.Of(judged.OldClass);
        var stated = filings
            .Where(filing =>
                company != null
                && oldClass != null
                && filing.PredecessorCik.TrimStart('0') == company
                && filing.OldClassKey == oldClass
                && filing.LastSettledOn == last
            )
            .Select(filing => filing.Status)
            .ToList();
        var verified = stated.Count(status => status == ReorgExchangeStatus.VerifiedOneForOne);
        var contrary = stated.Count(status =>
            status
                is ReorgExchangeStatus.Distribution
                    or ReorgExchangeStatus.NotOneForOne
                    or ReorgExchangeStatus.Disputed
        );
        // The one nobody could read may be the one that states a distribution.
        var unreadable = stated.Count(status => status == ReorgExchangeStatus.Unreadable);
        return new OneForOneContinuity
        {
            Baseline = verdict,
            OldClassKey = oldClass,
            Predecessor = isSearched ? Of(other.IsConfirmed) : OneForOneTestResult.Unread,
            Named = other.Named,
            IsStatedByAnother = other.IsStatedByAnother,
            MarketExit = marketExit,
            ExitOn = exitOn,
            LastSeenOn = lastSeenOn,
            OwnNumbers = Of(ended == null),
            OwnCusipEnded = ended?.Cusip,
            OwnCusipEndedOn = ended?.On,
            Solvency = solvency,
            BankruptcyOn = bankruptcyOn,
            Holders = Holders(judged.Holders),
            HoldersRead = judged.Holders,
            Late = late,
            LatePositions = Of(late.State == LateCusipSequenceState.Clean),
            Exchange =
                stated.Count == 0
                    ? OneForOneTestResult.Unread
                    : Of(verified > 0 && contrary == 0 && unreadable == 0),
            VerifiedFilings = verified,
            ContraryFilings = contrary,
            UnreadableFilings = unreadable,
            FilingListsNeeded = exitUnread.Concat(solvencyUnread).ToHashSet(StringComparer.Ordinal),
        };
    }

    private static (
        OneForOneTestResult Result,
        DateOnly? ExitOn,
        IReadOnlySet<string> Unread
    ) MarketExit(UnrecordedVerdictEvidence evidence, string company, DateOnly last)
    {
        if (company == null)
            return (OneForOneTestResult.Unread, null, new HashSet<string>());
        var from = last.AddDays(-UnrecordedVerdictRule.ExitDaysBefore);
        var through = last.AddDays(UnrecordedVerdictRule.ExitDaysAfter);
        var exits = evidence.FilingLists.GetValueOrDefault(company)?.Exits ?? [];
        var nearest = exits
            .Order()
            .Select(date => (DateOnly?)date)
            // One inside the window decides, whatever lies closer outside it.
            .OrderBy(date => date >= from && date <= through ? 0 : 1)
            .ThenBy(date => Math.Abs(date.Value.DayNumber - last.DayNumber))
            .FirstOrDefault();
        if (nearest >= from && nearest <= through)
            return (OneForOneTestResult.Passed, nearest, new HashSet<string>());
        var unread = UnrecordedVerdictRule.Unread(evidence, [company], from, through);
        return (
            unread.Count > 0 ? OneForOneTestResult.Unread : OneForOneTestResult.Failed,
            nearest,
            unread
        );
    }

    // Two shares that end together can both be the main one's predecessor. The main number itself is
    // in use, however long ago it last failed to settle.
    private static (string Cusip, DateOnly On)? OwnNumberEnded(
        UnrecordedVerdictEvidence evidence,
        CusipHandoverEvidence issuer,
        IEnumerable<string> proven,
        string cusip,
        DateOnly last
    ) =>
        evidence
            .OwnCusips[issuer.IssuerId]
            .Concat(proven)
            .Distinct()
            .Where(own => own != cusip && own != issuer.MainCusip)
            .Select(own => (Cusip: own, Spans: evidence.Archive.OfCusip(own)))
            .Where(own => own.Spans.Count > 0)
            .Select(own => (own.Cusip, On: own.Spans.Max(span => span.Last)))
            .Where(own => Math.Abs(own.On.DayNumber - last.DayNumber) <= WindowDays)
            .OrderBy(own => Math.Abs(own.On.DayNumber - last.DayNumber))
            .ThenBy(own => own.Cusip, StringComparer.Ordinal)
            .Select(own => ((string, DateOnly)?)own)
            .FirstOrDefault();

    // The reach in which the verdicts refuse on a bankruptcy.
    private static (
        OneForOneTestResult Result,
        DateOnly? ReportedOn,
        IReadOnlySet<string> Unread
    ) Solvency(
        UnrecordedVerdictEvidence evidence,
        CusipHandoverEvidence issuer,
        IReadOnlySet<string> ciks,
        string company,
        UnrecordedVerdict verdict
    )
    {
        var last = verdict.LastSettledOn;
        var reach = last.AddDays(-UnrecordedVerdictRule.BankruptcyReachDays);
        var from = verdict.FirstSettledOn > reach ? verdict.FirstSettledOn : reach;
        var through = last.AddDays(WindowDays);
        var needed =
            company == null ? ciks : ciks.Append(company).ToHashSet(StringComparer.Ordinal);
        var unread = UnrecordedVerdictRule.Unread(evidence, needed, from, through);
        var reported = needed
            .Select(evidence.FilingLists.GetValueOrDefault)
            .OfType<RegistrantFilingList>()
            .SelectMany(list => list.Bankruptcies)
            .Concat(issuer.StoredBankruptcies)
            .Where(date => date >= from && date <= through)
            .Order()
            .Select(date => (DateOnly?)date)
            .FirstOrDefault();
        return (
            reported != null ? OneForOneTestResult.Failed
            // Nobody knows whose list to read.
            : company == null || unread.Count > 0 ? OneForOneTestResult.Unread
            : OneForOneTestResult.Passed,
            reported,
            unread
        );
    }

    private static OneForOneTestResult Holders(UnrecordedHolders holders) =>
        holders == null
            ? OneForOneTestResult.Unread
            : Of(
                holders is { AreHeldTogether: false, IsUsedLate: false, Figures: not null }
                    && holders.Figures.Common >= MinimumCommonFilers
                    && holders.Figures.ShownForSuccession
            );

    private static OneForOneTestResult Of(bool passes) =>
        passes ? OneForOneTestResult.Passed : OneForOneTestResult.Failed;
}
