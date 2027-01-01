using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Unit contracts for <see cref="NormalizedNetInterestIncome"/>: exact veto preservation, disproved-repeat
/// exclusion, exact-span direct preference, unambiguous same-filing derivation, conflict withholding,
/// provenance across <see cref="FinancialFact.Restamped"/>, and bank revenue isolation.
/// </summary>
public partial class NormalizedNetInterestIncomeTests
{
    private static readonly Guid IssuerA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid IssuerB = Guid.Parse("10000000-0000-0000-0000-000000000002");

    private const string NetInterestTag = "InterestIncomeExpenseNet";
    private const string GrossInterestTag = "InterestAndDividendIncomeOperating";
    private const string InterestExpenseTag = "InterestExpense";
    private const string AfterProvisionTag = "InterestIncomeExpenseAfterProvisionForLoanLoss";
    private const string ProvisionOtherTag = "ProvisionForLoanLeaseAndOtherLosses";
    private const string ProvisionLoanTag = "ProvisionForLoanAndLeaseLosses";

    private static readonly Dictionary<string, Guid> ConceptIds =
        NormalizedNetInterestIncome.EvidenceTags.ToDictionary(tag => tag, _ => Guid.NewGuid());

    private static readonly Guid NiiId = ConceptIds[NetInterestTag];
    private static readonly Guid NoninterestId = Guid.NewGuid();
    private static readonly Guid FeeId = Guid.NewGuid();

    private static FinancialFact Fact(
        Guid issuerId,
        string tag,
        string accession,
        DocumentType form,
        string filed,
        string start,
        string end,
        int fiscalYear,
        SecFiscalPeriod period,
        decimal thousands,
        string unit = "USD",
        string dimensionsKey = "",
        Guid? documentId = null,
        Guid? conceptIdOverride = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = issuerId,
            FinancialConceptId = conceptIdOverride ?? ConceptIds[tag],
            DocumentId = documentId,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            Value = thousands * 1_000m,
            FiscalYear = fiscalYear,
            FiscalPeriod = period,
            Form = form,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
            DimensionsKey = dimensionsKey,
        };

    private static List<(string Tag, FinancialFact Fact)> Column(
        Guid issuerId,
        string accession,
        DocumentType form,
        string filed,
        string start,
        string end,
        int fiscalYear,
        SecFiscalPeriod period,
        Guid? documentId,
        params (string Tag, decimal Thousands)[] lines
    ) =>
        [
            .. lines.Select(line =>
                (
                    line.Tag,
                    Fact(
                        issuerId,
                        line.Tag,
                        accession,
                        form,
                        filed,
                        start,
                        end,
                        fiscalYear,
                        period,
                        line.Thousands,
                        documentId: documentId
                    )
                )
            ),
        ];

    private static List<FinancialFact> NiiFacts(
        IEnumerable<(string Tag, FinancialFact Fact)> rows
    ) => rows.Where(r => r.Tag == NetInterestTag).Select(r => r.Fact).ToList();

