using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Decides which numbers no record holds are earlier numbers of an issuer's main share. The proof is
/// stricter than for a recorded number (<see cref="CusipHandoverRule"/>), as nothing stored ties the
/// number to the issuer: a wrong join is worse than a gap, so whatever is unread or contradictory
/// stays undecided. The verdicts lean on each other and are computed together.
/// </summary>
public sealed class UnrecordedVerdictRule
{
    /// <summary>Raise it with any change that can move a verdict.</summary>
    public const int Version = 2;

    private const int WindowDays = CusipHandoverRule.WindowDays;

    // A confirmed plan is an Item 1.03 of its own and the shares go within weeks of it, so an earlier
    // one is no reason to refuse by itself.
    internal const int BankruptcyReachDays = 400;
    private const int StatementReachDays = 400;
    internal const int ExitDaysBefore = 60;
    internal const int ExitDaysAfter = 120;
    private const int MaximumRounds = 12;

    private readonly UnrecordedVerdictEvidence _evidence;
    private readonly List<UnrecordedVerdictCase> _cases;
    private readonly Dictionary<
        (Guid IssuerId, string Cusip, string Symbol),
        CusipClassReading
    > _classes = [];

    private UnrecordedVerdictRule(
        UnrecordedVerdictEvidence evidence,
        IEnumerable<UnrecordedVerdictCase> cases
    )
    {
        _evidence = evidence;
        // Newest first, so that what a number leans on is judged before it.
        _cases = cases
            .OrderByDescending(row => evidence.Archive.OfCusip(row.Cusip).Max(span => span.Last))
            .ThenBy(row => row.Cusip, StringComparer.Ordinal)
            .ThenBy(row => row.IssuerId)
            .ToList();
    }

    /// <summary>The verdict on every case.</summary>
    public static IReadOnlyList<UnrecordedVerdict> Judge(
        UnrecordedVerdictEvidence evidence,
        IEnumerable<UnrecordedVerdictCase> cases
    )
    {
        var rule = new UnrecordedVerdictRule(evidence, cases);
        // Unread holders are taken once to continue, once not to be shown to, and once to prove
        // nothing: a verdict that differs between them waits for the holders.
        var continuing = rule.Settle(UnreadHolders.Continue);
        var notShown = rule.Settle(UnreadHolders.AreNotShown);
        var unproven = rule.Settle(UnreadHolders.ProveNothing);
        return rule
            ._cases.Select(row =>
                Combine(row, continuing[Key(row)], notShown[Key(row)], unproven[Key(row)])
            )
            .ToList();
    }

    private static UnrecordedVerdict Combine(
        UnrecordedVerdictCase judged,
        UnrecordedVerdict continuing,
        UnrecordedVerdict notShown,
        UnrecordedVerdict unproven
    )
    {
        if (continuing.Outcome != CusipHandoverOutcome.Proven)
            return continuing;
        var failure = Failure(judged, continuing);
        if (failure != null)
            return continuing with
            {
                Outcome = CusipHandoverOutcome.Undecided,
                Reason = failure.Value,
            };
        var isRead = AreHoldersRead(judged, continuing);
        if (isRead && unproven.Outcome == CusipHandoverOutcome.Proven)
            return continuing;

        var own = isRead ? CusipHolderCondition.None : continuing.WaitsFor;
        var leans = notShown.Outcome != CusipHandoverOutcome.Proven;
        return continuing with
        {
            Outcome = CusipHandoverOutcome.Undecided,
            Reason = CusipHandoverReason.ContinuityUnread,
            WaitsFor = own | (leans ? CusipHolderCondition.Chain : CusipHolderCondition.None),
            Bar = isRead ? null : continuing.Bar,
            ReasonIfShown = continuing.Reason,
            ReasonIfNotShown =
                own != CusipHolderCondition.None ? NotShown(own)
                : leans ? notShown.Reason
                : null,
            Unread = continuing.Unread | CusipUnreadEvidence.Holders,
        };
    }

    // The verdicts at a fixed point: each round rebuilds, from the proofs that still stand, which
    // numbers an issuer has and which CIKs it inherited.
    private Dictionary<(Guid IssuerId, string Cusip), UnrecordedVerdict> Settle(
        UnreadHolders unread
    )
    {
        var standing = new Dictionary<(Guid IssuerId, string Cusip), string>();
        var inherited = new Dictionary<(Guid IssuerId, string Cusip), IReadOnlySet<string>>();
        for (var round = 1; ; round++)
        {
            var state = new Round(_evidence, standing, inherited);
            var verdicts = new Dictionary<(Guid IssuerId, string Cusip), UnrecordedVerdict>();
            // All claims to a number are judged before an older one can lean on it.
            foreach (var claims in _cases.GroupBy(row => row.Cusip))
            {
                foreach (var row in claims)
                    verdicts[Key(row)] = JudgeOne(row, state);
                var proven = claims
                    .Where(row => Stands(row, verdicts[Key(row)], unread))
                    .Select(Key)
                    .ToList();
                // Proven for two issuers, a number is nobody's.
                if (proven.Count > 1)
                    foreach (var key in proven)
                        verdicts[key] = verdicts[key] with
                        {
                            Outcome = CusipHandoverOutcome.Refused,
                            Reason = CusipHandoverReason.TwoClaimants,
                            WaitsFor = CusipHolderCondition.None,
                        };
                foreach (var key in claims.Select(Key))
                    if (proven.Count == 1 && proven[0] == key)
                        state.Prove(verdicts[key]);
                    else
                        state.Drop(key);
            }

            var now = _cases
                .Where(row => Stands(row, verdicts[Key(row)], unread))
                .ToDictionary(Key, row => verdicts[Key(row)].Path);
            var moving = now.Except(standing)
                .Concat(standing.Except(now))
                .Select(entry => entry.Key)
                .ToHashSet();
            if (moving.Count == 0)
                return verdicts;
            if (round == MaximumRounds)
                return Unsettle(verdicts, moving);
            standing = now;
        }
    }

