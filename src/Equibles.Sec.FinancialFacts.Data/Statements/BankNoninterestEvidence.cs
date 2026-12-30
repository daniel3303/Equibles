using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>A component and its separately printed total in a bank's filed income statement.</summary>
internal sealed class BankNoninterestEvidence
{
    internal const string OtherIncomeTag = "OtherIncome";
    internal const string InterestExpenseOperatingTag = "InterestExpenseOperating";
    internal const string NetImpairmentTag =
        "ImpairedAssetsToBeDisposedOfByMethodOtherThanSaleAmountOfImpairmentLoss";
    private const string UsGaap = "us-gaap";

    private readonly Dictionary<Column, FinancialFact> _totals = new();
    private readonly Dictionary<Column, FinancialFact> _interest = new();
    private readonly Dictionary<Column, FinancialFact> _parts = new();
    private readonly Dictionary<Column, (decimal Net, decimal Total)> _claims = new();
    private readonly Dictionary<Column, decimal> _headlineFloors = new();
    private readonly HashSet<Column> _discarded = [];

    private sealed record Suspect(
        Column Column,
        FinancialFact Interest,
        FinancialFact Part,
        decimal Net,
        decimal Provision,
        decimal After,
        decimal Costs,
        decimal Pretax,
        decimal? Other,
        decimal? Gross,
        decimal? InterestCost,
        decimal Impairment
    )
    {
        public decimal TotalOther => Pretax + Costs - After - Impairment;
        public bool ContrarySign => Interest.Value != Net;
        public bool BothInterestChecks =>
            Gross is { } gross
            && InterestCost is { } expense
            && expense >= 0m
            && gross - expense == Net;
    }

    internal bool IsEmpty => _parts.Count == 0;

    internal static IEnumerable<(Guid Issuer, string Accession)> Accessions(
        BankSumEvidence evidence
    ) => Suspects(evidence).Select(s => (s.Column.Period.IssuerId, s.Column.Accession)).Distinct();

    internal static BankNoninterestEvidence Read(
        BankSumEvidence evidence,
        IReadOnlyCollection<PublishedIncomeStatement> statements,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> heldFilings
    )
    {
        var result = new BankNoninterestEvidence();
        var ownershipScoped = heldFilings != null;
        heldFilings ??= [];
        if (
            statements.Count == 0
            && heldFilings.Count == 0
            && !evidence.Columns.Any(c => evidence.States(c, OtherIncomeTag))
        )
            return result;
        var byFiling = statements.ToLookup(s => (s.EquityIssuerId, s.AccessionNumber));
        var heldByFiling = heldFilings.ToLookup(f => (f.EquityIssuerId, f.AccessionNumber));
        var verified = new List<(Suspect Column, PublishedIncomeStatement Statement)>();
        var heldParts = new List<Suspect>();
        foreach (var suspect in Suspects(evidence))
        {
            var key = (suspect.Column.Period.IssuerId, suspect.Column.Accession);
            var readable = byFiling[key].ToList();
            if (readable is [var statement])
            {
                if (Proves(statement, suspect, out var namedTotal))
                    verified.Add((suspect, statement));
                if (namedTotal is { } alternative)
                {
                    result._parts[suspect.Column] = suspect.Part;
                    if (ownershipScoped)
                        result.GuardHeadline(suspect, alternative);
                }
            }
            if (
                heldByFiling[key].Any(filing => Matches(filing, suspect))
                && !readable.Exists(s => s.IsOfItsReport && Matches(s.Filing, suspect))
                && BankSumProof.Closed(evidence, suspect.Column)
                    != suspect.Interest.Value + suspect.Part.Value
            )
            {
                result._parts[suspect.Column] = suspect.Part;
                heldParts.Add(suspect);
                result.GuardHeadline(suspect, suspect.TotalOther);
            }
            // An independently contradicted component can be refused, but its alternative
            // only supplies an amount where the statement names and proves that total.
            if (suspect.Other == suspect.TotalOther && suspect.BothInterestChecks)
            {
                result._parts[suspect.Column] = suspect.Part;
                result._claims[suspect.Column] = (suspect.Net, suspect.Net + suspect.TotalOther);
            }
        }

        foreach (var (suspect, statement) in verified)
        {
            result._parts[suspect.Column] = suspect.Part;
            result._claims[suspect.Column] = (suspect.Net, suspect.Net + suspect.TotalOther);
            if (suspect.ContrarySign)
            {
                if (ConfirmsSignError(evidence, suspect, verified))
                    result._discarded.Add(suspect.Column);
                continue;
            }

            result._totals.Add(suspect.Column, Printed(suspect.Part, suspect.TotalOther));
            result._interest.Add(suspect.Column, Printed(suspect.Interest, suspect.Net));

            FinancialFact Printed(FinancialFact asFiled, decimal value)
            {
                var copy = asFiled.Restamped(asFiled.FiscalYear, asFiled.FiscalPeriod);
                copy.Value = value;
                copy.DocumentId = statement.Filing.DocumentId;
                // The raw noninterest tag is a component, so a net sum on this
                // statement basis cannot subtract a sum of the unverified tags.
                copy.Source = FinancialFactSource.ReportedStatement;
                return copy;
            }
        }
        result.RejectRepeatedParts(evidence, heldParts);
        return result;
    }

