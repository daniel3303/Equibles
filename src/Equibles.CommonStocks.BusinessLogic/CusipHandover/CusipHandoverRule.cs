using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Decides whether a number an issuer held under a former symbol is the earlier number of its main
/// share, so that filings citing it belong to the main series. It reads trading dates, registration
/// titles and filers' statements, never a company name or the shape of a symbol. Merging another
/// security's holders is worse than a gap, so anything unread or contradictory stays undecided.
/// </summary>
public static class CusipHandoverRule
{
    /// <summary>Raise it with any change that can move a verdict: every stored verdict is then judged again.</summary>
    public const int Version = 1;

    /// <summary>How far apart two events of one handover may lie, and how long an overlap must last to count.</summary>
    public const int WindowDays = 30;

    // Beyond this a cover-page statement no longer describes the stretch, nor a start its successor.
    private const int StatementReachDays = 400;

    private const int MaximumHops = 5;

    private const string DirectPath = "direct";
    private const string CoverDatesPath = "cover dates";
    private const string DelistingDatePath = "delisting date";

    public static CusipHandoverDecision Judge(
        CusipHandoverEvidence evidence,
        string listedTicker,
        string cusip
    ) =>
        Judge(
            evidence,
            TickerNormalizer.ArchiveSymbol(listedTicker),
            cusip,
            renamesLeft: 1,
            depth: 0
        );