    private static Dictionary<(Guid IssuerId, string Cusip), UnrecordedVerdict> Unsettle(
        Dictionary<(Guid IssuerId, string Cusip), UnrecordedVerdict> verdicts,
        HashSet<(Guid IssuerId, string Cusip)> moving
    )
    {
        bool Spreads() =>
            verdicts
                .Where(entry =>
                    entry.Value.NextCusip != null
                    && moving.Contains((entry.Key.IssuerId, entry.Value.NextCusip))
                )
                .Count(entry => moving.Add(entry.Key)) > 0;
        while (Spreads()) { }
        foreach (var key in moving)
            verdicts[key] = verdicts[key] with
            {
                Outcome = CusipHandoverOutcome.Undecided,
                Reason = CusipHandoverReason.ChainUnsettled,
                WaitsFor = CusipHolderCondition.None,
            };
        return verdicts;
    }

    private static bool Stands(
        UnrecordedVerdictCase judged,
        UnrecordedVerdict verdict,
        UnreadHolders unread
    ) =>
        verdict.Outcome == CusipHandoverOutcome.Proven
        && Failure(judged, verdict) == null
        && (
            AreHoldersRead(judged, verdict)
            || unread == UnreadHolders.Continue
            || (
                unread == UnreadHolders.AreNotShown && verdict.WaitsFor == CusipHolderCondition.None
            )
        );

    // A number nothing follows has no holders to compare, so nothing holds its proof back either.
    private static bool AreHoldersRead(UnrecordedVerdictCase judged, UnrecordedVerdict verdict) =>
        judged.Holders != null
        || (!judged.IsFollowed && verdict.WaitsFor == CusipHolderCondition.None);

    // Why the holders that were read hold the proof back; null when they do not.
    private static CusipHandoverReason? Failure(
        UnrecordedVerdictCase judged,
        UnrecordedVerdict verdict
    )
    {
        if (judged.Holders is not { } holders)
            return null;
        var figures = holders.Figures;
        if (figures != null)
        {
            if (figures.Contradicted)
                return CusipHandoverReason.HoldersDoNotContinue;
            if (holders.AreHeldTogether)
                return CusipHandoverReason.HeldTogether;
            if (holders.IsUsedLate)
                return CusipHandoverReason.LateUse;
        }
        if (verdict.WaitsFor == CusipHolderCondition.None)
            return null;
        var passes = verdict.Bar switch
        {
            CusipHolderBar.CancelledShare => figures?.CancelledShare
                is CancelledShareBar.Passed
                    or CancelledShareBar.PassedByRatio,
            CusipHolderBar.Succession => figures?.ShownForSuccession == true,
            _ => figures?.Shown == true,
        };
        if (!passes)
            return NotShown(verdict.WaitsFor);
        if (
            verdict.Bar == CusipHolderBar.CancelledShare
            && figures.CancelledShare == CancelledShareBar.PassedByRatio
        )
            // A succession asks for the same count whatever explains the ratio.
            return verdict.WaitsFor.HasFlag(CusipHolderCondition.Succession)
                    ? CusipHandoverReason.SuccessorUnlinked
                : holders.IsRatioExplained ? null
                : CusipHandoverReason.RatioUnexplained;
        return null;
    }

    // The search comes last: two cover pages could still settle it, and none of the others.
    private static CusipHandoverReason NotShown(CusipHolderCondition condition) =>
        condition.HasFlag(CusipHolderCondition.OlderBankruptcy)
            ? CusipHandoverReason.BankruptcyOlder
        : condition.HasFlag(CusipHolderCondition.NoEightK) ? CusipHandoverReason.NoInsolvencySource
        : condition.HasFlag(CusipHolderCondition.FilingListShort)
            ? CusipHandoverReason.BankruptcyUnread
        : condition.HasFlag(CusipHolderCondition.Succession) ? CusipHandoverReason.SuccessorUnlinked
        : CusipHandoverReason.SubjectUnverified;

    private static CusipHolderBar? BarOf(CusipHolderCondition condition) =>
        (
            condition
            & (
                CusipHolderCondition.OlderBankruptcy
                | CusipHolderCondition.NoEightK
                | CusipHolderCondition.FilingListShort
            )
        ) != 0
            ? CusipHolderBar.CancelledShare
        : condition.HasFlag(CusipHolderCondition.Succession) ? CusipHolderBar.Succession
        : condition != CusipHolderCondition.None ? CusipHolderBar.Shown
        : null;