    private static bool Matches(PublishedIncomeStatement.SourceFiling filing, Suspect suspect) =>
        filing.Form == suspect.Column.Form
        && filing.FiledDate == suspect.Column.Filed
        && (suspect.Interest.DocumentId == null || suspect.Interest.DocumentId == filing.DocumentId)
        && (suspect.Part.DocumentId == null || suspect.Part.DocumentId == filing.DocumentId);

    // A component can rule out a smaller headline even when its alternative total is unproved.
    private void GuardHeadline(Suspect suspect, decimal alternative)
    {
        if (
            !suspect.ContrarySign
            && suspect.Net > 0m
            && suspect.Part.Value >= 0m
            && alternative > suspect.Part.Value
            && !FiledBankRevenue.SameWithinRounding(alternative, suspect.Part.Value)
        )
            _headlineFloors[suspect.Column] = suspect.Net;
    }

    // An earlier release repeating both rejected figures supplies the same unsupported sum.
    private void RejectRepeatedParts(BankSumEvidence evidence, List<Suspect> heldParts)
    {
        foreach (var held in heldParts)
            foreach (var column in evidence.Columns)
            {
                if (
                    column.Rank < held.Column.Rank
                    || column.Filed > held.Column.Filed
                    || !column.Period.IsSamePeriodAs(held.Column.Period)
                    || _parts.ContainsKey(column)
                    || evidence.Amount(column, NetInterest) is not { } net
                    || evidence.Amount(column, Noninterest) is not { } part
                    || !FiledBankRevenue.SameWithinRounding(held.Interest.Value, net)
                    || !FiledBankRevenue.SameWithinRounding(held.Part.Value, part)
                    || BankSumProof.Closed(evidence, column) == net + part
                )
                    continue;
                _parts.Add(column, evidence.Facts(column, Noninterest)[0]);
            }
    }

    internal FinancialFact ReadInterest(FinancialFact fact) =>
        _discarded.Contains(new(fact)) ? null : _interest.GetValueOrDefault(new(fact), fact);

    internal FinancialFact ReadNoninterest(FinancialFact fact)
    {
        var column = new Column(fact);
        return _totals.TryGetValue(column, out var total) ? total
            : _parts.ContainsKey(column) ? null
            : fact;
    }

    internal IEnumerable<(RevenuePeriod Period, decimal Part)> RefusedParts(
        BankSumEvidence evidence
    ) =>
        _parts
            .Keys.Select(c => (c.Period, evidence.Amount(c, NetInterest).GetValueOrDefault()))
            .Where(p => p.Item2 > 0m);

    // A cumulative remainder must not recreate a rejected exact quarter under its fiscal label.
    internal IEnumerable<FinancialFact> UnsupportedQuarters() =>
        _parts
            .Where(p =>
                p.Key.IsQuarter
                && !_totals.Keys.Any(whole => whole.Period.IsSamePeriodAs(p.Key.Period))
            )
            .Select(p => p.Value);

    internal bool IsRejectedComponent(FinancialFact fact)
    {
        var column = new Column(fact);
        return _parts.ContainsKey(column)
            && (!_totals.TryGetValue(column, out var total) || fact.Value != total.Value);
    }

    internal bool IsIncompleteHeadline(FinancialFact fact)
    {
        var column = new Column(fact);
        if (
            _claims.TryGetValue(column, out var claim)
            && claim.Total > claim.Net
            && Below(claim.Net)
        )
            return true;
        return fact.Value > 0m && _headlineFloors.TryGetValue(column, out var net) && Below(net);

        bool Below(decimal net) =>
            fact.Value < net && !FiledBankRevenue.SameWithinRounding(fact.Value, net);
    }

    // A changed component can disprove an older total before its own statement proves a replacement.
    internal bool Refuses(FinancialFact sum)
    {
        var filed = new Column(sum);
        return _claims.Any(claim =>
            claim.Key.Filed >= filed.Filed
            && claim.Key.Rank <= filed.Rank
            && claim.Key.Period.IsSamePeriodAs(filed.Period)
            && !_discarded.Contains(claim.Key)
            && !FiledBankRevenue.SameWithinRounding(sum.Value, claim.Value.Total)
        );
    }