    private static CusipHandoverDecision Judge(
        CusipHandoverEvidence evidence,
        string symbol,
        string cusip,
        int renamesLeft,
        int depth
    )
    {
        var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
        var mainCusip = evidence.MainCusip;
        var spans = evidence.Archive.OfCusip(cusip);
        var decision = new CusipHandoverDecision();

        var stretch = OldStretch.Find(spans, symbol, mainSymbol);
        if (stretch == null)
            return Undecided(decision, CusipHandoverReason.NoArchiveSpan);
        var (first, lastUnderSymbol, last, lastSymbol, startUnderMain) = stretch;
        var sameNumber = startUnderMain != null;
        decision = decision with { FirstSettledOn = first, LastSettledOn = last };

        // What each number is, read through the symbol it traded under.
        var old = CusipClassReading.Read(evidence, cusip, symbol);
        var main =
            mainCusip == null
                ? CusipClassReading.OfSymbol(evidence, mainSymbol)
                : CusipClassReading.Read(evidence, mainCusip, mainSymbol);
        if (sameNumber && !main.IsRead && !main.Disputed)
            main = old with { Source = CusipClassSource.SameNumber };
        decision = decision with { OldClass = old, MainClass = main };
        if (old.IsUnitFromFilersOnly || main.IsUnitFromFilersOnly)
            return Undecided(decision, CusipHandoverReason.ClassUnread);
        if (old.IsRead && !old.IsCommon)
            return Refused(decision, CusipHandoverReason.OldNotCommon);
        if (main.IsRead && !main.IsCommon)
            return Refused(decision, CusipHandoverReason.MainNotCommon);
        if (old.Disputed || main.Disputed)
            return Undecided(decision, CusipHandoverReason.KindDisputed);

        if (ShareCoverPage(evidence, symbol, mainSymbol))
            return Refused(decision, CusipHandoverReason.SameCoverPage);

        // The main line may descend from another class that traded beside this one.
        var siblings = Siblings(evidence, symbol, mainSymbol, cusip, last);
        if (
            !sameNumber
            && (mainCusip == null || !siblings.ContainsKey(mainCusip))
            && main.Letter.Length > 0
            && old.Letter.Length > 0
            && old.Letter != main.Letter
            && siblings.ContainsValue(main.Letter)
        )
            return Refused(decision, CusipHandoverReason.SiblingIsMain);

        if (
            mainCusip != null
            && mainCusip != cusip
            && evidence
                .Archive.OfCusip(mainCusip)
                .Any(span =>
                    span.First <= last.AddDays(-WindowDays)
                    && span.Last > first.AddDays(WindowDays)
                    && span.Symbol != symbol
                )
        )
            return Refused(decision, CusipHandoverReason.TradedTogether);

        var bankruptcyListRead = false;
        if (!sameNumber)
        {
            (var bankruptcyOn, bankruptcyListRead) = Bankruptcy(evidence, first, last);
            decision = decision with
            {
                BankruptcyOn = bankruptcyOn,
                BankruptcyCheckedThrough = bankruptcyListRead ? last : null,
            };

            var followers = Followers(evidence, symbol, cusip, lastUnderSymbol);
            if (followers.Count > 0)
            {
                var taken = followers.FirstOrDefault(span => IsTaken(evidence, span));
                decision = decision with { FollowerCusip = (taken ?? followers[0]).Cusip };
                return taken != null
                    ? Refused(decision, CusipHandoverReason.SymbolPassedOn)
                    : Undecided(decision, CusipHandoverReason.FollowerUnclaimed);
            }

            // One filing can state another company's symbol by mistake; two do not.
            if (
                evidence
                    .Statements.ByOthers(evidence.IssuerId, symbol)
                    .Any(dates =>
                        dates.Count(date => date >= first && date <= lastUnderSymbol) >= 2
                    )
            )
                return Refused(decision, CusipHandoverReason.OtherRegistrant);
        }

        var succeeded = evidence.Successions.Any(succession =>
            succession.ReleasedCusip == cusip || Near(succession.HandoverOn, last)
        );
        // Filings after a handover may name the successor registrant.
        if (!succeeded && OwnershipNamesOther(evidence, cusip))
            return Refused(decision, CusipHandoverReason.OwnershipFilersNameOther);

        var proof = Proof(
            evidence,
            symbol,
            cusip,
            first,
            lastUnderSymbol,
            last,
            sameNumber,
            succeeded
        );
        if (proof == null)
            return Undecided(decision, CusipHandoverReason.NoProof);
        decision = decision with { Proof = proof };

        if (sameNumber)
            decision = decision with
            {
                Path = "same number",
                NextCusip = cusip,
                NextStartsOn = startUnderMain,
            };
        else
        {
            (decision, var missing) = Handover(
                evidence,
                decision,
                symbol,
                mainSymbol,
                cusip,
                last,
                lastSymbol,
                renamesLeft,
                depth
            );
            if (missing != null)
                return Undecided(decision, missing.Value);

            // Shares are usually cancelled in bankruptcy, so a new number is another share. Without
            // one there is nothing to refuse yet.
            if (decision.BankruptcyOn != null)
                return decision.NextCusip != null
                    ? Refused(decision, CusipHandoverReason.Bankruptcy)
                    : Undecided(decision, CusipHandoverReason.NoHandover);
            if (!bankruptcyListRead)
                return Undecided(
                    decision with
                    {
                        BankruptcyListNeededFrom = Earlier(
                            decision.BankruptcyListNeededFrom,
                            first
                        ),
                    },
                    CusipHandoverReason.BankruptcyUnread
                );

            // Class never follows from a date: both sides must read, and as the same class.
            var classConflict = ClassConflict(evidence, cusip, old, main, siblings);
            if (classConflict != null)
                return Undecided(decision, classConflict.Value);
            // A delisting is only a date: beside another common class it does not say which one went on.
            if (decision.Path == DelistingDatePath && siblings.Count > 0)
                return Undecided(decision, CusipHandoverReason.NoHandover);
        }

        if (HasRival(evidence, symbol, mainSymbol, cusip, last, old.Letter))
            return Refused(decision, CusipHandoverReason.TwoPredecessors);

        return decision with
        {
            Outcome = CusipHandoverOutcome.Proven,
            Reason = proof.Value switch
            {
                CusipHandoverProof.SameNumber => CusipHandoverReason.SameNumber,
                CusipHandoverProof.OwnRecord => CusipHandoverReason.OwnRecord,
                CusipHandoverProof.CoverPages => CusipHandoverReason.CoverPages,
                _ => CusipHandoverReason.SuccessionNotice,
            },
        };
    }

    private static bool ShareCoverPage(
        CusipHandoverEvidence evidence,
        string symbol,
        string mainSymbol
    ) =>
        symbol != mainSymbol
        && evidence.Registrations.TryGetValue(symbol, out var old)
        && evidence.Registrations.TryGetValue(mainSymbol, out var main)
        && !string.IsNullOrEmpty(old.AccessionNumber)
        && old.AccessionNumber == main.AccessionNumber;