    // What the documents say. The holders are weighed where the verdict is used.
    private UnrecordedVerdict JudgeOne(UnrecordedVerdictCase judged, Round round)
    {
        var (issuerId, cusip, symbol, old, _, _) = judged;
        var issuer = _evidence.Issuers[issuerId];
        var archive = _evidence.Archive;
        var statements = _evidence.Statements;
        var spans = archive.OfCusip(cusip);
        var mainSymbol = TickerNormalizer.ArchiveSymbol(issuer.MainTicker);
        var mainCusip = issuer.MainCusip;
        var (first, lastUnderSymbol, last, lastSymbol) = Stretch(spans, symbol);
        var main =
            mainCusip == null
                ? CusipClassReading.OfSymbol(issuer, mainSymbol)
                : ClassOf(issuer, mainCusip, mainSymbol);
        var verdict = new UnrecordedVerdict
        {
            IssuerId = issuerId,
            Cusip = cusip,
            FirstSettledOn = first,
            LastSettledOn = last,
            MainClass = main,
        };

        if (_evidence.Withdrawn.Contains((issuerId, cusip)))
            return Refused(verdict, CusipHandoverReason.AnotherSecurity);
        if (old.IsRead && !old.IsCommon)
            return Refused(verdict, CusipHandoverReason.OldNotCommon);
        if (main.IsRead && !main.IsCommon)
            return Refused(verdict, CusipHandoverReason.MainNotCommon);
        if (old.Disputed || main.Disputed)
            return Undecided(verdict, CusipHandoverReason.KindDisputed);
        if (ShareCoverPage(issuer, symbol, mainSymbol))
            return Refused(verdict, CusipHandoverReason.SameCoverPage);

        var own = round.OwnCusips(issuerId);
        var siblings = Siblings(issuer, own, symbol, mainSymbol, cusip, last);
        if (
            (mainCusip == null || !siblings.ContainsKey(mainCusip))
            && main.Letter.Length > 0
            && old.Letter.Length > 0
            && old.Letter != main.Letter
            && siblings.ContainsValue(main.Letter)
        )
            return Refused(verdict, CusipHandoverReason.SiblingIsMain);
        if (
            archive
                .OfCusip(mainCusip)
                .Any(span =>
                    span.First <= last.AddDays(-WindowDays)
                    && span.Last > first.AddDays(WindowDays)
                    && (span.Symbol != symbol || symbol == mainSymbol)
                )
        )
            return Refused(verdict, CusipHandoverReason.TradedTogether);

        var followers = Followers(round, own, issuerId, symbol, cusip, lastUnderSymbol);
        if (followers.Count > 0)
            return followers.Any(span => IsTaken(round, issuerId, span))
                ? Refused(verdict, CusipHandoverReason.SymbolPassedOn)
                : Undecided(verdict, CusipHandoverReason.FollowerUnclaimed);

        var line = spans
            .Where(span => span.Symbol != mainSymbol && span.Last >= last.AddDays(-WindowDays))
            .Select(span => span.Symbol)
            .Append(lastSymbol)
            .Append(symbol)
            .ToHashSet(StringComparer.Ordinal);
        verdict = Handover(verdict, round, own, issuer, symbol, mainSymbol, line);
        var keepsSymbol = verdict.Path?.StartsWith("same symbol", StringComparison.Ordinal) == true;

        // A CIK handed down counts only along the chain that proved it.
        var ownCiks = issuer.OwnCiks;
        var ciks = keepsSymbol
            ? ownCiks
                .Concat(round.InheritedCiks((issuerId, verdict.NextCusip)))
                .ToHashSet(StringComparer.Ordinal)
            : ownCiks;
        var unreadOwn = Unread(ownCiks, last.AddDays(-WindowDays), last.AddDays(WindowDays));
        var succeeds = keepsSymbol && HasNotice(issuer, last);
        var others = statements
            .Others(issuerId, symbol)
            .Select(other =>
                (
                    other.IssuerId,
                    Times: other.FiledOn.Count(date => date >= first && date <= lastUnderSymbol)
                )
            )
            .Where(other => other.Times > 0)
            .ToList();

        // With a succession the other registrant is the predecessor, not a rival; until the issuer's
        // own list is read, nobody knows which.
        UnrecordedVerdict Rival(CusipHandoverReason reason) =>
            keepsSymbol && unreadOwn.Count > 0
                ? NeedsLists(
                    verdict,
                    unreadOwn,
                    CusipUnreadEvidence.OwnFilingList,
                    CusipHandoverReason.BankruptcyUnread
                )
                : Refused(verdict, reason);
        // What part of the hits says is not reported either.
        var isSearched = _evidence.SearchedCusips.Contains(cusip);
        var filings = isSearched ? _evidence.OwnershipFilings[cusip].ToList() : [];
        var witnesses = OwnershipWitness
            .AtTheEnd(filings, last)
            .Where(witness => witness.Company != null)
            .GroupBy(witness => witness.Company)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var forOwn = witnesses.Where(entry => ciks.Contains(entry.Key)).Sum(entry => entry.Value);
        var forOther = witnesses
            .Where(entry => !ciks.Contains(entry.Key))
            .Select(entry => entry.Value)
            .DefaultIfEmpty()
            .Max();
        var (subject, countedFrom) = OwnershipWitness.Subject(filings, last);
        verdict = verdict with
        {
            SubjectCik = subject,
            OwnWitnesses = forOwn,
            OtherWitnesses = forOther,
        };
        // One filing can state another company's symbol by mistake; two do not.
        if (!succeeds && others.Any(other => other.Times >= 2))
            return Rival(CusipHandoverReason.OtherRegistrant);

        if (!isSearched)
            return Undecided(verdict, CusipHandoverReason.SubjectUnread) with
            {
                Unread = CusipUnreadEvidence.Search,
            };
        var namesOther = forOther >= 2 && forOther > forOwn;
        if (!succeeds && namesOther)
            return Rival(CusipHandoverReason.OwnershipFilersNameOther);

        var named = OwnWitnessesOf(filings, last, ciks, subject, countedFrom);
        var stated = statements
            .By(issuerId, symbol)
            .Where(date => date >= first && date <= last)
            .Select(date => (DateOnly?)date)
            .Min();
        if (
            stated <= last.AddDays(-WindowDays)
            && others.Count == 0
            && !namesOther
            && (subject == null || ciks.Contains(subject))
        )
            verdict = verdict with { Proof = CusipHandoverProof.CoverPages };
        else if (named.Count > 0 && others.Count == 0)
            verdict = verdict with
            {
                Proof = CusipHandoverProof.OwnershipFilings,
                // A filing read about another CIK of the issuer does not vouch for the subject.
                RestsOnSearchOnly = !named.Any(witness =>
                    witness.HasStoredFiling && (subject == null || witness.Company == subject)
                ),
            };
        else if (succeeds)
            verdict = verdict with { Proof = CusipHandoverProof.SuccessionNotice };

        if (verdict.Path == null)
            return Undecided(verdict, CusipHandoverReason.NoHandover);
        if (verdict.Proof == null)
            return NeedsLists(
                verdict,
                unreadOwn,
                CusipUnreadEvidence.OwnFilingList,
                others.Count == 0 && IsPeriodicFiler(ciks, last)
                    ? CusipHandoverReason.CoverPageUnread
                    : CusipHandoverReason.NoProof
            );

        if (verdict.Proof == CusipHandoverProof.SuccessionNotice)
        {
            (verdict, var failure) = Predecessor(verdict, round, own, issuer, filings, others);
            if (failure != null)
                return failure;
        }
        verdict = Bankruptcy(verdict, issuer, ciks);
        if (verdict.Reason != default)
            return verdict;

        if (!old.IsRead || !main.IsRead)
            return Undecided(verdict, CusipHandoverReason.ClassUnread);
        if (
            old.IsAmericanDepositary != main.IsAmericanDepositary
            && old.Source == CusipClassSource.Registration
            && main.Source == CusipClassSource.Registration
        )
            return Undecided(verdict, CusipHandoverReason.AdsAgainstShare);
        if (old.Letter.Length > 0 && main.Letter.Length > 0 && old.Letter != main.Letter)
            return Undecided(verdict, CusipHandoverReason.ClassDiffers);
        var isAlone = old.Letter.Length > 0 && !siblings.ContainsValue(old.Letter);
        if (siblings.Count > 0 && !(isAlone && old.Letter == main.Letter))
            return Undecided(verdict, CusipHandoverReason.SeveralCommonClasses);
        if (HasRival(verdict, issuer, own, symbol, mainSymbol, old.Letter))
            return Refused(verdict, CusipHandoverReason.TwoPredecessors);
        if (
            _evidence
                .LeavingCusips[issuerId]
                .Any(leaving => leaving == mainCusip || leaving == verdict.NextCusip)
        )
            return Undecided(verdict, CusipHandoverReason.SuccessorMoved);

        return verdict with
        {
            Outcome = CusipHandoverOutcome.Proven,
            Reason = verdict.Proof switch
            {
                CusipHandoverProof.CoverPages => CusipHandoverReason.CoverPages,
                CusipHandoverProof.OwnershipFilings => CusipHandoverReason.OwnershipFilings,
                _ => CusipHandoverReason.SuccessionNotice,
            },
            Bar = BarOf(verdict.WaitsFor),
        };
    }