    private static IEnumerable<Suspect> Suspects(BankSumEvidence evidence)
    {
        foreach (var c in evidence.Columns)
        {
            if (
                !c.IsPeriodic && !FinancialFactSourcePriority.IsInterimPeriodicForm(c.Form)
                || !CurrencyUnits.IsCurrency(c.Period.Unit)
                || evidence.Amount(c, NetInterest) is not { } netAsFiled
                || evidence.Amount(c, Noninterest) is not { } otherAsFiled
                || evidence.Amount(c, Provision) is not { } provision
                || evidence.Amount(c, AfterProvision) is not { } after
                || evidence.Amount(c, Costs) is not { } costs
                || PretaxOf(evidence, c) is not { } pretax
                || netAsFiled != after + provision && netAsFiled != -(after + provision)
                || after + provision <= 0m
            )
                continue;

            var other = evidence.Amount(c, OtherIncomeTag);
            var simple = pretax + costs - after;
            var impairment =
                other is { } printedOther
                && evidence.Amount(c, NetImpairmentTag) is < 0m and var loss
                && simple - loss == printedOther
                    ? loss
                    : 0m;
            if (
                FiledBankRevenue.SameWithinRounding(simple - impairment, otherAsFiled)
                || evidence.States(c, OtherIncomeTag) && other != simple - impairment
            )
                continue;

            var candidate = new Suspect(
                c,
                evidence.Facts(c, NetInterest)[0],
                evidence.Facts(c, Noninterest)[0],
                after + provision,
                provision,
                after,
                costs,
                pretax,
                other,
                evidence.Amount(c, GrossInterest),
                evidence.Amount(c, InterestExpense, InterestExpenseOperatingTag),
                impairment
            );
            if (LabelsItsSpan(evidence, candidate))
                yield return candidate;
        }
    }

    private static bool LabelsItsSpan(BankSumEvidence evidence, Suspect candidate)
    {
        var (column, interest, other) = (candidate.Column, candidate.Interest, candidate.Part);
        var stamp = (interest.FiscalYear, interest.FiscalPeriod);
        if (stamp != (other.FiscalYear, other.FiscalPeriod) || stamp.FiscalYear <= 0)
            return false;
        if (column.IsYear)
            return stamp.FiscalPeriod == SecFiscalPeriod.FullYear;
        if (!column.IsQuarter)
            return stamp.FiscalPeriod is SecFiscalPeriod.Q2 or SecFiscalPeriod.Q3;

        var versions = evidence
            .Columns.Where(version =>
                version.IsPeriodic
                && version.Period == column.Period
                && version.Filed <= column.Filed
            )
            .OrderByDescending(version => version.Filed)
            .ThenByDescending(version => version.Accession, StringComparer.Ordinal)
            .ToList();
        return BankSplitQuarter.IdentifyQuarter(evidence, versions) is { } identified
            && evidence
                .Facts(identified, Tags)
                .Exists(f => (f.FiscalYear, f.FiscalPeriod) == stamp);
    }

    private static decimal? PretaxOf(BankSumEvidence evidence, Column c)
    {
        if (evidence.States(c, ForeignPretax))
            return null;
        var tagged = evidence.Amount(c, [.. Pretax, DomesticPretax]);
        var incomeAndTax = evidence.Amount(c, Earnings) + evidence.Amount(c, Tax);
        return tagged != null && incomeAndTax != null && tagged != incomeAndTax
            ? null
            : tagged ?? incomeAndTax;
    }