    // The issuer's other common shares when the stretch ended, with each one's letter: numbers that
    // traded then, and symbols registered on the same cover page.
    private static Dictionary<string, string> Siblings(
        CusipHandoverEvidence evidence,
        string symbol,
        string mainSymbol,
        string cusip,
        DateOnly last
    )
    {
        var day = last.AddDays(-WindowDays);
        var siblings = new Dictionary<string, string>(StringComparer.Ordinal);
        var tradedThen = evidence.OwnCusips.Where(other =>
            other != cusip
            && evidence
                .Archive.OfCusip(other)
                .Any(span => span.First <= day && day <= span.Last && span.Symbol != symbol)
        );
        foreach (var other in tradedThen)
        {
            var reading = CusipClassReading.Read(evidence, other);
            if (reading.IsCommon)
                siblings[other] = reading.Letter;
        }

        if (
            !evidence.Registrations.TryGetValue(symbol, out var own)
            || string.IsNullOrEmpty(own.AccessionNumber)
        )
            return siblings;
        var traded = siblings
            .Keys.SelectMany(evidence.Archive.OfCusip)
            .Select(span => span.Symbol)
            .ToHashSet(StringComparer.Ordinal);
        var onSamePage = evidence.Registrations.Values.Where(registration =>
            registration.Symbol != symbol
            && registration.Symbol != mainSymbol
            && registration.AccessionNumber == own.AccessionNumber
            && !traded.Contains(registration.Symbol)
        );
        foreach (var registration in onSamePage)
        {
            var reading = CusipClassReading.OfSymbol(evidence, registration.Symbol);
            if (reading.IsCommon)
                siblings[registration.Symbol] = reading.Letter;
        }
        return siblings;
    }

    private static (DateOnly? On, bool Read) Bankruptcy(
        CusipHandoverEvidence evidence,
        DateOnly first,
        DateOnly last
    )
    {
        var from = Later(first, last.AddDays(-StatementReachDays));
        var read = evidence.BankruptcyReads.Any(read => read.From <= from && read.Through >= last);
        // Stored filings count as the whole list when they reach back past the period and at least
        // one falls inside it.
        read |=
            evidence.StoredEightKs.Any(date => date <= from)
            && evidence.StoredEightKs.Any(date => date >= from && date <= last);
        var dates = evidence
            .BankruptcyReads.SelectMany(list => list.ItemDates)
            .Concat(evidence.StoredBankruptcies)
            .Where(date => date >= first && date <= last)
            .Select(date => (DateOnly?)date);
        return (dates.Min(), read);
    }

    private static List<CusipSpan> Followers(
        CusipHandoverEvidence evidence,
        string symbol,
        string cusip,
        DateOnly lastUnderSymbol
    ) =>
        evidence
            .Archive.OfSymbol(symbol)
            .Where(span =>
                span.Cusip != cusip
                && span.First >= lastUnderSymbol
                && span.First <= lastUnderSymbol.AddDays(WindowDays)
                && !evidence.OwnCusips.Contains(span.Cusip)
                && !CusipIdentity.SameIssuer(span.Cusip, cusip)
                && !evidence.OwnCusips.Any(own => CusipIdentity.SameIssuer(own, span.Cusip))
            )
            .ToList();

    private static bool IsTaken(CusipHandoverEvidence evidence, CusipSpan follower) =>
        evidence.CusipHolders[follower.Cusip].Any(holder => holder != evidence.IssuerId)
        || evidence
            .Statements.ByOthers(evidence.IssuerId, follower.Symbol)
            .Any(dates =>
                dates.Any(date =>
                    date >= follower.First.AddDays(-WindowDays)
                    && date <= follower.Last.AddDays(WindowDays)
                )
            );

    private static bool OwnershipNamesOther(CusipHandoverEvidence evidence, string cusip)
    {
        var subjects = evidence.OwnershipSubjects[cusip].ToList();
        var own = subjects
            .Where(subject => evidence.OwnCiks.Contains(subject.IssuerCik))
            .Select(subject => subject.Filers)
            .DefaultIfEmpty()
            .Max();
        return subjects.Any(subject =>
            !evidence.OwnCiks.Contains(subject.IssuerCik)
            && subject.Filers >= 2
            && subject.Filers > own
        );
    }