    // The days the number traded under the symbol, and the last day of the stretch once every rename
    // of the same number is followed.
    private static (
        DateOnly First,
        DateOnly LastUnderSymbol,
        DateOnly Last,
        string LastSymbol
    ) Stretch(IReadOnlyList<CusipSpan> spans, string symbol)
    {
        var under = spans.Where(span => span.Symbol == symbol).ToList();
        var lastUnderSymbol = under.Max(span => span.Last);
        var (last, lastSymbol) = (lastUnderSymbol, symbol);
        while (
            spans
                .Where(span => span.First <= last.AddDays(WindowDays) && span.Last > last)
                .MaxBy(span => span.Last)
                is { } later
        )
            (last, lastSymbol) = (later.Last, later.Symbol);
        return (under.Min(span => span.First), lastUnderSymbol, last, lastSymbol);
    }

    private CusipClassReading ClassOf(
        CusipHandoverEvidence issuer,
        string cusip,
        string symbol = null
    )
    {
        var key = (issuer.IssuerId, cusip, symbol);
        if (!_classes.TryGetValue(key, out var reading))
            _classes[key] = reading = CusipClassReading.Read(issuer, cusip, symbol);
        return reading;
    }

    private static bool ShareCoverPage(
        CusipHandoverEvidence issuer,
        string symbol,
        string mainSymbol
    ) =>
        symbol != mainSymbol
        && issuer.Registrations.TryGetValue(symbol, out var old)
        && issuer.Registrations.TryGetValue(mainSymbol, out var main)
        && !string.IsNullOrEmpty(old.AccessionNumber)
        && old.AccessionNumber == main.AccessionNumber;