    [Fact]
    public void Read_FourExactDirectPeriods_PrefersDirectAndExcludesGrossAndRepeats()
    {
        var docQ1 = Guid.NewGuid();
        var docK14 = Guid.NewGuid();
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        // Quarterly bank 2012 Q1..Q3: direct 10-Qs, 2013-02-25 repeat 10-K without after-provision,
        // and 2014-02-21 full-proof 10-K.
        (
            string Start,
            string End,
            SecFiscalPeriod Period,
            string EarlyFiled,
            string LateFiled,
            decimal Direct,
            decimal Gross,
            decimal Ie,
            decimal After,
            decimal Prov
        )[] quarters =
        [
            (
                "2012-01-01",
                "2012-03-31",
                SecFiscalPeriod.Q1,
                "2012-05-10",
                "2013-05-01",
                33_321,
                39_140,
                5_819,
                24_049,
                9_272
            ),
            (
                "2012-04-01",
                "2012-06-30",
                SecFiscalPeriod.Q2,
                "2012-08-02",
                "2013-08-01",
                33_819,
                39_370,
                5_551,
                26_796,
                7_023
            ),
            (
                "2012-07-01",
                "2012-09-30",
                SecFiscalPeriod.Q3,
                "2012-11-02",
                "2013-10-31",
                33_795,
                38_820,
                5_025,
                31_490,
                2_305
            ),
        ];
        var seq = 1;
        foreach (var q in quarters)
        {
            evidence.AddRange(
                Column(
                    IssuerA,
                    $"0000000001-12-00000{seq}",
                    DocumentType.TenQ,
                    q.EarlyFiled,
                    q.Start,
                    q.End,
                    2012,
                    q.Period,
                    docQ1,
                    (NetInterestTag, q.Direct),
                    (GrossInterestTag, q.Gross),
                    (InterestExpenseTag, q.Ie),
                    (AfterProvisionTag, q.After),
                    (ProvisionLoanTag, q.Prov)
                )
            );
            evidence.AddRange(
                Column(
                    IssuerA,
                    "0000000001-13-000001",
                    DocumentType.TenK,
                    "2013-02-25",
                    q.Start,
                    q.End,
                    2012,
                    q.Period,
                    null,
                    (NetInterestTag, q.Gross),
                    (InterestExpenseTag, q.Ie),
                    (ProvisionLoanTag, q.Prov)
                )
            );
            evidence.AddRange(
                Column(
                    IssuerA,
                    $"0000000001-13-00000{seq + 1}",
                    DocumentType.TenQ,
                    q.LateFiled,
                    q.Start,
                    q.End,
                    2012,
                    q.Period,
                    docQ1,
                    (NetInterestTag, q.Direct),
                    (GrossInterestTag, q.Gross),
                    (InterestExpenseTag, q.Ie),
                    (AfterProvisionTag, q.After),
                    (ProvisionLoanTag, q.Prov)
                )
            );
            evidence.AddRange(
                Column(
                    IssuerA,
                    "0000000001-14-000001",
                    DocumentType.TenK,
                    "2014-02-21",
                    q.Start,
                    q.End,
                    2012,
                    q.Period,
                    docK14,
                    (NetInterestTag, q.Gross),
                    (InterestExpenseTag, q.Ie),
                    (AfterProvisionTag, q.After),
                    (ProvisionLoanTag, q.Prov)
                )
            );
            seq++;
        }
        // Annual bank FY2009: exact direct 2010-11-16 10-K vs 2011-11-18 gross 10-K.
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-10-000001",
                DocumentType.TenK,
                "2010-11-16",
                "2008-10-01",
                "2009-09-30",
                2009,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 373_147),
                (GrossInterestTag, 691_774),
                (InterestExpenseTag, 318_627),
                (AfterProvisionTag, 180_147),
                (ProvisionLoanTag, 193_000)
            )
        );
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-11-000001",
                DocumentType.TenK,
                "2011-11-18",
                "2008-10-01",
                "2009-09-30",
                2009,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 691_774),
                (InterestExpenseTag, 318_627),
                (AfterProvisionTag, 180_147),
                (ProvisionLoanTag, 193_000)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );

        reading.Derived.Should().BeEmpty();
        reading.WithheldPeriods.Should().BeEmpty();
        var priority = new Dictionary<Guid, int> { [NiiId] = 0 };
        var latestA = FlowFactRows.Pick(
            reading.Facts.FindAll(f => f.EquityIssuerId == IssuerA),
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        latestA
            .OrderBy(f => f.FiscalPeriod)
            .Select(f => (f.FiscalPeriod, f.Value, f.FiledDate))
            .Should()
            .Equal(
                (SecFiscalPeriod.Q1, 33_321_000m, new DateOnly(2013, 5, 1)),
                (SecFiscalPeriod.Q2, 33_819_000m, new DateOnly(2013, 8, 1)),
                (SecFiscalPeriod.Q3, 33_795_000m, new DateOnly(2013, 10, 31))
            );
        var originalA = FlowFactRows.Pick(
            reading.Facts.FindAll(f => f.EquityIssuerId == IssuerA),
            priority,
            asOriginallyReported: true,
            formFilter: null,
            yearsFromReports: false
        );
        originalA
            .OrderBy(f => f.FiscalPeriod)
            .Select(f => (f.FiscalPeriod, f.Value, f.FiledDate))
            .Should()
            .Equal(
                (SecFiscalPeriod.Q1, 33_321_000m, new DateOnly(2012, 5, 10)),
                (SecFiscalPeriod.Q2, 33_819_000m, new DateOnly(2012, 8, 2)),
                (SecFiscalPeriod.Q3, 33_795_000m, new DateOnly(2012, 11, 2))
            );
        var fy2009 = FlowFactRows.Pick(
            reading.Facts.FindAll(f => f.EquityIssuerId == IssuerB),
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        fy2009.Should().ContainSingle();
        fy2009[0].Value.Should().Be(373_147_000m);
        fy2009[0].FiledDate.Should().Be(new DateOnly(2010, 11, 16));
        NormalizedNetInterestIncome.IsDerived(fy2009[0]).Should().BeFalse();
    }

    [Fact]
    public void Read_ShiftedCorroboration_NeverTreatsOneDayLaterDirectAsDirectForEarlierStartSpan()
    {
        var doc12 = Guid.NewGuid();
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        // 2010-11-16 direct starts 2009-10-01 (one day later than 2012-11-21's 2009-09-30).
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-10-000001",
                DocumentType.TenK,
                "2010-11-16",
                "2009-10-01",
                "2010-09-30",
                2010,
                SecFiscalPeriod.FullYear,
                Guid.NewGuid(),
                (NetInterestTag, 394_459),
                (GrossInterestTag, 663_560),
                (InterestExpenseTag, 269_101),
                (AfterProvisionTag, 214_550),
                (ProvisionLoanTag, 179_909)
            )
        );
        // 2011-11-18 gross shares exact 2009-10-01..2010-09-30 span with 2010-11-16 -> dropped in favor of direct.
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-11-000001",
                DocumentType.TenK,
                "2011-11-18",
                "2009-10-01",
                "2010-09-30",
                2010,
                SecFiscalPeriod.FullYear,
                Guid.NewGuid(),
                (NetInterestTag, 663_560),
                (InterestExpenseTag, 269_101),
                (AfterProvisionTag, 214_550),
                (ProvisionLoanTag, 179_909)
            )
        );
        // 2012-11-21 gross covers 2009-09-30..2010-09-30: 663.560 - 269.101 = 214.550 + 179.909 = 394.459m.
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-12-000001",
                DocumentType.TenK,
                "2012-11-21",
                "2009-09-30",
                "2010-09-30",
                2010,
                SecFiscalPeriod.FullYear,
                doc12,
                (NetInterestTag, 663_560),
                (InterestExpenseTag, 269_101),
                (AfterProvisionTag, 214_550),
                (ProvisionLoanTag, 179_909)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        var priority = new Dictionary<Guid, int> { [NiiId] = 0 };

        // Latest picks 2012-11-21 as exact-derived (not treated as direct via 2010-11-16's shifted span).
        var latest = FlowFactRows.Pick(
            reading.Facts,
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        latest.Should().ContainSingle();
        latest[0].Value.Should().Be(394_459_000m);
        latest[0].PeriodStart.Should().Be(new DateOnly(2009, 9, 30));
        latest[0].FiledDate.Should().Be(new DateOnly(2012, 11, 21));
        latest[0].DocumentId.Should().Be(doc12);
        NormalizedNetInterestIncome.IsDerived(latest[0]).Should().BeTrue();
        reading.IncludesDerived(latest[0]).Should().BeTrue();

        // Original picks 2010-11-16 direct.
        var original = FlowFactRows.Pick(
            reading.Facts,
            priority,
            asOriginallyReported: true,
            formFilter: null,
            yearsFromReports: false
        );
        original.Should().ContainSingle();
        original[0].Value.Should().Be(394_459_000m);
        original[0].PeriodStart.Should().Be(new DateOnly(2009, 10, 1));
        original[0].FiledDate.Should().Be(new DateOnly(2010, 11, 16));
        NormalizedNetInterestIncome.IsDerived(original[0]).Should().BeFalse();

        // As-of 2011-12-01 (before 2012-11-21): 2011-11-18 drops in favor of exact-span 2010-11-16 direct.
        var asOf2011 = evidence.FindAll(e => e.Fact.FiledDate <= new DateOnly(2011, 12, 1));
        var reading2011 = NormalizedNetInterestIncome.Read(
            NiiFacts(asOf2011),
            asOf2011,
            new HashSet<Guid> { NiiId }
        );
        reading2011.Derived.Should().BeEmpty();
        var latest2011 = FlowFactRows.Pick(
            reading2011.Facts,
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        latest2011.Should().ContainSingle();
        latest2011[0].FiledDate.Should().Be(new DateOnly(2010, 11, 16));
        NormalizedNetInterestIncome.IsDerived(latest2011[0]).Should().BeFalse();
    }

    [Fact]
    public void Read_ThreeDerivedOnlyPeriods_ExcludesRepeatAndMultiProvisionAmbiguity()
    {
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        // 2012 Q4: 2013-02-25 repeat (no after-provision) + 2014-02-21 full proof -> derived 34,291k dated 2014-02-21.
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-13-000001",
                DocumentType.TenK,
                "2013-02-25",
                "2012-10-01",
                "2012-12-31",
                2012,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 38_920),
                (InterestExpenseTag, 4_629),
                (ProvisionLoanTag, 4_215)
            )
        );
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-10-01",
                "2012-12-31",
                2012,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 38_920),
                (InterestExpenseTag, 4_629),
                (AfterProvisionTag, 30_076),
                (ProvisionLoanTag, 4_215)
            )
        );
        // 2013 Q4: 2014-02-21 full proof -> derived 35,654k.
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2013-10-01",
                "2013-12-31",
                2013,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 38_779),
                (InterestExpenseTag, 3_125),
                (AfterProvisionTag, 34_092),
                (ProvisionLoanTag, 1_562)
            )
        );
        // FY2011: 2012-11-21 has TWO distinct provision amounts (excluded, must NOT derive),
        // 2013-11-26 has ONE unambiguous provision -> derived 416,939k dated 2013-11-26.
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-12-000001",
                DocumentType.TenK,
                "2012-11-21",
                "2010-09-30",
                "2011-09-30",
                2011,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 644_635),
                (InterestExpenseTag, 227_696),
                (AfterProvisionTag, 323_835),
                (ProvisionLoanTag, 93_104),
                (ProvisionOtherTag, 92_351)
            )
        );
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-13-000001",
                DocumentType.TenK,
                "2013-11-26",
                "2010-09-30",
                "2011-09-30",
                2011,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 644_635),
                (InterestExpenseTag, 227_696),
                (AfterProvisionTag, 323_835),
                (ProvisionLoanTag, 93_104)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );

        reading.Facts.Should().HaveCount(3);
        reading.Facts.Should().OnlyContain(f => NormalizedNetInterestIncome.IsDerived(f));
        reading
            .Facts.OrderBy(f => f.PeriodEnd)
            .Select(f => (f.Value, f.FiledDate))
            .Should()
            .Equal(
                (416_939_000m, new DateOnly(2013, 11, 26)),
                (34_291_000m, new DateOnly(2014, 2, 21)),
                (35_654_000m, new DateOnly(2014, 2, 21))
            );

        // Multi-provision column alone (before 2013-11-26): excluded AND withheld, never derived.
        var multiOnly = evidence.FindAll(e =>
            e.Fact.EquityIssuerId == IssuerB && e.Fact.FiledDate <= new DateOnly(2012, 11, 21)
        );
        var multiReading = NormalizedNetInterestIncome.Read(
            NiiFacts(multiOnly),
            multiOnly,
            new HashSet<Guid> { NiiId }
        );
        multiReading.Facts.Should().BeEmpty();
        multiReading.Derived.Should().BeEmpty();
        multiReading.WithheldPeriods.Should().ContainSingle();

        // As-of 2013-02-25: no 2014-02-21 proof leaks back into the earlier cutoff.
        var asOf2013 = evidence.FindAll(e =>
            e.Fact.EquityIssuerId == IssuerA && e.Fact.FiledDate <= new DateOnly(2013, 2, 25)
        );
        var asOf2013Reading = NormalizedNetInterestIncome.Read(
            NiiFacts(asOf2013),
            asOf2013,
            new HashSet<Guid> { NiiId }
        );
        asOf2013Reading.Facts.Should().ContainSingle().Which.Value.Should().Be(38_920_000m);
        asOf2013Reading.Derived.Should().BeEmpty();
    }

    [Theory]
    [InlineData("true-net-with-gross")]
    [InlineData("true-net-no-gross")]
    [InlineData("off-by-one")]
    [InlineData("zero-expense")]
    [InlineData("negative-expense")]
    [InlineData("contradictory-gross")]
    [InlineData("alternative-provision-plausible")]
    [InlineData("ambiguous-expense")]
    public void Read_TrueNetAndNonQualifyingControls_LeaveTaggedAmountUntouched(string scenario)
    {
        var lines = scenario switch
        {
            "true-net-with-gross" => new[]
            {
                (NetInterestTag, 33_321m),
                (GrossInterestTag, 39_140m),
                (InterestExpenseTag, 5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            },
            "true-net-no-gross" =>
            [
                (NetInterestTag, 33_321m),
                (InterestExpenseTag, 5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            ],
            "off-by-one" =>
            [
                (NetInterestTag, 39_140m),
                (InterestExpenseTag, 5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272.001m),
            ],
            "zero-expense" =>
            [
                (NetInterestTag, 33_321m),
                (InterestExpenseTag, 0m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            ],
            "negative-expense" =>
            [
                (NetInterestTag, 27_502m),
                (InterestExpenseTag, -5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            ],
            "contradictory-gross" =>
            [
                (NetInterestTag, 39_140m),
                (GrossInterestTag, 39_141m),
                (InterestExpenseTag, 5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            ],
            "alternative-provision-plausible" =>
            [
                (NetInterestTag, 39_140m),
                (InterestExpenseTag, 5_819m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
                (ProvisionOtherTag, 15_091m),
            ],
            "ambiguous-expense" =>
            [
                (NetInterestTag, 39_140m),
                (InterestExpenseTag, 5_819m),
                (InterestExpenseTag, 5_820m),
                (AfterProvisionTag, 24_049m),
                (ProvisionLoanTag, 9_272m),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        var evidence = Column(
            IssuerA,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-01-01",
            "2012-03-31",
            2012,
            SecFiscalPeriod.Q1,
            null,
            lines
        );
        var nii = NiiFacts(evidence);

        var reading = NormalizedNetInterestIncome.Read(nii, evidence, new HashSet<Guid> { NiiId });

        reading.Facts.Should().Equal(nii);
        reading.Derived.Should().BeEmpty();
        reading.WithheldPeriods.Should().BeEmpty();
    }

    [Fact]
    public void Read_SameAuthorityConflictAndContradictedRepeat_WithholdPeriodAndBlockDerivedQuarters()
    {
        // Same-date conflict: two filings on 2014-02-21 yielding different reconciled amounts.
        var sameDay = new List<(string Tag, FinancialFact Fact)>();
        sameDay.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-10-01",
                "2012-12-31",
                2012,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 38_920),
                (InterestExpenseTag, 4_629),
                (AfterProvisionTag, 30_076),
                (ProvisionLoanTag, 4_215)
            )
        );
        sameDay.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000002",
                DocumentType.TenK,
                "2014-02-21",
                "2012-10-01",
                "2012-12-31",
                2012,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 34_000)
            )
        );
        var conflictReading = NormalizedNetInterestIncome.Read(
            NiiFacts(sameDay),
            sameDay,
            new HashSet<Guid> { NiiId }
        );
        conflictReading.Facts.Should().BeEmpty();
        conflictReading.WithheldPeriods.Should().ContainSingle();
        // A worked-out quarter for that withheld period is also dropped by FilterDerived.
        var fakeDerivedQ4 = new FinancialFact
        {
            EquityIssuerId = IssuerA,
            FinancialConceptId = NiiId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2012, 10, 1),
            PeriodEnd = new DateOnly(2012, 12, 31),
            FiscalYear = 2012,
            FiscalPeriod = SecFiscalPeriod.Q4,
            Value = 34_291_000m,
            WorkedOutFrom = [sameDay[0].Fact],
        };
        conflictReading.FilterDerived([fakeDerivedQ4]).Should().BeEmpty();

        // Superseding repeat whose proven net (33,321k) disagrees with earlier direct (33,000k)
        // must withhold rather than revive the contradicted earlier direct figure.
        var contradictedRepeat = new List<(string Tag, FinancialFact Fact)>();
        contradictedRepeat.AddRange(
            Column(
                IssuerA,
                "0000000001-12-000001",
                DocumentType.TenQ,
                "2012-05-10",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 33_000)
            )
        );
        // Proved in a 2013-02-25 filing with different expense (33,321k), then repeated on 2014-02-21
        // without after-provision AND with a different expense (6,000k -> 33,140k).
        contradictedRepeat.AddRange(
            Column(
                IssuerA,
                "0000000001-13-000001",
                DocumentType.TenK,
                "2013-02-25",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 39_140),
                (InterestExpenseTag, 5_819),
                (AfterProvisionTag, 24_049),
                (ProvisionLoanTag, 9_272)
            )
        );
        contradictedRepeat.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 39_140),
                (InterestExpenseTag, 6_000)
            )
        );
        var repeatConflict = NormalizedNetInterestIncome.Read(
            NiiFacts(contradictedRepeat),
            contradictedRepeat,
            new HashSet<Guid> { NiiId }
        );
        repeatConflict.Facts.Should().BeEmpty();
        repeatConflict.WithheldPeriods.Should().ContainSingle();
    }

    [Fact]
    public void Read_DimensionalFacts_DoNotAffectConsolidatedProofOrPassAsDirectWitness()
    {
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-10-01",
                "2012-12-31",
                2012,
                SecFiscalPeriod.Q4,
                null,
                (NetInterestTag, 38_920),
                (InterestExpenseTag, 4_629),
                (AfterProvisionTag, 30_076),
                (ProvisionLoanTag, 4_215)
            )
        );
        // Dimensional segment facts in the same filing: a segment interest expense must not make
        // consolidated interest expense ambiguous, and a segment NII at 34,291k must not pose as direct.
        var segExpense = Fact(
            IssuerA,
            InterestExpenseTag,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            1_000m,
            dimensionsKey: "seg-axis=retail"
        );
        var segDirect = Fact(
            IssuerA,
            NetInterestTag,
            "0000000001-13-000001",
            DocumentType.TenQ,
            "2013-02-01",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            34_291m,
            dimensionsKey: "seg-axis=retail"
        );
        evidence.Add((InterestExpenseTag, segExpense));
        evidence.Add((NetInterestTag, segDirect));

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );

        var consolidated = reading.Facts.Single(f => f.DimensionsKey == "");
        consolidated.Value.Should().Be(34_291_000m);
        NormalizedNetInterestIncome.IsDerived(consolidated).Should().BeTrue();
        reading.Facts.Should().Contain(segDirect);
        NormalizedNetInterestIncome.IsDerived(segDirect).Should().BeFalse();
    }

    [Fact]
    public void DerivedCopy_PreservesProvenanceAcrossRestampedAndNeverActsAsDirectEvidence()
    {
        var docA = Guid.NewGuid();
        var docB = Guid.NewGuid();
        var evidence = Column(
            IssuerA,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.FullYear, // Q4 filed under FY stamp, later promoted via Restamped
            docA,
            (NetInterestTag, 38_920),
            (InterestExpenseTag, 4_629),
            (AfterProvisionTag, 30_076),
            (ProvisionLoanTag, 4_215)
        );
        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        var derived = reading.Facts.Single();
        derived.DocumentId.Should().Be(docA);

        // Further Restamped copy (e.g. ReportedQuarterPromotion): preserves derived marker,
        // FactCalculations recognition, and Unmodified() == null.
        var promoted = derived.Restamped(2012, SecFiscalPeriod.Q4);
        NormalizedNetInterestIncome.IsDerived(promoted).Should().BeTrue();
        promoted.Unmodified(_ => false).Should().BeNull();
        var calculations = new FactCalculations(null, AnnualFactRows.Empty, []);
        calculations.Of(promoted).Should().NotBeNull();
        calculations.Of(promoted).Basis.Should().Be(NormalizedNetInterestIncome.DerivedBasis);
        calculations.Behind(promoted).Should().ContainSingle();

        // Feeding a repeat derived copy back alongside raw gross evidence must NEVER let it
        // masquerade as direct evidence and turn the gross column into DropForDirect.
        var replayedEvidence = new List<(string Tag, FinancialFact Fact)>(evidence)
        {
            (NetInterestTag, promoted),
        };
        var replayed = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            replayedEvidence,
            new HashSet<Guid> { NiiId }
        );
        replayed.Facts.Should().ContainSingle();
        NormalizedNetInterestIncome.IsDerived(replayed.Facts[0]).Should().BeTrue();

        // Mixed DocumentIds across evidence facts clear DocumentId on the derived copy.
        evidence[1].Fact.DocumentId = docB;
        var mixedDoc = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        mixedDoc.Facts.Single().DocumentId.Should().BeNull();

        // Unrelated RestampedAsComputed copy preserves its own semantics and is not marked normalized NII.
        var unrelated = evidence[0].Fact.RestampedAsComputed(2012, SecFiscalPeriod.Q4);
        unrelated.Value = 50_000_000m;
        var unrelatedRestamped = unrelated.Restamped(2012, SecFiscalPeriod.Q4);
        NormalizedNetInterestIncome.IsDerived(unrelated).Should().BeFalse();
        NormalizedNetInterestIncome.IsDerived(unrelatedRestamped).Should().BeFalse();
        unrelatedRestamped.Unmodified(_ => false).Should().BeNull();
        calculations.Of(unrelatedRestamped).Should().BeNull();
    }

    [Fact]
    public void DerivedNetInterest_DoesNotFeedBankTopLineOrChangeFeeProtection()
    {
        var evidence = Column(
            IssuerA,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            null,
            (NetInterestTag, 38_920),
            (InterestExpenseTag, 4_629),
            (AfterProvisionTag, 30_076),
            (ProvisionLoanTag, 4_215)
        );
        var derived = NormalizedNetInterestIncome
            .Read(NiiFacts(evidence), evidence, new HashSet<Guid> { NiiId })
            .Facts.Single();
        var noninterest = Fact(
            IssuerA,
            NetInterestTag,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            11_565m,
            conceptIdOverride: NoninterestId
        );
        var fee = Fact(
            IssuerA,
            NetInterestTag,
            "0000000001-14-000001",
            DocumentType.TenK,
            "2014-02-21",
            "2012-10-01",
            "2012-12-31",
            2012,
            SecFiscalPeriod.Q4,
            5_000m,
            conceptIdOverride: FeeId
        );

        // Derived normalized net-interest copies must never create a BankTopLine sum.
        BankTopLine.PickForPeriod(null, derived, noninterest).Should().BeNull();
        BankTopLine.PickForPeriod(fee, derived, noninterest).Should().BeSameAs(fee);
        BankTopLine
            .Fold([], [derived], [noninterest], new Dictionary<Guid, int>())
            .Facts.Should()
            .BeEmpty();

        // Concept-dictionary overload and BankSumProof overload match the tuple overload.
        var conceptMap = ConceptIds.ToDictionary(
            kv => kv.Value,
            kv => (FactTaxonomy.UsGaap, kv.Key)
        );
        var byDict = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence.Select(e => e.Fact).ToList(),
            conceptMap,
            new HashSet<Guid> { NiiId }
        );
        var byProof = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            BankSumProof.Of(evidence),
            new HashSet<Guid> { NiiId }
        );
        byDict.Facts.Single().Value.Should().Be(34_291_000m);
        byProof.Facts.Single().Value.Should().Be(34_291_000m);
        NormalizedNetInterestIncome.IsDerived(byDict.Facts.Single()).Should().BeTrue();
        NormalizedNetInterestIncome.IsDerived(byProof.Facts.Single()).Should().BeTrue();
    }

    [Fact]
    public void Read_FormFilter_KeepsProvableTenQWhenTenKDirectMatchesAndViceVersa()
    {
        // Reproduces Blocking Finding 1: a 10-K direct figure must not drop a provable 10-Q gross
        // column under a 10-Q filter (and vice versa).
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-12-000010",
                DocumentType.TenQ,
                "2012-05-10",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 39_140),
                (InterestExpenseTag, 5_819),
                (AfterProvisionTag, 24_049),
                (ProvisionLoanTag, 9_272)
            )
        );
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-13-000001",
                DocumentType.TenK,
                "2013-02-25",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 33_321)
            )
        );

        var tenQ = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId },
            formFilter: DocumentType.TenQ
        );
        var pickedTenQ = FlowFactRows.Pick(
            tenQ.Facts,
            new Dictionary<Guid, int> { [NiiId] = 0 },
            asOriginallyReported: false,
            formFilter: DocumentType.TenQ,
            yearsFromReports: false
        );
        pickedTenQ.Should().ContainSingle();
        pickedTenQ[0].Value.Should().Be(33_321_000m);
        pickedTenQ[0].Form.Should().Be(DocumentType.TenQ);
        NormalizedNetInterestIncome.IsDerived(pickedTenQ[0]).Should().BeTrue();
    }

    [Fact]
    public void Read_EarlierProvableGrossFollowedByLaterDirect_PreservesOriginalDateAndLatestDirect()
    {
        // Reproduces Blocking Finding 2: a later matching direct filing must not erase an earlier
        // independently provable calculation before original/latest selection.
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-11-000001",
                DocumentType.TenK,
                "2011-11-18",
                "2010-10-01",
                "2011-09-30",
                2011,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 644_635),
                (InterestExpenseTag, 227_696),
                (AfterProvisionTag, 323_835),
                (ProvisionLoanTag, 93_104)
            )
        );
        evidence.AddRange(
            Column(
                IssuerB,
                "0000000002-13-000001",
                DocumentType.TenK,
                "2013-11-26",
                "2010-10-01",
                "2011-09-30",
                2011,
                SecFiscalPeriod.FullYear,
                null,
                (NetInterestTag, 416_939)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        var priority = new Dictionary<Guid, int> { [NiiId] = 0 };

        var original = FlowFactRows.Pick(
            reading.Facts,
            priority,
            asOriginallyReported: true,
            formFilter: null,
            yearsFromReports: false
        );
        original.Should().ContainSingle();
        original[0].Value.Should().Be(416_939_000m);
        original[0].FiledDate.Should().Be(new DateOnly(2011, 11, 18));
        NormalizedNetInterestIncome.IsDerived(original[0]).Should().BeTrue();

        var latest = FlowFactRows.Pick(
            reading.Facts,
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        latest.Should().ContainSingle();
        latest[0].Value.Should().Be(416_939_000m);
        latest[0].FiledDate.Should().Be(new DateOnly(2013, 11, 26));
        NormalizedNetInterestIncome.IsDerived(latest[0]).Should().BeFalse();

        // Genuine correction control: earlier provable gross (103,715k) superseded by later
        // direct (103,714k) preserves original calculated 103,715k and latest direct 103,714k.
        var restated = new List<(string Tag, FinancialFact Fact)>();
        restated.AddRange(
            Column(
                IssuerB,
                "0000000002-12-000010",
                DocumentType.TenQ,
                "2012-02-07",
                "2011-10-01",
                "2011-12-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 150_000),
                (InterestExpenseTag, 46_285),
                (AfterProvisionTag, 90_000),
                (ProvisionLoanTag, 13_715)
            )
        );
        restated.AddRange(
            Column(
                IssuerB,
                "0000000002-12-000001",
                DocumentType.TenK,
                "2012-11-21",
                "2011-10-01",
                "2011-12-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 103_714)
            )
        );
        var restatedReading = NormalizedNetInterestIncome.Read(
            NiiFacts(restated),
            restated,
            new HashSet<Guid> { NiiId }
        );
        var restatedOriginal = FlowFactRows.Pick(
            restatedReading.Facts,
            priority,
            asOriginallyReported: true,
            formFilter: null,
            yearsFromReports: false
        );
        restatedOriginal.Should().ContainSingle();
        restatedOriginal[0].Value.Should().Be(103_715_000m);
        restatedOriginal[0].FiledDate.Should().Be(new DateOnly(2012, 2, 7));
        NormalizedNetInterestIncome.IsDerived(restatedOriginal[0]).Should().BeTrue();
        var restatedLatest = FlowFactRows.Pick(
            restatedReading.Facts,
            priority,
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        restatedLatest.Should().ContainSingle();
        restatedLatest[0].Value.Should().Be(103_714_000m);
        restatedLatest[0].FiledDate.Should().Be(new DateOnly(2012, 11, 21));
        NormalizedNetInterestIncome.IsDerived(restatedLatest[0]).Should().BeFalse();
    }

    [Fact]
    public void Read_DropForDirectTiedWithConflictingDirectAtSameAuthority_WithholdsPeriod()
    {
        // Reproduces Blocking Finding 3: earlier direct 80 plus two equally authoritative later
        // filings (one reconciling to 80, one direct 79) must withhold rather than publish 79.
        var evidence = new List<(string Tag, FinancialFact Fact)>();
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-12-000010",
                DocumentType.TenQ,
                "2012-05-10",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 80)
            )
        );
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 100),
                (InterestExpenseTag, 20),
                (AfterProvisionTag, 70),
                (ProvisionLoanTag, 10)
            )
        );
        evidence.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000002",
                DocumentType.TenK,
                "2014-02-21",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 79)
            )
        );

        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        reading.Facts.Should().BeEmpty();
        reading.WithheldPeriods.Should().ContainSingle();

        // Intervening direct 79 between earlier direct 80 and later provable 80 must not publish 79.
        var intervening = new List<(string Tag, FinancialFact Fact)>();
        intervening.AddRange(
            Column(
                IssuerA,
                "0000000001-12-000010",
                DocumentType.TenQ,
                "2012-05-10",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 80)
            )
        );
        intervening.AddRange(
            Column(
                IssuerA,
                "0000000001-13-000001",
                DocumentType.TenK,
                "2013-02-25",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 79)
            )
        );
        intervening.AddRange(
            Column(
                IssuerA,
                "0000000001-14-000001",
                DocumentType.TenK,
                "2014-02-21",
                "2012-01-01",
                "2012-03-31",
                2012,
                SecFiscalPeriod.Q1,
                null,
                (NetInterestTag, 100),
                (InterestExpenseTag, 20),
                (AfterProvisionTag, 70),
                (ProvisionLoanTag, 10)
            )
        );
        var interveningReading = NormalizedNetInterestIncome.Read(
            NiiFacts(intervening),
            intervening,
            new HashSet<Guid> { NiiId }
        );
        var latest = FlowFactRows.Pick(
            interveningReading.Facts,
            new Dictionary<Guid, int> { [NiiId] = 0 },
            asOriginallyReported: false,
            formFilter: null,
            yearsFromReports: false
        );
        latest.Should().ContainSingle();
        latest[0].Value.Should().Be(80_000m);
        latest[0].FiledDate.Should().Be(new DateOnly(2014, 2, 21));
        NormalizedNetInterestIncome.IsDerived(latest[0]).Should().BeTrue();
    }

    [Fact]
    public void FilterDerived_WithheldNetInterestPeriod_PreservesOtherConceptsDerivedRows()
    {
        // Reproduces Blocking Finding 4: withholding a net-interest period must not strip derived
        // quarters of unrelated concepts (revenue, net income) from a mixed statement.
        var evidence = Column(
            IssuerA,
            "0000000001-12-000001",
            DocumentType.TenQ,
            "2012-08-02",
            "2012-04-01",
            "2012-06-30",
            2012,
            SecFiscalPeriod.Q2,
            null,
            (NetInterestTag, 39_370),
            (InterestExpenseTag, 5_551),
            (AfterProvisionTag, 26_796),
            (ProvisionLoanTag, 7_023),
            (ProvisionOtherTag, 7_500)
        );
        var reading = NormalizedNetInterestIncome.Read(
            NiiFacts(evidence),
            evidence,
            new HashSet<Guid> { NiiId }
        );
        reading.WithheldPeriods.Should().ContainSingle();

        var derivedNii = new FinancialFact
        {
            EquityIssuerId = IssuerA,
            FinancialConceptId = NiiId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2012, 4, 1),
            PeriodEnd = new DateOnly(2012, 6, 30),
            FiscalYear = 2012,
            FiscalPeriod = SecFiscalPeriod.Q2,
            Value = 33_819_000m,
            WorkedOutFrom = [evidence[0].Fact],
        };
        var derivedRevenue = new FinancialFact
        {
            EquityIssuerId = IssuerA,
            FinancialConceptId = NoninterestId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2012, 4, 1),
            PeriodEnd = new DateOnly(2012, 6, 30),
            FiscalYear = 2012,
            FiscalPeriod = SecFiscalPeriod.Q2,
            Value = 46_350_000m,
            WorkedOutFrom = [evidence[0].Fact],
        };

        var derivedQ4FromWithheldQ2 = new FinancialFact
        {
            EquityIssuerId = IssuerA,
            FinancialConceptId = NiiId,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2012, 10, 1),
            PeriodEnd = new DateOnly(2012, 12, 31),
            FiscalYear = 2012,
            FiscalPeriod = SecFiscalPeriod.Q4,
            Value = 34_000_000m,
            WorkedOutFrom = [derivedNii],
        };

        var filtered = reading.FilterDerived([derivedNii, derivedQ4FromWithheldQ2, derivedRevenue]);
        filtered.Should().ContainSingle().Which.Should().BeSameAs(derivedRevenue);
    }
}