    private static CusipHandoverProof? Proof(
        CusipHandoverEvidence evidence,
        string symbol,
        string cusip,
        DateOnly first,
        DateOnly lastUnderSymbol,
        DateOnly last,
        bool sameNumber,
        bool succeeded
    )
    {
        if (sameNumber)
            return CusipHandoverProof.SameNumber;
        if (evidence.OwnCusips.Contains(cusip))
            return CusipHandoverProof.OwnRecord;
        var stated = evidence
            .Statements.By(evidence.IssuerId, symbol)
            .Where(date => date >= first && date <= last)
            .Select(date => (DateOnly?)date)
            .Min();
        if (
            stated <= last.AddDays(-WindowDays)
            && !evidence
                .Statements.ByOthers(evidence.IssuerId, symbol)
                .Any(dates => dates.Any(date => date >= first && date <= lastUnderSymbol))
        )
            return CusipHandoverProof.CoverPages;
        return succeeded ? CusipHandoverProof.SuccessionNotice : null;
    }

    // How the stretch reaches the main symbol, or why it does not.
    private static (CusipHandoverDecision Decision, CusipHandoverReason? Missing) Handover(
        CusipHandoverEvidence evidence,
        CusipHandoverDecision decision,
        string symbol,
        string mainSymbol,
        string cusip,
        DateOnly last,
        string lastSymbol,
        int renamesLeft,
        int depth
    )
    {
        // The symbols this number ended under, the archive's placeholder symbols included.
        var line = evidence
            .Archive.OfCusip(cusip)
            .Where(span => span.Symbol != mainSymbol && span.Last >= last.AddDays(-WindowDays))
            .Select(span => span.Symbol)
            .Append(lastSymbol)
            .ToHashSet(StringComparer.Ordinal);
        var next = NextSpans(evidence, mainSymbol, cusip, last, line);

        var statedMain = evidence.Statements.By(evidence.IssuerId, mainSymbol);
        var direct = next.FirstOrDefault(span =>
            span.Symbol == mainSymbol
            && (
                evidence.OwnCusips.Contains(span.Cusip)
                || statedMain.Any(date =>
                    Math.Abs(date.DayNumber - span.First.DayNumber) <= StatementReachDays
                )
            )
        );
        if (direct != null)
            return renamesLeft < 1
                ? (decision, CusipHandoverReason.ChainLeavesLine)
                : (
                    decision with
                    {
                        Path = DirectPath,
                        NextCusip = direct.Cusip,
                        NextStartsOn = direct.First,
                    },
                    null
                );

        var secondRename = false;
        if (depth < MaximumHops)
        {
            CusipHandoverReason? failure = null;
            // A number that keeps the symbol comes before one that changed both at once.
            var hops = next.Where(span => span.Symbol != mainSymbol)
                .OrderBy(span => line.Contains(span.Symbol) ? 0 : 1);
            foreach (var hop in hops)
            {
                var keepsSymbol = line.Contains(hop.Symbol);
                if (!keepsSymbol && renamesLeft < 1)
                {
                    failure ??= CusipHandoverReason.ChainLeavesLine;
                    continue;
                }
                var reading = CusipClassReading.Read(evidence, hop.Cusip);
                if (reading.Disputed || (reading.IsRead && !reading.IsCommon))
                    continue;
                var rest = Judge(
                    evidence,
                    hop.Symbol,
                    hop.Cusip,
                    keepsSymbol ? renamesLeft : renamesLeft - 1,
                    depth + 1
                );
                decision = decision with
                {
                    BankruptcyListNeededFrom = Earlier(
                        decision.BankruptcyListNeededFrom,
                        rest.BankruptcyListNeededFrom
                    ),
                };
                if (rest.Outcome == CusipHandoverOutcome.Proven)
                    return (
                        decision with
                        {
                            Path = (keepsSymbol ? "same symbol > " : "rename > ") + rest.Path,
                            NextCusip = hop.Cusip,
                            NextStartsOn = hop.First,
                        },
                        null
                    );
                failure ??= rest.Reason;
            }
            secondRename = failure == CusipHandoverReason.ChainLeavesLine;
        }

        return ByDates(
            evidence,
            decision,
            symbol,
            mainSymbol,
            cusip,
            last,
            renamesLeft,
            secondRename
        );
    }