    // The issuer's other common shares when the stretch ended, with the letter of each: numbers that
    // traded then, and symbols registered on the same cover page.
    private Dictionary<string, string> Siblings(
        CusipHandoverEvidence issuer,
        IReadOnlySet<string> own,
        string symbol,
        string mainSymbol,
        string cusip,
        DateOnly last
    )
    {
        var day = last.AddDays(-WindowDays);
        var siblings = new Dictionary<string, string>(StringComparer.Ordinal);
        var traded = own.Where(other =>
            other != cusip
            && _evidence
                .Archive.OfCusip(other)
                .Any(span => span.First <= day && day <= span.Last && span.Symbol != symbol)
        );
        foreach (var other in traded)
        {
            var reading = ClassOf(issuer, other);
            if (reading.IsCommon)
                siblings[other] = reading.Letter;
        }
        if (
            !issuer.Registrations.TryGetValue(symbol, out var registered)
            || string.IsNullOrEmpty(registered.AccessionNumber)
        )
            return siblings;
        var symbols = siblings
            .Keys.SelectMany(_evidence.Archive.OfCusip)
            .Select(span => span.Symbol)
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            var other in issuer.Registrations.Values.Where(other =>
                other.Symbol != symbol
                && other.Symbol != mainSymbol
                && other.AccessionNumber == registered.AccessionNumber
                && !symbols.Contains(other.Symbol)
            )
        )
        {
            var reading = CusipClassReading.OfSymbol(issuer, other.Symbol);
            if (reading.IsCommon)
                siblings[other.Symbol] = reading.Letter;
        }
        return siblings;
    }

    private List<CusipSpan> Followers(
        Round round,
        IReadOnlySet<string> own,
        Guid issuerId,
        string symbol,
        string cusip,
        DateOnly lastUnderSymbol
    ) =>
        _evidence
            .Archive.OfSymbol(symbol)
            .Where(span =>
                span.Cusip != cusip
                && span.First >= lastUnderSymbol
                && span.First <= lastUnderSymbol.AddDays(WindowDays)
                && !round.Holds(issuerId, span.Cusip)
                && !CusipIdentity.SameIssuer(span.Cusip, cusip)
                && !own.Any(other => CusipIdentity.SameIssuer(other, span.Cusip))
            )
            .ToList();

    private bool IsTaken(Round round, Guid issuerId, CusipSpan follower) =>
        round.IsHeldByAnother(issuerId, follower.Cusip)
        || _evidence
            .Statements.ByOthers(issuerId, follower.Symbol)
            .Any(dates =>
                dates.Any(date =>
                    date >= follower.First.AddDays(-WindowDays)
                    && date <= follower.Last.AddDays(WindowDays)
                )
            );

    // To a number of the issuer under the main symbol, else through one that already leads there, else
    // by the dates of the two symbols. A delisting date is no handover here.
    private UnrecordedVerdict Handover(
        UnrecordedVerdict verdict,
        Round round,
        IReadOnlySet<string> own,
        CusipHandoverEvidence issuer,
        string symbol,
        string mainSymbol,
        IReadOnlySet<string> line
    )
    {
        var archive = _evidence.Archive;
        var last = verdict.LastSettledOn;
        var floor = last.AddDays(-WindowDays);
        var next = line.Append(mainSymbol)
            .Distinct()
            .SelectMany(archive.OfSymbol)
            .Concat(own.SelectMany(archive.OfCusip))
            .Where(span =>
                span.Cusip != verdict.Cusip
                && IsNear(span.First, last)
                && archive.OfCusip(span.Cusip)[0].First >= floor
            )
            .Distinct()
            .OrderBy(span => line.Contains(span.Symbol) ? 0 : 1)
            .ThenBy(span => span.First)
            .ThenBy(span => span.Cusip, StringComparer.Ordinal)
            .ToList();

        var direct = next.Where(span =>
                span.Symbol == mainSymbol
                && (
                    span.Cusip == issuer.MainCusip
                    || _evidence.CusipHolders[span.Cusip].Contains(issuer.IssuerId)
                    || round.PathOf((issuer.IssuerId, span.Cusip)) != null
                )
            )
            .MinBy(span => (span.First, span.Cusip));
        if (direct != null)
            return verdict with
            {
                Path = symbol == mainSymbol ? "same symbol" : "direct",
                NextCusip = direct.Cusip,
                NextStartsOn = direct.First,
            };
        foreach (var span in next)
        {
            var keepsSymbol = line.Contains(span.Symbol);
            // Two renames in one chain are one coincidence too many.
            if (
                round.PathOf((issuer.IssuerId, span.Cusip)) is not { } path
                || (!keepsSymbol && path.Contains("rename", StringComparison.Ordinal))
            )
                continue;
            return verdict with
            {
                Path = (keepsSymbol ? "same symbol > " : "rename > ") + path,
                NextCusip = span.Cusip,
                NextStartsOn = span.First,
            };
        }
        if (symbol == mainSymbol)
            return verdict;

        var reach = last.AddDays(StatementReachDays);
        var ends = _evidence
            .Statements.By(issuer.IssuerId, symbol)
            .Where(date => date <= reach)
            .TakeLast(1)
            .Append(last)
            .ToList();
        var starts = new[]
        {
            archive
                .OfSymbol(mainSymbol)
                .Where(span => span.Cusip == issuer.MainCusip && span.First >= floor)
                .Select(span => (DateOnly?)span.First)
                .Min(),
            _evidence
                .Statements.By(issuer.IssuerId, mainSymbol)
                .Where(date => date >= floor)
                .Select(date => (DateOnly?)date)
                .Min(),
        }
            .OfType<DateOnly>()
            .ToList();
        return starts.Any(start => ends.Any(end => IsNear(start, end))) && starts.Min() <= reach
            ? verdict with
            {
                Path = "cover dates",
                NextStartsOn = starts.Min(),
            }
            : verdict;
    }

    // The successor registers with a notice of its own; one filed by a registrant before it is about
    // an earlier change.
    private bool HasNotice(CusipHandoverEvidence issuer, DateOnly last) =>
        issuer
            .OwnCiks.Select(_evidence.FilingLists.GetValueOrDefault)
            .OfType<RegistrantFilingList>()
            .Any(list => list.SuccessionNotices.Any(date => IsNear(date, last)))
        || issuer.Successions.Any(succession =>
            succession.SuccessorCik != null
            && issuer.OwnCiks.Contains(succession.SuccessorCik)
            && IsNear(succession.HandoverOn, last)
        );

    private bool IsPeriodicFiler(IReadOnlySet<string> ciks, DateOnly last) =>
        ciks.Select(_evidence.FilingLists.GetValueOrDefault)
            .Any(list => list?.FirstPeriodicOn <= last.AddDays(-WindowDays));

    // The witnesses that make the number the issuer's: those behind its subject, or, without one, at
    // least two when none names another company. One of them must have filed while the number lived; a
    // filing made after the change can put the old number under the new name by mistake.
    private static IReadOnlyList<OwnershipWitness> OwnWitnessesOf(
        IReadOnlyCollection<OwnershipFiling> filings,
        DateOnly last,
        IReadOnlySet<string> ciks,
        string subject,
        DateOnly? countedFrom
    )
    {
        List<OwnershipWitness> named;
        if (subject != null)
        {
            if (!ciks.Contains(subject))
                return [];
            named = OwnershipWitness
                .AtTheEnd(filings, last, countedFrom)
                .Where(witness => witness.Company != null && ciks.Contains(witness.Company))
                .ToList();
        }
        else
        {
            var witnesses = OwnershipWitness
                .AtTheEnd(filings, last)
                .Where(witness => witness.Company != null)
                .ToList();
            named = witnesses.Where(witness => ciks.Contains(witness.Company)).ToList();
            if (named.Count < 2 || named.Count < witnesses.Count)
                return [];
        }
        return named.Any(witness => witness.FiledOn.Any(date => date <= last)) ? named : [];
    }

    private (UnrecordedVerdict Verdict, UnrecordedVerdict Failure) Predecessor(
        UnrecordedVerdict verdict,
        Round round,
        IReadOnlySet<string> own,
        CusipHandoverEvidence issuer,
        IReadOnlyCollection<OwnershipFiling> filings,
        IReadOnlyCollection<(Guid IssuerId, int Times)> others
    )
    {
        var last = verdict.LastSettledOn;
        var (company, several) = OwnershipWitness.Predecessor(filings, last, issuer.OwnCiks);
        if (company == null)
        {
            // An own number that ended the same day can be the other half of a combination.
            var endedTogether = own.Any(other =>
                other != verdict.Cusip
                && other != verdict.NextCusip
                && _evidence.Archive.OfCusip(other) is { Count: > 0 } spans
                && IsNear(spans.Max(span => span.Last), last)
            );
            return several || endedTogether || others.Count > 0
                ? (verdict, Undecided(verdict, CusipHandoverReason.PredecessorUnknown))
                : (verdict with { HasNoPredecessor = true }, null);
        }
        verdict = verdict with { PredecessorCik = company };
        if (others.Any(other => !_evidence.CikHolders[company].Contains(other.IssuerId)))
            return (verdict, Undecided(verdict, CusipHandoverReason.PredecessorUnknown));
        if (
            _evidence
                .CikHolders[company]
                .Where(holder => holder != issuer.IssuerId)
                .SelectMany(round.OwnCusips)
                .SelectMany(_evidence.Archive.OfCusip)
                .Any(span => span.Last > last.AddDays(WindowDays))
        )
            return (verdict, Refused(verdict, CusipHandoverReason.PredecessorStillListed));
        if (
            _evidence.FilingLists.TryGetValue(company, out var list)
            && !list.Exits.Any(date =>
                date >= last.AddDays(-ExitDaysBefore) && date <= last.AddDays(ExitDaysAfter)
            )
        )
            return (
                verdict,
                NeedsLists(
                    verdict,
                    Unread([company], last.AddDays(-ExitDaysBefore), last.AddDays(ExitDaysAfter)),
                    CusipUnreadEvidence.PredecessorFilingList,
                    CusipHandoverReason.PredecessorNotEnded
                )
            );
        return (verdict, null);
    }

    // Shares are mostly cancelled in a bankruptcy, so a number that follows one can be another share.
    // It sets a reason only when it ends the evaluation.
    private UnrecordedVerdict Bankruptcy(
        UnrecordedVerdict verdict,
        CusipHandoverEvidence issuer,
        IReadOnlySet<string> ciks
    )
    {
        var (first, last) = (verdict.FirstSettledOn, verdict.LastSettledOn);
        var reach = last.AddDays(-BankruptcyReachDays);
        var near = first > reach ? first : reach;
        var through = last.AddDays(WindowDays);
        var needed =
            verdict.PredecessorCik == null
                ? ciks
                : ciks.Append(verdict.PredecessorCik).ToHashSet(StringComparer.Ordinal);
        var lists = needed
            .Select(_evidence.FilingLists.GetValueOrDefault)
            .OfType<RegistrantFilingList>()
            .ToList();
        var reported = lists
            .SelectMany(list => list.Bankruptcies)
            .Concat(issuer.StoredBankruptcies)
            .Where(date => date >= (first < reach ? first : reach) && date <= through)
            .ToList();
        if (reported.Any(date => date >= near))
            return Refused(
                verdict with
                {
                    BankruptcyOn = reported.Where(date => date >= near).Min(),
                },
                CusipHandoverReason.Bankruptcy
            );

        var unread = Unread(needed, near, through);
        if (unread.Count > 0)
            return NeedsLists(
                verdict,
                unread,
                unread.SetEquals([verdict.PredecessorCik ?? string.Empty])
                    ? CusipUnreadEvidence.PredecessorFilingList
                    : CusipUnreadEvidence.OwnFilingList,
                CusipHandoverReason.BankruptcyUnread
            );

        var waits = verdict.WaitsFor;
        if (reported.Count > 0)
        {
            waits |= CusipHolderCondition.OlderBankruptcy;
            verdict = verdict with { BankruptcyOn = reported.Min() };
        }
        var earlier = Unread(needed, first < reach ? first : reach, through);
        if (earlier.Count > 0)
        {
            waits |= CusipHolderCondition.FilingListShort;
            verdict = verdict with
            {
                Unread = verdict.Unread | CusipUnreadEvidence.EarlierFilings,
                FilingListsNeeded = earlier,
            };
        }
        if (
            !issuer
                .StoredEightKs.Concat(lists.SelectMany(list => list.EightKs))
                .Any(date => date >= reach && date <= through)
        )
            waits |= CusipHolderCondition.NoEightK;
        if (verdict.Proof == CusipHandoverProof.SuccessionNotice)
            waits |= CusipHolderCondition.Succession;
        if (verdict.RestsOnSearchOnly)
            waits |= CusipHolderCondition.SearchOnly;
        return verdict with { WaitsFor = waits };
    }

    // Another common number of the issuer that ended at the same time without joining this line: two
    // shares cannot both be the main one's predecessor.
    private bool HasRival(
        UnrecordedVerdict verdict,
        CusipHandoverEvidence issuer,
        IReadOnlySet<string> own,
        string symbol,
        string mainSymbol,
        string letter
    )
    {
        var last = verdict.LastSettledOn;
        foreach (
            var other in own.Where(other =>
                other != verdict.Cusip && other != issuer.MainCusip && other != verdict.NextCusip
            )
        )
        {
            var spans = _evidence.Archive.OfCusip(other);
            foreach (
                var span in spans.Where(span =>
                    span.Symbol != symbol
                    && IsNear(span.Last, last)
                    && span.First <= last.AddDays(-WindowDays)
                )
            )
            {
                var reading = ClassOf(issuer, other, span.Symbol);
                if (
                    reading.IsCommon
                    && (
                        reading.Letter.Length == 0 || letter.Length == 0 || reading.Letter == letter
                    )
                    && !spans.Any(later =>
                        (later.Symbol == symbol || later.Symbol == mainSymbol)
                        && later.First >= span.Last.AddDays(-WindowDays)
                    )
                )
                    return true;
            }
        }
        return false;
    }

    private HashSet<string> Unread(IEnumerable<string> ciks, DateOnly from, DateOnly through) =>
        Unread(_evidence, ciks, from, through);

    /// <summary>The CIKs whose filing list does not cover the period.</summary>
    internal static HashSet<string> Unread(
        UnrecordedVerdictEvidence evidence,
        IEnumerable<string> ciks,
        DateOnly from,
        DateOnly through
    ) =>
        ciks.Where(cik =>
                !evidence.FilingLists.TryGetValue(cik, out var list)
                || list.From > from
                || list.Through < through
            )
            .ToHashSet(StringComparer.Ordinal);

    private static UnrecordedVerdict NeedsLists(
        UnrecordedVerdict verdict,
        IReadOnlySet<string> ciks,
        CusipUnreadEvidence unread,
        CusipHandoverReason reason
    ) =>
        Undecided(verdict, reason) with
        {
            FilingListsNeeded = ciks,
            Unread = ciks.Count > 0 ? verdict.Unread | unread : verdict.Unread,
        };

    private static bool IsNear(DateOnly one, DateOnly other) =>
        Math.Abs(one.DayNumber - other.DayNumber) <= WindowDays;

    private static (Guid IssuerId, string Cusip) Key(UnrecordedVerdictCase row) =>
        (row.IssuerId, row.Cusip);

    private static UnrecordedVerdict Refused(
        UnrecordedVerdict verdict,
        CusipHandoverReason reason
    ) => verdict with { Outcome = CusipHandoverOutcome.Refused, Reason = reason };

    private static UnrecordedVerdict Undecided(
        UnrecordedVerdict verdict,
        CusipHandoverReason reason
    ) => verdict with { Outcome = CusipHandoverOutcome.Undecided, Reason = reason };

    private enum UnreadHolders
    {
        Continue,
        AreNotShown,
        ProveNothing,
    }

    /// <summary>
    /// What one round takes as given: the records, and the proofs that stood at the end of the round
    /// before. The paths and inherited CIKs follow each verdict at once, so a chain read newest first
    /// settles in one round.
    /// </summary>
    private sealed class Round
    {
        private readonly UnrecordedVerdictEvidence _evidence;
        private readonly Dictionary<(Guid IssuerId, string Cusip), IReadOnlySet<string>> _inherited;
        private readonly Dictionary<(Guid IssuerId, string Cusip), string> _paths;
        private readonly ILookup<Guid, string> _provenCusips;
        private readonly ILookup<string, Guid> _provenHolders;
        private readonly Dictionary<Guid, IReadOnlySet<string>> _own = [];

        public Round(
            UnrecordedVerdictEvidence evidence,
            IReadOnlyDictionary<(Guid IssuerId, string Cusip), string> standing,
            Dictionary<(Guid IssuerId, string Cusip), IReadOnlySet<string>> inherited
        )
        {
            _evidence = evidence;
            _inherited = inherited;
            _paths = new(standing);
            _provenCusips = standing.Keys.ToLookup(key => key.IssuerId, key => key.Cusip);
            _provenHolders = standing.Keys.ToLookup(
                key => key.Cusip,
                key => key.IssuerId,
                StringComparer.Ordinal
            );
        }

        public IReadOnlySet<string> OwnCusips(Guid issuerId)
        {
            if (!_own.TryGetValue(issuerId, out var own))
                _own[issuerId] = own = _evidence
                    .OwnCusips[issuerId]
                    .Concat(_provenCusips[issuerId])
                    .ToHashSet(StringComparer.Ordinal);
            return own;
        }

        public bool Holds(Guid issuerId, string cusip) =>
            _evidence.CusipHolders[cusip].Contains(issuerId)
            || _provenHolders[cusip].Contains(issuerId);

        public bool IsHeldByAnother(Guid issuerId, string cusip) =>
            _evidence
                .CusipHolders[cusip]
                .Concat(_provenHolders[cusip])
                .Any(holder => holder != issuerId);

        public string PathOf((Guid IssuerId, string Cusip) number) =>
            _evidence.Recorded.GetValueOrDefault(number) ?? _paths.GetValueOrDefault(number);

        public IEnumerable<string> InheritedCiks((Guid IssuerId, string Cusip) number) =>
            number.Cusip == null
                ? []
                : _inherited.GetValueOrDefault(number) ?? new HashSet<string>();

        public void Prove(UnrecordedVerdict verdict)
        {
            var key = (verdict.IssuerId, verdict.Cusip);
            _paths[key] = verdict.Path;
            IEnumerable<string> ciks = verdict.Path.StartsWith(
                "same symbol",
                StringComparison.Ordinal
            )
                ? InheritedCiks((verdict.IssuerId, verdict.NextCusip))
                : [];
            if (verdict.PredecessorCik != null)
                ciks = ciks.Append(verdict.PredecessorCik);
            _inherited[key] = ciks.ToHashSet(StringComparer.Ordinal);
        }

        public void Drop((Guid IssuerId, string Cusip) number)
        {
            _paths.Remove(number);
            _inherited.Remove(number);
        }
    }
}
