using System.Transactions;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class FinancialFactRepository : BaseRepository<FinancialFact>
{
    private readonly FinancialConceptCatalog _catalog;
    private DateOnly? _knownOn;

    internal FinancialConceptCatalog Catalog => _catalog;

    public FinancialFactRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    [ActivatorUtilitiesConstructor]
    public FinancialFactRepository(
        EquiblesFinancialDbContext dbContext,
        FinancialConceptCatalog catalog = null
    )
        : base(dbContext)
    {
        _catalog = catalog;
    }

    /// <summary>
    /// A copy of this repository whose every read holds only the facts filed on or before
    /// <paramref name="day"/>, so a statement reads as it stood that day: a figure a later filing
    /// restated keeps the value filed first, and a period reported later is absent. Readers pick the
    /// newest filing among what is left, as they do among all facts.
    /// </summary>
    public FinancialFactRepository KnownOn(DateOnly day)
    {
        var copy = (FinancialFactRepository)MemberwiseClone();
        copy._knownOn = day;
        return copy;
    }

    protected IQueryable<FinancialFact> Known(IQueryable<FinancialFact> facts) =>
        _knownOn is { } day ? facts.Where(f => f.FiledDate <= day) : facts;

    /// <summary>
    /// Every stored fact except those read from a filing's statement table, which only the
    /// statement and fact readers list (<see cref="StatementFactRepository"/>). Told apart by form,
    /// never by source: the covering index carries the form, so the read stays index-only.
    /// </summary>
    public override IQueryable<FinancialFact> GetAll()
    {
        return Known(
            base.GetAll()
                .Where(f =>
                    f.Form != StatementTableForms.SixK && f.Form != StatementTableForms.SixKa
                )
        );
    }

    /// <summary>
    /// The (axis, member) pairs of every dimension set. A fact's pairs are the rows whose
    /// <see cref="FinancialDimensionSetMember.DimensionSetKey"/> equals its
    /// <see cref="FinancialFact.DimensionsKey"/>; a consolidated fact (empty key) has none.
    /// </summary>
    public virtual IQueryable<FinancialDimensionSetMember> GetDimensionMembers() =>
        DbContext.Set<FinancialDimensionSetMember>();

    internal IQueryable<Document> GetTrackedReportedStatementFilings(
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<string> accessions
    ) =>
        GetTrackedReportedStatementOwnership(issuerIds, accessions).Select(state => state.Document);

    internal IQueryable<ReportedStatementOwnership> GetTrackedReportedStatementOwnership(
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<string> accessions
    )
    {
        var documents = DbContext
            .Set<Document>()
            .Where(document =>
                issuerIds.Contains(document.EquityIssuerId)
                && accessions.Contains(document.AccessionNumber)
            );
        if (_knownOn is { } day)
            documents = documents.Where(document => document.ReportingDate <= day);
        return ReportedStatementOwnership
            .Read(DbContext, documents)
            .Where(state => state.RequiresProof);
    }

    /// <summary>
    /// The as-reported statements, for a reader that judges a fact by the line its own filing presents it as
    /// (<see cref="AnchoredStandIn.Presented"/>). A copy read as of a day holds only the statements filed by then.
    /// </summary>
    public virtual IQueryable<ReportedFinancialStatement> GetReportedStatements()
    {
        var statements = ReportedStatementOwnership.Readable(
            DbContext,
            DbContext.Set<ReportedFinancialStatement>()
        );
        return _knownOn is { } day ? statements.Where(s => s.FiledDate <= day) : statements;
    }

    internal IQueryable<EsefTaxonomyRead> GetEsefTaxonomyReads() =>
        DbContext.Set<EsefTaxonomyRead>();

    public IQueryable<FinancialFact> GetByIssuerId(Guid issuerId)
    {
        return GetAll().Where(f => f.EquityIssuerId == issuerId);
    }

    public IQueryable<FinancialFact> GetByIssuerIds(IReadOnlyCollection<Guid> issuerIds)
    {
        return GetAll().Where(f => issuerIds.Contains(f.EquityIssuerId));
    }

    /// <summary>
    /// Facts for the consolidated (no-dimension) context only — the figures the
    /// SEC Company Facts API reports, identified by an empty
    /// <see cref="FinancialFact.DimensionsKey"/>. Excludes the dimensional
    /// segment/geography/product rows the XBRL extractor adds: those share a
    /// concept, period and accession with their consolidated sibling, so a
    /// per-concept "latest filed" collapse would otherwise pick a segment value
    /// (e.g. iPhone revenue) in place of the total non-deterministically. Every
    /// statement/figure read path that renders consolidated numbers must use
    /// this, not <see cref="GetByIssuerId"/>.
    /// </summary>
    public IQueryable<FinancialFact> GetConsolidatedByIssuerId(Guid issuerId)
    {
        return Withheld(ConsolidatedByIssuerId(issuerId));
    }

    /// <inheritdoc cref="GetConsolidatedByIssuerId(Guid)"/>
    public IQueryable<FinancialFact> GetConsolidatedByIssuerIds(IReadOnlyCollection<Guid> issuerIds)
    {
        return Withheld(GetByIssuerIds(issuerIds).Where(f => f.DimensionsKey == ""));
    }

    /// <summary>
    /// The facts <see cref="GetConsolidatedByIssuerId(Guid)"/> holds for <paramref name="lines"/>, with only the checks
    /// that can withhold one of them. For every reader that names its lines: on prod, planning both checks takes about
    /// 11 ms a read, many times the read itself. Without a list it reads every line, with an empty one none, and keeps
    /// both checks.
    /// </summary>
    public IQueryable<FinancialFact> GetConsolidatedByIssuerId(
        Guid issuerId,
        IReadOnlyCollection<ConceptKey> lines
    )
    {
        return Withheld(ConsolidatedByIssuerId(issuerId), lines);
    }

    /// <inheritdoc cref="GetConsolidatedByIssuerId(Guid, IReadOnlyCollection{ConceptKey})"/>
    public IQueryable<FinancialFact> GetConsolidatedByIssuerIds(
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<ConceptKey> lines
    )
    {
        return Withheld(GetByIssuerIds(issuerIds).Where(f => f.DimensionsKey == ""), lines);
    }

    // The consolidated read gates check presentation of IFRS cost of sales, mis-tagged operating
    // income and source evidence for balances reported to a regulator. Each
    // is a hashed subplan over the issuers' candidate rows. The operating-income verdict is asked
    // only of an operating-income row (a CASE, which Postgres evaluates lazily), so a batch
    // reading P/E never builds it (41 to 45 ms on prod, 44 ms ungated), and a 500-issuer batch
    // reading operating income builds it once (0.15 to 0.19 s, against 44 ms ungated; about 1 ms
    // for one issuer). Planning them costs far more, so a read of named lines leaves out a gate
    // none of its lines concerns. A new gate must name the lines it can withhold here.
    // As a per-row condition instead, the read lost its index-only scan: the P/E batch took 719 ms.
    private IQueryable<FinancialFact> Withheld(
        IQueryable<FinancialFact> consolidated,
        IReadOnlyCollection<ConceptKey> lines = null
    )
    {
        var facts = consolidated;
        if (lines != null)
        {
            var lineIds = lines.Select(line => line.Id).ToList();
            facts = facts.Where(f => lineIds.Contains(f.FinancialConceptId));
        }
        // The gates take every figure of the issuers, never the named lines alone: totals the caller did not ask for
        // prove an operating income wrong.
        if (Concerns(lines, IsCostOfSales))
        {
            var byNature = ByNatureCostOfSalesIds(consolidated);
            facts = facts.Where(f => !byNature.Contains(f.Id));
        }
        if (Concerns(lines, OperatingIncomeMistag.CanRefuse))
        {
            // Keep `f.Id NOT IN (SubPlan)` behind a CASE (not `!A || B`, which EF translates to
            // the OR the query translation test forbids) so outer `f` retains its Index Only Scan
            // on IX_FinancialFact_IssuerConceptPeriod. When the catalog snapshot is warm, binding
            // concrete uuid[] ids avoids the concept subqueries and lets the verdict probe `all`
            // directly instead of repeating the batch issuer array filter.
            // The second verdict reads the filed statements and who owns them, so a read that names
            // no IFRS operating income leaves it out.
            var beforeDepreciation = Concerns(
                lines,
                OperatingIncomeMistag.CanRefuseBeforeDepreciation
            );
            var charges = beforeDepreciation ? GetPresentedCharges() : null;
            if (TryGetOperatingIncomeMistagConceptIds(out var conceptIds))
            {
                var incomeIds = conceptIds.IncomeIds;
                var mistagged = OperatingIncomeMistag.Ids(
                    consolidated,
                    GetAll(),
                    conceptIds,
                    charges,
                    beforeDepreciation
                );
                facts = facts.Where(f =>
                    incomeIds.Contains(f.FinancialConceptId) ? !mistagged.Contains(f.Id) : true
                );
            }
            else
            {
                var incomeIds = OperatingIncomeMistag.IncomeConceptIds(GetConcepts());
                var mistagged = OperatingIncomeMistag.Ids(
                    consolidated,
                    GetAll(),
                    GetConcepts(),
                    charges,
                    beforeDepreciation
                );
                facts = facts.Where(f =>
                    incomeIds.Contains(f.FinancialConceptId) ? !mistagged.Contains(f.Id) : true
                );
            }
        }
        if (Concerns(lines, RegulatorBalances.IsReserved))
        {
            var reserved = RegulatorBalances.ConceptIds(GetConcepts());
            var admitted = RegulatorBalances.AdmittedIds(consolidated, GetConcepts());
            facts = facts.Where(f =>
                reserved.Contains(f.FinancialConceptId) ? admitted.Contains(f.Id) : true
            );
        }
        return facts;
    }

    // Without a list, or with an empty one, a gate concerns the read.
    private static bool Concerns(
        IReadOnlyCollection<ConceptKey> lines,
        Func<FactTaxonomy, string, bool> canWithhold
    ) => lines is not { Count: > 0 } || lines.Any(line => canWithhold(line.Taxonomy, line.Tag));

    private IQueryable<Guid> WithheldIds(IQueryable<FinancialFact> consolidated)
    {
        var reserved = RegulatorBalances.ConceptIds(GetConcepts());
        return ByNatureCostOfSalesIds(consolidated)
            .Concat(OperatingIncomeMistagIds(consolidated))
            .Concat(
                consolidated
                    .Where(f => reserved.Contains(f.FinancialConceptId))
                    .Select(f => f.Id)
                    .Except(RegulatorBalances.AdmittedIds(consolidated, GetConcepts()))
            );
    }

    // Sheet dating reads spans, not a cost line, so it skips the cost-of-sales gate and keeps
    // its index-friendly predicate.
    private IQueryable<FinancialFact> ConsolidatedByIssuerId(Guid issuerId)
    {
        return GetByIssuerId(issuerId).Where(f => f.DimensionsKey == "");
    }

    /// <summary>
    /// The consolidated facts <see cref="GetConsolidatedByIssuerId(Guid)"/> drops for an issuer, for a
    /// read that must load every dimension and so cannot start from the gated accessor.
    /// </summary>
    public IQueryable<Guid> GetWithheldConsolidatedIds(Guid issuerId)
    {
        return WithheldIds(ConsolidatedByIssuerId(issuerId));
    }

    /// <summary>
    /// The operating-income facts <see cref="OperatingIncomeMistag"/> refuses for an issuer, alone:
    /// for a dimensional read that never applied the by-nature cost-of-sales gate and must not start
    /// to (the agent's statement card).
    /// </summary>
    public IQueryable<Guid> GetOperatingIncomeMistagIds(Guid issuerId)
    {
        return OperatingIncomeMistagIds(ConsolidatedByIssuerId(issuerId));
    }

    private IQueryable<Guid> OperatingIncomeMistagIds(IQueryable<FinancialFact> consolidated) =>
        TryGetOperatingIncomeMistagConceptIds(out var conceptIds)
            ? OperatingIncomeMistag.Ids(consolidated, GetAll(), conceptIds, GetPresentedCharges())
            : OperatingIncomeMistag.Ids(
                consolidated,
                GetAll(),
                GetConcepts(),
                GetPresentedCharges()
            );

    // The columns of the filed income statements OperatingIncomeMistag may read a charge's place
    // from, over the JSON the statements are stored as. Null where the database has no jsonb. The
    // verdict asks for one filing's column at a time, which the issuer index serves.
    private IQueryable<PresentedCharge> GetPresentedCharges()
    {
        if (DbContext == null || !DbContext.Database.IsNpgsql())
            return null;
        // Only a statement every other reader may read proves anything: in a filing several companies
        // share, one not proven to be this company's holds another's figures.
        var readable = GetReportedStatements();
        return DbContext
            .Database.SqlQueryRaw<PresentedCharge>(PresentedChargesSql)
            .Where(charge => readable.Any(statement => statement.Id == charge.StatementId));
    }

    private static readonly string PresentedChargesSql = BuildPresentedChargesSql();

    private static string BuildPresentedChargesSql()
    {
        var revenue = TagList(IfrsTags(OperatingIncomeMistag.RevenueAlias));
        var costs = TagList(OperatingIncomeMistag.OperatingCostTags);
        var charge = TagList(OperatingIncomeMistag.ChargeTags);
        var pretax = TagList(OperatingIncomeMistag.PretaxTags);
        var income = (int)ReportedStatementKind.Income;
        var comprehensiveIncome = (int)ReportedStatementKind.ComprehensiveIncome;
        return $"""
            SELECT s."Id" AS "StatementId", s."EquityIssuerId", s."AccessionNumber", k."PeriodStart", k."PeriodEnd", k."Currency",
                l.revenue * k.scale AS "Revenue", l.costs * k.scale AS "Costs", l.charge * k.scale AS "Charge"
            FROM "ReportedFinancialStatement" AS s
            CROSS JOIN LATERAL (
                SELECT (o.n - 1)::int AS i, o.v->>'Currency' AS "Currency", (o.v->>'Scale')::numeric AS scale,
                    (o.v->>'PeriodEnd')::date AS "PeriodEnd",
                    ((o.v->>'PeriodEnd')::date + 1 - make_interval(months =>
                        substring(o.v->>'Duration' from '^([0-9]+) Months Ended$')::int))::date AS "PeriodStart"
                FROM jsonb_array_elements(
                    CASE jsonb_typeof(s."Payload"->'Columns') WHEN 'array' THEN s."Payload"->'Columns' END
                ) WITH ORDINALITY AS o(v, n)
            ) AS k
            CROSS JOIN LATERAL (
                SELECT max(b.a) FILTER (WHERE b.is_revenue) AS revenue,
                    max(b.a) FILTER (WHERE b.is_between AND b.is_cost) AS costs,
                    max(b.a) FILTER (WHERE b.is_between AND b.is_charge) AS charge,
                    max(b.a) FILTER (WHERE b.is_pretax) AS pretax,
                    sum(b.a) FILTER (WHERE b.is_between) AS deducted,
                    count(*) FILTER (WHERE b.is_revenue) AS revenue_rows,
                    count(*) FILTER (WHERE b.is_pretax) AS pretax_rows,
                    count(*) FILTER (WHERE b.is_between AND b.is_cost) AS cost_rows,
                    count(*) FILTER (WHERE b.is_between AND b.is_charge) AS charge_rows,
                    count(*) FILTER (WHERE b.is_between AND b.is_total) AS total_rows,
                    count(b.member) FILTER (WHERE b.is_within) AS member_rows
                FROM (
                    SELECT x.*, x.n > min(x.n) FILTER (WHERE x.is_revenue) OVER ()
                        AND x.n < min(x.n) FILTER (WHERE x.is_pretax) OVER () AS is_between,
                        x.n BETWEEN min(x.n) FILTER (WHERE x.is_revenue) OVER ()
                            AND min(x.n) FILTER (WHERE x.is_pretax) OVER () AS is_within
                    FROM (
                        SELECT r.n, (r.v->'Values'->>k.i)::numeric AS a, (r.v->>'IsTotal')::boolean AS is_total,
                            r.v->>'PresentationContext' AS member,
                            r.v->>'Taxonomy' = 'ifrs-full' AND r.v->>'Concept' IN ({revenue}) AS is_revenue,
                            r.v->>'Taxonomy' = 'ifrs-full' AND r.v->>'Concept' IN ({costs}) AS is_cost,
                            r.v->>'Taxonomy' = 'ifrs-full' AND r.v->>'Concept' IN ({charge}) AS is_charge,
                            r.v->>'Taxonomy' = 'ifrs-full' AND r.v->>'Concept' IN ({pretax}) AS is_pretax
                        FROM jsonb_array_elements(
                            CASE jsonb_typeof(s."Payload"->'Rows') WHEN 'array' THEN s."Payload"->'Rows' END
                        ) WITH ORDINALITY AS r(v, n)
                        WHERE NOT (r.v->>'IsAbstract')::boolean
                    ) AS x
                ) AS b
            ) AS l
            WHERE s."Kind" IN ({income}, {comprehensiveIncome})
                AND NOT s."IsLimitedScope" AND NOT s."IsParenthetical"
                AND l.revenue_rows = 1 AND l.pretax_rows = 1 AND l.cost_rows = 1 AND l.charge_rows = 1
                AND l.total_rows = 0 AND l.member_rows = 0
                AND l.charge <> 0 AND l.revenue - l.deducted = l.pretax
            """;
    }

    private static IEnumerable<string> IfrsTags(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? concepts.Where(c => c.Taxonomy == FactTaxonomy.IfrsFull).Select(c => c.Tag)
            : [];

    private static string TagList(IEnumerable<string> tags) =>
        string.Join(", ", tags.Select(tag => $"'{tag}'"));

    private bool TryGetOperatingIncomeMistagConceptIds(
        out OperatingIncomeMistagConceptIds conceptIds
    )
    {
        if (
            _catalog != null
            && DbContext != null
            && DbContext.Database.IsNpgsql()
            && DbContext.Database.CurrentTransaction == null
            && Transaction.Current == null
            && _catalog.TryGetSnapshot(out var snapshot)
            && OperatingIncomeMistag.TryResolveConceptIds(
                snapshot,
                static key => key.Id,
                out conceptIds
            )
        )
        {
            return true;
        }

        conceptIds = default;
        return false;
    }

    /// <summary>
    /// <paramref name="facts"/> without the withheld consolidated facts and their own filing's
    /// dimensional cuts of the same line and span, for a reader that falls back to a dimensional
    /// fact where a line has no consolidated one: VICI's FY2020 10-K tagged its two segments'
    /// operating income with their expense totals too (299.771M and 21.247M, summing to the
    /// refused 321.018M), and a segment must never stand in for a refused total.
    /// </summary>
    public static List<FinancialFact> WithoutWithheld(
        IEnumerable<FinancialFact> facts,
        IReadOnlySet<Guid> withheldIds
    )
    {
        var list = facts.ToList();
        var withheldLines = list.Where(f => withheldIds.Contains(f.Id)).Select(LineOf).ToHashSet();
        if (withheldLines.Count == 0)
            return list;
        return list.Where(f => !withheldLines.Contains(LineOf(f))).ToList();
    }

    // One filing's line and span: a withheld fact's own dimensional cuts share it.
    private static (Guid, string, DateOnly, DateOnly, string) LineOf(FinancialFact f) =>
        (f.FinancialConceptId, f.AccessionNumber, f.PeriodStart, f.PeriodEnd, f.Unit);

    /// <summary>
    /// The IFRS <c>CostOfSales</c> facts dropped because the same filing states no function-of-expense
    /// line for the same period, since only that presentation (IAS 1.103) makes it the whole cost of revenue.
    /// </summary>
    private IQueryable<Guid> ByNatureCostOfSalesIds(IQueryable<FinancialFact> consolidated)
    {
        // Excluded ids are one hashed subplan over the scoped cost-of-sales rows, so no read
        // joins the concept table per fact.
        var concepts = GetConcepts();
        var costOfSalesIds = concepts
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && c.Tag == IfrsCostOfSalesTag)
            .Select(c => c.Id);
        var functionOfExpenseIds = concepts
            .Where(c =>
                c.Taxonomy == FactTaxonomy.IfrsFull && IfrsFunctionOfExpenseTags.Contains(c.Tag)
            )
            .Select(c => c.Id);
        // The proof stays correlated only; repeating the issuer list in it steers Postgres to the
        // slower concept/period index.
        var all = GetAll();
        return consolidated
            .Where(c => costOfSalesIds.Contains(c.FinancialConceptId))
            .Where(c =>
                !all.Any(p =>
                    p.EquityIssuerId == c.EquityIssuerId
                    && p.AccessionNumber == c.AccessionNumber
                    && p.PeriodStart == c.PeriodStart
                    && p.PeriodEnd == c.PeriodEnd
                    && p.DimensionsKey == ""
                    && functionOfExpenseIds.Contains(p.FinancialConceptId)
                )
            )
            .Select(c => c.Id);
    }

    // The one line ByNatureCostOfSalesIds can withhold.
    private static bool IsCostOfSales(FactTaxonomy taxonomy, string tag) =>
        taxonomy == FactTaxonomy.IfrsFull && tag == IfrsCostOfSalesTag;

    internal IQueryable<PublishedIncomeStatement.SourceFiling> GetSourceFilings(
        IReadOnlyCollection<Guid> ids
    ) =>
        DbContext
            .Set<Document>()
            .AsNoTracking()
            .Where(document => ids.Contains(document.Id))
            .Select(document => new PublishedIncomeStatement.SourceFiling(
                document.Id,
                document.EquityIssuerId,
                document.AccessionNumber,
                document.DocumentType,
                document.ReportingDate,
                document.ReportingForDate
            ));

    protected virtual IQueryable<FinancialConcept> GetConcepts() =>
        DbContext.Set<FinancialConcept>();

    /// <summary>The stored us-gaap concepts of the tags, to name the lines of a read.</summary>
    internal Task<List<ConceptKey>> ResolveUsGaap(
        IReadOnlyCollection<string> tags,
        CancellationToken cancellationToken
    ) =>
        GetConcepts()
            .Where(c => c.Taxonomy == FactTaxonomy.UsGaap && tags.Contains(c.Tag))
            .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
            .ToListAsync(cancellationToken);

    private const string IfrsCostOfSalesTag = "CostOfSales";

    // Lines only a function-of-expense income statement carries.
    private static readonly string[] IfrsFunctionOfExpenseTags =
    [
        "GrossProfit",
        "DistributionCosts",
        "AdministrativeExpense",
        "SellingGeneralAndAdministrativeExpense",
        "SellingExpense",
        "SalesAndMarketingExpense",
        "GeneralAndAdministrativeExpense",
        "OtherExpenseByFunction",
    ];

    /// <summary>
    /// The period's own consolidated flow facts that measure the requested granularity, the
    /// spans the flow statements render at (<see cref="StatementLineFacts.MeasuresGranularity"/>
    /// in SQL). Where these end is where the period ends, and the only evidence of it that a
    /// balance sheet, which has no span of its own, can be dated by. A half-year is read where it is
    /// stored: a first half under the second quarter's stamp, a second half as the end of its year.
    /// </summary>
    public IQueryable<FinancialFact> GetMeasuredFlows(
        Guid issuerId,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        IReadOnlyCollection<Guid> flowConceptIds
    )
    {
        var (stamp, span) = fiscalPeriod switch
        {
            SecFiscalPeriod.H1 => (SecFiscalPeriod.Q2, SecFiscalPeriod.H1),
            SecFiscalPeriod.H2 => (SecFiscalPeriod.FullYear, SecFiscalPeriod.FullYear),
            _ => (fiscalPeriod, fiscalPeriod),
        };
        return ConsolidatedByIssuerId(issuerId)
            .Where(f =>
                f.FiscalYear == fiscalYear
                && f.FiscalPeriod == stamp
                && flowConceptIds.Contains(f.FinancialConceptId)
            )
            .Where(StatementLineFacts.MeasuresGranularityInSql(span));
    }

    /// <summary>
    /// Consolidated point facts stated within <paramref name="toleranceDays"/> of a date, under
    /// ANY fiscal stamp: the importer dates an interim instant by the filer's own fiscal-year
    /// label and a duration by the calendar year its period ends in, so for every filer whose
    /// year is named differently a balance sheet sits one bucket away from its own flows.
    /// </summary>
    public IQueryable<FinancialFact> GetStatedNear(
        Guid issuerId,
        IReadOnlyCollection<Guid> conceptIds,
        DateOnly date,
        int toleranceDays
    )
    {
        var from = date.AddDays(-toleranceDays);
        var to = date.AddDays(toleranceDays);
        return ConsolidatedByIssuerId(issuerId)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodEnd == f.PeriodStart
                && f.PeriodEnd >= from
                && f.PeriodEnd <= to
            );
    }
}