    // A renamed share whose new number the archive shows late joins by the dates of the two symbols.
    private static (CusipHandoverDecision Decision, CusipHandoverReason? Missing) ByDates(
        CusipHandoverEvidence evidence,
        CusipHandoverDecision decision,
        string symbol,
        string mainSymbol,
        string cusip,
        DateOnly last,
        int renamesLeft,
        bool secondRename
    )
    {
        var floor = last.AddDays(-WindowDays);
        var ends = evidence
            .Statements.By(evidence.IssuerId, symbol)
            .Where(date => date <= last.AddDays(StatementReachDays))
            .TakeLast(1)
            .Append(last)
            .ToList();
        var starts = new[]
        {
            evidence
                .Archive.OfSymbol(mainSymbol)
                .Where(span =>
                    span.Cusip != cusip
                    && evidence.OwnCusips.Contains(span.Cusip)
                    && span.First >= floor
                )
                .Select(span => (DateOnly?)span.First)
                .Min(),
            evidence
                .Statements.By(evidence.IssuerId, mainSymbol)
                .Where(date => date >= floor)
                .Select(date => (DateOnly?)date)
                .Min(),
        }
            .OfType<DateOnly>()
            .ToList();
        var path =
            starts.Any(start => ends.Any(end => Near(start, end))) ? CoverDatesPath
            : starts.Any(start =>
                evidence.Listings[symbol].Any(end => end != null && Near(start, end.Value))
            )
                ? DelistingDatePath
            : null;
        if (path == null)
            return (
                decision,
                secondRename ? CusipHandoverReason.ChainLeavesLine : CusipHandoverReason.NoHandover
            );
        if (renamesLeft < 1)
            return (decision, CusipHandoverReason.ChainLeavesLine);
        var startsOn = starts.Min();
        decision = decision with { Path = path, NextStartsOn = startsOn };
        return (
            decision,
            startsOn > last.AddDays(StatementReachDays) ? CusipHandoverReason.NoHandover : null
        );
    }

    // The numbers that start as this one ends: the issuer's own, those under the main symbol, and
    // those of the same issuer number under a symbol this one ended under.
    private static List<CusipSpan> NextSpans(
        CusipHandoverEvidence evidence,
        string mainSymbol,
        string cusip,
        DateOnly last,
        IReadOnlySet<string> line
    )
    {
        var kin = line.SelectMany(evidence.Archive.OfSymbol)
            .Select(span => span.Cusip)
            .Where(other => CusipIdentity.SameIssuer(other, cusip));
        return evidence
            .OwnCusips.Concat(evidence.Archive.OfSymbol(mainSymbol).Select(span => span.Cusip))
            .Concat(kin)
            .Where(other => other != cusip)
            .Distinct(StringComparer.Ordinal)
            .Select(evidence.Archive.OfCusip)
            .Where(spans =>
                spans.Count > 0 && spans.Min(span => span.First) >= last.AddDays(-WindowDays)
            )
            .SelectMany(spans => spans)
            .Where(span => Near(span.First, last))
            .OrderBy(span => span.First)
            .ThenBy(span => span.Cusip, StringComparer.Ordinal)
            .ThenBy(span => span.Symbol, StringComparer.Ordinal)
            .ToList();
    }

    private static CusipHandoverReason? ClassConflict(
        CusipHandoverEvidence evidence,
        string cusip,
        CusipClassReading old,
        CusipClassReading main,
        Dictionary<string, string> siblings
    )
    {
        if (!old.IsRead || !main.IsRead)
            return CusipHandoverReason.ClassUnread;
        if (
            old.IsAmericanDepositary != main.IsAmericanDepositary
            && old.Source != CusipClassSource.Filers
            && main.Source != CusipClassSource.Filers
        )
            return CusipHandoverReason.AdsAgainstShare;
        if (old.Letter.Length > 0 && main.Letter.Length > 0 && old.Letter != main.Letter)
            return CusipHandoverReason.ClassDiffers;
        if (
            FilersNameAnotherLetter(evidence, cusip, old.Letter, main.Letter)
            || FilersNameAnotherLetter(evidence, evidence.MainCusip, main.Letter, old.Letter)
        )
            return CusipHandoverReason.ClassDiffers;
        var alone = old.Letter.Length > 0 && !siblings.ContainsValue(old.Letter);
        return siblings.Count > 0 && !(alone && old.Letter == main.Letter)
            ? CusipHandoverReason.SeveralCommonClasses
            : null;
    }

    // Most filers leave the letter out, so where one side states one and the other does not, two
    // filers naming a different letter are enough to withhold.
    private static bool FilersNameAnotherLetter(
        CusipHandoverEvidence evidence,
        string cusip,
        string letter,
        string otherLetter
    )
    {
        if (cusip == null || letter.Length > 0 || otherLetter.Length == 0)
            return false;
        var top = CusipClassReading
            .FiledLetters(evidence.FiledTitles[cusip])
            .FirstOrDefault(entry => entry.Letter.Length > 0);
        return top.Letter != null && top.Letter != otherLetter && top.Holders >= 2;
    }