    private static bool Proves(
        PublishedIncomeStatement statement,
        Suspect candidate,
        out decimal? namedTotal
    )
    {
        namedTotal = null;
        var (column, period) = (candidate.Column, candidate.Column.Period);
        if (
            !statement.IsOfItsReport
            || statement.Form != column.Form
            || statement.FiledDate != column.Filed
            || statement.Currency != period.Unit
            || statement.Scale <= 0
            || statement.Payload == null
            || candidate.Interest.DocumentId is { } netDocument
                && netDocument != statement.Filing.DocumentId
            || candidate.Part.DocumentId is { } otherDocument
                && otherDocument != statement.Filing.DocumentId
        )
            return false;

        var columns = statement.Payload.Columns;
        var at = columns.FindIndex(header => Matches(header));
        if (at < 0 || columns.FindLastIndex(header => Matches(header)) != at)
            return false;
        var rows = statement.Payload.Rows;
        var net = Only(NetInterest);
        var provision = Only(Provision);
        var after = Only(AfterProvision);
        var impairment = Only(NetImpairmentTag);
        // A separately printed loss is outside noninterest income. Only the exact
        // tagged and signed line can account for it, never a calculated residual.
        var heading = candidate.Impairment == 0m ? after + 1 : impairment + 1;
        var component = Only(Noninterest);
        var total = Only(OtherIncomeTag);
        var costs = Only(Costs);
        var pretax = Only([.. Pretax, DomesticPretax, "OperatingIncomeLoss"]);
        if (
            net < 0
            || provision <= net
            || after <= provision
            || component <= heading
            || total <= component
            || costs <= total
            || pretax <= costs
            || rows.Skip(net).Take(pretax - net + 1).Any(row => row.PresentationContext != null)
            || !rows[heading].IsAbstract
            || !NamesSection(rows[heading].Label, rows[total].Label)
            || rows.Skip(heading + 1).Take(total - heading - 1).Any(row => row.IsAbstract)
            || Letters(rows[provision].Label).Contains("only", StringComparison.Ordinal)
            || rows[component].IsTotal
            || rows[component].Depth <= rows[total].Depth
            || !rows[total].IsTotal
            || rows.Count(row => NamesNoninterestTotal(row.Label)) != 1
        )
            return false;

        if (
            Value(component) == candidate.Part.Value
            && Value(total) is { } printedOther
            && printedOther != candidate.Part.Value
        )
            namedTotal = printedOther;
        return namedTotal.HasValue
            && NamesPretax(rows[pretax].Label)
            && (
                candidate.Impairment == 0m
                || impairment > after
                    && Value(impairment) == candidate.Impairment
                    && Letters(rows[impairment].Label)
                        == "netimpairmentlossesoninvestmentsecurities"
            )
            && Value(net) == candidate.Interest.Value
            && Value(provision) == candidate.Provision
            && Value(after) == candidate.After
            && Value(total) == candidate.TotalOther
            && Value(costs) == candidate.Costs
            && Value(pretax) == candidate.Pretax
            && (
                !candidate.ContrarySign
                || candidate.BothInterestChecks
                    && Value(Only(GrossInterest)) == candidate.Gross
                    && Value(Only(InterestExpense, InterestExpenseOperatingTag))
                        == candidate.InterestCost
            );

        bool Matches(ReportedStatementColumn header) =>
            !header.IsInstant
            && header.PeriodEnd == period.End
            && header.Currency == period.Unit
            && header.Scale == statement.Scale
            && StatedNoninterestIncome.Months(header.Duration) is { } months
            && months is 3 or 6 or 9 or 12
            && period.End.AddDays(1).AddMonths(-months) == period.Start;

        int Only(params string[] tags)
        {
            var first = rows.FindIndex(IsLine);
            return first == rows.FindLastIndex(IsLine) ? first : -1;
            bool IsLine(ReportedStatementRow row) =>
                !row.IsAbstract && row.Taxonomy == UsGaap && tags.Contains(row.Concept);
        }

        decimal? Value(int row) =>
            row >= 0 && rows[row].Values.Count > at ? rows[row].Values[at] * statement.Scale : null;
    }

    private static bool ConfirmsSignError(
        BankSumEvidence evidence,
        Suspect suspect,
        List<(Suspect Column, PublishedIncomeStatement Statement)> verified
    )
    {
        var span = suspect.Column.Period;
        var earlier = verified.FindAll(p =>
            p.Column.Column.Period == span
            && p.Column.Column.Filed < suspect.Column.Filed
            && !p.Column.ContrarySign
            && p.Column.Net == suspect.Net
            && p.Column.TotalOther == suspect.TotalOther
        );
        if (earlier.Count == 0)
            return false;
        var since = earlier.Max(s => s.Column.Column.Filed);
        return evidence
            .Columns.Where(c => c.IsPeriodic && c.Period == span && c.Filed >= since)
            .All(c =>
                (
                    evidence.Amount(c, NetInterest) is not { } net
                    || net == suspect.Net
                    || c == suspect.Column
                )
                && (
                    evidence.Amount(c, OtherIncomeTag) is not { } other
                    || other == suspect.TotalOther
                )
                && (
                    evidence.Amount(c, Noninterest) is not { } tagged
                    || tagged == suspect.Part.Value
                    || tagged == suspect.TotalOther
                )
            );
    }

    private static bool NamesPretax(string label) =>
        Letters(label)
            is "incomebeforeincometaxes"
                or "incomelossbeforeincometaxes"
                or "incomebeforetaxes";

    private static bool NamesNoninterestTotal(string label)
    {
        var letters = Letters(label);
        return letters == "totalotherincome"
            || letters.Contains("noninterestincome", StringComparison.Ordinal)
                && letters.Contains("total", StringComparison.Ordinal);
    }

    private static bool NamesSection(string heading, string total) =>
        (Letters(heading), Letters(total))
            is
                ("noninterestincome", "totalnoninterestincome")
                or
                ("otherincome", "totalotherincome");

    private static string Letters(string label) =>
        string.Concat((label ?? "").Where(char.IsLetter)).ToLowerInvariant();
}