    // Another common number of the issuer that ended at the same time without leading to this line:
    // two shares cannot both be the main one's predecessor.
    private static bool HasRival(
        CusipHandoverEvidence evidence,
        string symbol,
        string mainSymbol,
        string cusip,
        DateOnly last,
        string letter
    )
    {
        var numbers = evidence
            .OwnCusips.Concat(evidence.Archive.OfSymbol(mainSymbol).Select(span => span.Cusip))
            .Where(other => other != cusip && other != evidence.MainCusip)
            .Distinct(StringComparer.Ordinal);
        var endedTogether = numbers
            .SelectMany(evidence.Archive.OfCusip)
            .Where(span =>
                span.Symbol != symbol
                && Near(span.Last, last)
                && span.First <= last.AddDays(-WindowDays)
            );
        foreach (var span in endedTogether)
        {
            var stated = evidence
                .Statements.By(evidence.IssuerId, span.Symbol)
                .Where(date => date >= span.First && date <= span.Last)
                .Select(date => (DateOnly?)date)
                .Min();
            if (
                !evidence.OwnCusips.Contains(span.Cusip)
                && !(stated <= span.Last.AddDays(-WindowDays))
            )
                continue;
            var reading = CusipClassReading.Read(evidence, span.Cusip, span.Symbol);
            if (
                !reading.IsCommon
                || (reading.Letter.Length > 0 && letter.Length > 0 && reading.Letter != letter)
            )
                continue;
            var joinsLine = evidence
                .Archive.OfCusip(span.Cusip)
                .Any(other =>
                    (other.Symbol == symbol || other.Symbol == mainSymbol)
                    && other.First >= span.Last.AddDays(-WindowDays)
                );
            if (!joinsLine)
                return true;
        }
        return false;
    }

    private static bool Near(DateOnly one, DateOnly other) =>
        Math.Abs(one.DayNumber - other.DayNumber) <= WindowDays;

    private static DateOnly? Earlier(DateOnly? one, DateOnly? other) =>
        one == null || other < one ? other : one;

    private static DateOnly Later(DateOnly one, DateOnly other) => one > other ? one : other;

    private static CusipHandoverDecision Refused(
        CusipHandoverDecision decision,
        CusipHandoverReason reason
    ) => decision with { Outcome = CusipHandoverOutcome.Refused, Reason = reason };

    private static CusipHandoverDecision Undecided(
        CusipHandoverDecision decision,
        CusipHandoverReason reason
    ) => decision with { Outcome = CusipHandoverOutcome.Undecided, Reason = reason };

    /// <summary>
    /// The time the number traded as the old share: under the symbol, then under each further symbol
    /// that took it on without a break, until it reaches the main symbol.
    /// </summary>
    private sealed record OldStretch(
        DateOnly First,
        DateOnly LastUnderSymbol,
        DateOnly Last,
        string LastSymbol,
        DateOnly? StartUnderMain
    )
    {
        public static OldStretch Find(
            IReadOnlyList<CusipSpan> spans,
            string symbol,
            string mainSymbol
        )
        {
            var under = spans.Where(span => span.Symbol == symbol).ToList();
            if (under.Count == 0)
                return null;
            var lastUnderSymbol = under.Max(span => span.Last);
            var last = lastUnderSymbol;
            var lastSymbol = symbol;
            while (true)
            {
                var start = spans
                    .Where(span =>
                        span.Symbol == mainSymbol && span.First >= last.AddDays(-WindowDays)
                    )
                    .Select(span => (DateOnly?)span.First)
                    .Min();
                var further =
                    start == null
                        ? spans
                            .Where(span =>
                                span.Symbol != mainSymbol
                                && span.First <= last.AddDays(WindowDays)
                                && span.Last > last
                            )
                            .MaxBy(span => span.Last)
                        : null;
                if (further == null)
                    return new(
                        under.Min(span => span.First),
                        lastUnderSymbol,
                        last,
                        lastSymbol,
                        start
                    );
                (last, lastSymbol) = (further.Last, further.Symbol);
            }
        }
    }
}
