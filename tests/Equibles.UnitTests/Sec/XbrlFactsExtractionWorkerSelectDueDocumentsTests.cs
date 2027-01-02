using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The targeted replay re-reads only the documents a Company Facts gap or a cover statement can
/// still affect: 10-Q/10-K filings filed since the replay window opened or newer than their
/// issuer's Company Facts watermark. Everything else stamped at the floor stays put instead of
/// re-draining the corpus.
/// </summary>
public class XbrlFactsExtractionWorkerSelectDueDocumentsTests
{
    private static readonly Guid IssuerId = Guid.NewGuid();

    // Every European inline report is read again once: nothing stored tells which of them hold a number whose text did
    // not fit its format. One without a recorded type is read as an inline one. A JSON report goes by the list.
    [Theory]
    [InlineData("EsefAnnualReport", XbrlType.InlineIxbrl, false, true)]
    [InlineData("EsefReport", XbrlType.InlineIxbrl, false, true)]
    [InlineData("EsefAnnualReport", null, false, true)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, false, false)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, true, true)]
    [InlineData("EsefAnnualReport", XbrlType.InlineIxbrl, true, true)]
    [InlineData("TenK", XbrlType.InlineIxbrl, false, false)]
    [InlineData("TwentyF", XbrlType.InlineIxbrl, false, false)]
    public void SelectDueDocuments_PerShareScaleReplay_ReadsEuropeanReportsOnce(
        string form,
        XbrlType? type,
        bool picked,
        bool due
    )
    {
        var report = Filing(
            XbrlFactExtractionService.PerShareScaleReplayVersion - 1,
            form,
            "2022-03-31"
        );
        report.XbrlType = type;

        Due(report, picked).Should().Be(due);
        // Read at that version, a report is due again only when another one states a hundredth of its figure.
        report.XbrlFactsVersion = XbrlFactExtractionService.PerShareScaleReplayVersion;
        Due(report, picked).Should().Be(picked);
        report.XbrlFactsVersion = 24;
        Due(report, picked).Should().BeFalse();
    }

    // Above it, a refused report would be read at every sweep and never reach the version that settles it.
    [Fact]
    public void EsefRefusalReplayVersion_IsNeverAheadOfTheCurrentVersion() =>
        XbrlFactExtractionService
            .EsefRefusalReplayVersion.Should()
            .BeLessThanOrEqualTo(XbrlFactExtractionService.CurrentVersion);

    // A report an earlier version gave up on is tried again, and leaves the queue at this version's own limit.
    [Theory]
    [InlineData(XbrlFactExtractionService.PerShareScaleReplayVersion - 1, true)]
    [InlineData(XbrlFactExtractionService.EsefRefusalReplayVersion - 1, true)]
    [InlineData(XbrlFactExtractionService.EsefRefusalReplayVersion, false)]
    public void SelectDueDocuments_EuropeanReportThatKeepsFailing_StopsAtItsOwnLimit(
        int attemptVersion,
        bool due
    )
    {
        var report = Filing(
            XbrlFactExtractionService.PerShareScaleReplayVersion - 1,
            "EsefAnnualReport",
            "2022-03-31"
        );
        report.XbrlType = XbrlType.InlineIxbrl;
        report.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        report.XbrlFactsAttemptVersion = attemptVersion;

        Due(report, picked: false).Should().Be(due);
    }

    [Theory]
    [InlineData(XbrlType.InlineIxbrl, 23, true, true)]
    [InlineData(
        XbrlType.InlineIxbrl,
        XbrlFactExtractionService.EsefRefusalReplayVersion,
        true,
        false
    )]
    [InlineData(XbrlType.JsonXbrl, 23, true, false)]
    public void SelectDueDocuments_MinorUnitReplay_OnlyTheListedInlineReportGetsFreshAttempts(
        XbrlType type,
        int attemptVersion,
        bool picked,
        bool due
    )
    {
        var report = Filing(23, "EsefAnnualReport", "2026-09-30");
        report.XbrlType = type;
        report.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        report.XbrlFactsAttemptVersion = attemptVersion;

        Due(report, picked).Should().Be(due);
    }

    // Every representation joins the currency replay, one an earlier version gave up on included.
    [Theory]
    [InlineData(XbrlType.InlineIxbrl)]
    [InlineData(XbrlType.JsonXbrl)]
    public void SelectDueDocuments_PerShareCurrencyReplay_ReadsTheListedReportsOnce(XbrlType type)
    {
        var report = Filing(
            XbrlFactExtractionService.PerShareCurrencyVersion - 1,
            "EsefAnnualReport",
            "2022-03-31"
        );
        report.XbrlType = type;
        report.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        report.XbrlFactsAttemptVersion = report.XbrlFactsVersion;

        Due(report, picked: false).Should().BeFalse();
        Due(report, picked: false, currency: true).Should().BeTrue();
        report.XbrlFactsAttemptVersion = XbrlFactExtractionService.PerShareCurrencyVersion;
        Due(report, picked: false, currency: true).Should().BeFalse();
        report.XbrlFactsAttempts = 0;
        report.XbrlFactsVersion = XbrlFactExtractionService.PerShareCurrencyVersion;
        Due(report, picked: false, currency: true).Should().BeFalse();
    }

    // Neither replay hides the other: what the refusal rules read or parked is due here by the list alone, and a report
    // on the list keeps its place in the refusal replay.
    [Theory]
    [InlineData(26, 0, 26, true, true)]
    [InlineData(26, 0, 26, false, false)]
    [InlineData(23, Document.MaxXbrlFactsAttempts, 26, true, true)]
    [InlineData(23, Document.MaxXbrlFactsAttempts, 26, false, false)]
    [InlineData(23, Document.MaxXbrlFactsAttempts, 25, false, true)]
    [InlineData(23, 1, 27, false, true)]
    [InlineData(27, 0, 27, true, false)]
    public void SelectDueDocuments_RefusalAndPerShareCurrencyReplays_EachKeepsItsOwnReports(
        int version,
        int attempts,
        int attemptVersion,
        bool listed,
        bool due
    )
    {
        var report = Filing(version, "EsefAnnualReport", "2022-03-31");
        report.XbrlType = XbrlType.InlineIxbrl;
        report.XbrlFactsAttempts = attempts;
        report.XbrlFactsAttemptVersion = attemptVersion;

        Due(report, picked: false, currency: listed).Should().Be(due);
    }

    private static bool Due(Document report, bool picked, bool currency = false) =>
        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { report }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                Array.Empty<FinancialFact>().AsQueryable(),
                picked ? [report.Id] : [],
                perShareCurrencyReplay: currency ? [report.Id] : []
            )
            .Any();

    [Theory]
    [InlineData(0, "EightK", "2020-01-01", true)]
    // A filing a combined copy's withdrawal sent back rejoins whatever its form or date.
    [InlineData(XbrlFactExtractionService.CoverRestatementVersion, "EightK", "2020-01-01", true)]
    [InlineData(XbrlFactExtractionService.CoverRestatementVersion, "TenQ", "2020-01-01", true)]
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "TenQ", "2026-07-29", true)]
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "TenKa", "2026-02-24", true)]
    // An older 10-Q Company Facts already read is outside the targeted 10-Q/10-K set, but every
    // periodic report below the precision replay version is due through that replay.
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "TenQ", "2025-10-29", true)]
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "TenK", "2025-12-01", true)]
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "EightK", "2026-07-29", false)]
    [InlineData(XbrlFactExtractionService.TargetedReplayFloor, "Def14A", "2026-07-29", false)]
    // A recent quarterly read by the previous version rejoins, so its cover statement is recorded.
    [InlineData(XbrlFactExtractionService.PeriodicReplayVersion - 1, "TenQ", "2026-07-29", true)]
    [InlineData(XbrlFactExtractionService.PeriodicReplayVersion - 1, "EightK", "2026-07-29", false)]
    // A later targeted bump leaves the periodic set read at its replay version alone.
    [InlineData(XbrlFactExtractionService.PrecisionReplayVersion, "TenQ", "2026-07-29", false)]
    [InlineData(XbrlFactExtractionService.CurrentVersion, "TenQ", "2026-07-29", false)]
    public void SelectDueDocuments_PicksOnlyTheTargetedReplay(
        int version,
        string form,
        string filed,
        bool due
    )
    {
        // Company Facts has read everything filed up to 2025-11-15 for this issuer.
        var checkpoints = new[]
        {
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = IssuerId,
                LastFiledDateSeen = new DateOnly(2025, 11, 15),
            },
        };

        var document = Filing(version, form, filed);

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                checkpoints.AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                // Its cover count is stored, so the cover-count replay has no reason to pick it.
                new[] { CoverCount(document) }.AsQueryable()
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    [Fact]
    public void SelectDueDocuments_IssuerWithoutCompanyFactsCheckpoint_ReplaysOlderPeriodicFilings()
    {
        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[]
                {
                    Filing(XbrlFactExtractionService.TargetedReplayFloor, "TenQ", "2024-05-01"),
                }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .ContainSingle();
    }

    // Every standalone instance parsed to zero facts before the current version, whatever its form
    // or age; an inline filing of the same form and date was read correctly and stays put.
    [Theory]
    [InlineData(XbrlType.StandaloneXbrl, XbrlFactExtractionService.PeriodicReplayVersion - 1, true)]
    [InlineData(XbrlType.StandaloneXbrl, XbrlFactExtractionService.PeriodicReplayVersion, false)]
    [InlineData(XbrlType.InlineIxbrl, XbrlFactExtractionService.PeriodicReplayVersion - 1, false)]
    public void SelectDueDocuments_StandaloneInstanceBelowTheCurrentVersion_IsReplayed(
        XbrlType type,
        int version,
        bool due
    )
    {
        // A form outside the precision replay, so only the standalone arm can pick it.
        var document = Filing(version, "EightK", "2020-04-28");
        document.XbrlType = type;
        var checkpoints = new[]
        {
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = IssuerId,
                LastFiledDateSeen = new DateOnly(2025, 11, 15),
            },
        };

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                checkpoints.AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // An xBRL-JSON report read before the filer's own concepts were kept is read again, whatever its form or age;
    // an inline report of the same version kept them already and stays put.
    [Theory]
    [InlineData(XbrlType.JsonXbrl, XbrlFactExtractionService.JsonReplayVersion - 1, true)]
    [InlineData(XbrlType.JsonXbrl, XbrlFactExtractionService.JsonReplayVersion, false)]
    [InlineData(XbrlType.InlineIxbrl, XbrlFactExtractionService.JsonReplayVersion - 1, false)]
    public void SelectDueDocuments_JsonReportBelowTheReplayVersion_IsReplayed(
        XbrlType type,
        int version,
        bool due
    )
    {
        // A form outside the precision replay, so only the xBRL-JSON arm can pick it.
        var document = Filing(version, "Def14A", "2025-04-15");
        document.XbrlType = type;
        var checkpoints = new[]
        {
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = IssuerId,
                LastFiledDateSeen = new DateOnly(2025, 11, 15),
            },
        };

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                checkpoints.AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // A combined filing stored under each co-registrant re-reads its cover rows' attribution,
    // whatever its form or age; a filing only one issuer stores stays put.
    [Theory]
    [InlineData(XbrlFactExtractionService.CoRegistrantReplayVersion - 1, true, true)]
    [InlineData(XbrlFactExtractionService.CoRegistrantReplayVersion - 1, false, false)]
    [InlineData(XbrlFactExtractionService.CoRegistrantReplayVersion, true, false)]
    public void SelectDueDocuments_CoRegistrantCopy_IsReplayed(
        int version,
        bool storedByAnotherIssuer,
        bool due
    )
    {
        var copy = Filing(version, "EightK", "2019-03-01");
        copy.AccessionNumber = "0001193125-19-000001";
        var documents = new List<Document> { copy };
        if (storedByAnotherIssuer)
        {
            var filerCopy = Filing(
                XbrlFactExtractionService.CurrentVersion,
                "EightK",
                "2019-03-01"
            );
            filerCopy.EquityIssuerId = Guid.NewGuid();
            filerCopy.AccessionNumber = copy.AccessionNumber;
            documents.Add(filerCopy);
        }

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                documents.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Where(document => document.EquityIssuerId == IssuerId)
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    [Fact]
    public void SelectDueDocuments_ExhaustedAttempts_AreNotReplayed()
    {
        var document = Filing(XbrlFactExtractionService.TargetedReplayFloor, "TenQ", "2026-07-29");
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        document.XbrlFactsAttemptVersion = XbrlFactExtractionService.CurrentVersion;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .BeEmpty();
    }

    // Every periodic report several issuers store re-reads once so each keeps its own figures, also one an earlier
    // version gave up on; a filing stored once, a current report or a copy read at that version stays put.
    [Theory]
    [InlineData(XbrlFactExtractionService.RegistrantReplayVersion - 1, "TenQ", true, 0, true)]
    [InlineData(
        XbrlFactExtractionService.RegistrantReplayVersion - 1,
        "TenKa",
        true,
        Document.MaxXbrlFactsAttempts,
        true
    )]
    [InlineData(XbrlFactExtractionService.RegistrantReplayVersion - 1, "TenQ", false, 0, false)]
    [InlineData(XbrlFactExtractionService.RegistrantReplayVersion - 1, "EightK", true, 0, false)]
    [InlineData(XbrlFactExtractionService.RegistrantReplayVersion, "TenQ", true, 0, false)]
    public void SelectDueDocuments_SharedPeriodicReport_IsReplayedForItsRegistrants(
        int version,
        string form,
        bool storedByAnotherIssuer,
        int attempts,
        bool due
    )
    {
        var copy = Filing(version, form, "2021-03-01");
        copy.AccessionNumber = "0000827052-21-000015";
        copy.XbrlFactsAttempts = attempts;
        var other = Filing(XbrlFactExtractionService.CurrentVersion, form, "2021-03-01");
        other.EquityIssuerId = Guid.NewGuid();
        other.AccessionNumber = storedByAnotherIssuer ? copy.AccessionNumber : "another";

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { copy, other }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    [Fact]
    public void SelectDueDocuments_AfterPolishReplay_ReopensOnlyTheSharedFilingOnce()
    {
        var copy = Filing(24, "TenK", "2021-03-01");
        copy.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        copy.XbrlFactsAttemptVersion = 24;
        var other = Filing(XbrlFactExtractionService.CurrentVersion, "TenK", "2021-03-01");
        other.EquityIssuerId = Guid.NewGuid();
        var european = Filing(24, "EsefAnnualReport", "2026-09-30");
        european.XbrlType = XbrlType.InlineIxbrl;
        european.AccessionNumber = "european";

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { copy, other, european }.AsQueryable(),
            Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts,
            [european.Id]
        );

        due.Should().Equal(copy);
        XbrlFactExtractionService
            .BeginAttempt(copy, null, Entitlement(due, copy))
            .Should()
            .BeTrue();
        copy.XbrlFactsAttempts.Should().Be(0);
        copy.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        due.Should().BeEmpty();
    }

    // The versions in between replay European reports alone, so tries a shared filing spent at one of them do not count.
    [Theory]
    [InlineData(XbrlFactExtractionService.JsonPerShareReplayVersion)]
    [InlineData(XbrlFactExtractionService.EsefRefusalReplayVersion)]
    [InlineData(XbrlFactExtractionService.PerShareCurrencyVersion)]
    public void SelectDueDocuments_AfterEuropeanReplays_ReopensOnlyTheSharedCopyExhaustedBefore(
        int exhaustedAt
    )
    {
        var copy = Filing(25, "TenQ", "2026-10-27");
        copy.AccessionNumber = "0000811156-26-000032";
        copy.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        copy.XbrlFactsAttemptVersion = exhaustedAt;
        var stopped = Filing(25, "TenQ", "2026-10-27");
        stopped.AccessionNumber = copy.AccessionNumber;
        stopped.EquityIssuerId = Guid.NewGuid();
        stopped.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        stopped.XbrlFactsAttemptVersion = XbrlFactExtractionService.RegistrantReplayVersion;
        var unshared = Filing(25, "TenK", "2026-03-01");
        var json = Filing(24, "EsefAnnualReport", "2026-03-31");
        json.AccessionNumber = "european";
        json.XbrlType = XbrlType.JsonXbrl;

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { copy, stopped, unshared, json }.AsQueryable(),
            Checkpoints(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts,
            jsonPerShareReplay: new[] { json.Id }.AsQueryable()
        );

        due.Should().Equal(copy, json);
        XbrlFactExtractionService
            .BeginAttempt(copy, null, Entitlement(due, copy))
            .Should()
            .BeTrue();
        copy.XbrlFactsAttempts.Should().Be(0);
        copy.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        due.Should().Equal(json);
    }

    // The European replays and the shared-filing one side by side: no report is owed both the currency replay and the
    // shared-filing one, and a report two European replays name, or a list names twice, is still selected once.
    [Fact]
    public void SelectDueDocuments_EuropeanAndSharedFilingReplaysTogether_SelectEachReportOnce()
    {
        Document Report(int version, string accession, int attempts, int attemptVersion)
        {
            var report = Filing(version, "EsefAnnualReport", "2026-03-31");
            report.XbrlType = XbrlType.InlineIxbrl;
            report.AccessionNumber = accession;
            report.XbrlFactsAttempts = attempts;
            report.XbrlFactsAttemptVersion = attemptVersion;
            return report;
        }
        var shared = Filing(27, "TenQ", "2026-10-27");
        shared.AccessionNumber = "shared";
        shared.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        shared.XbrlFactsAttemptVersion = 27;
        var other = Filing(XbrlFactExtractionService.CurrentVersion, "TenQ", "2026-10-27");
        other.AccessionNumber = shared.AccessionNumber;
        other.EquityIssuerId = Guid.NewGuid();
        var unshared = Filing(27, "TenQ", "2026-10-27");
        var currency = Report(26, "currency", 0, 26);
        var both = Report(23, "both", Document.MaxXbrlFactsAttempts, 25);
        var unlisted = Report(26, "unlisted", 0, 26);
        var read = Report(XbrlFactExtractionService.CurrentVersion, "read", 0, 28);
        Guid[] listed = [currency.Id, both.Id, currency.Id, both.Id, read.Id];

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { shared, other, unshared, currency, both, unlisted, read }.AsQueryable(),
            Checkpoints(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts,
            perShareScaleReplay: listed,
            perShareCurrencyReplay: listed
        );

        due.Should().Equal(shared, currency, both);
        foreach (var document in due.ToList())
        {
            XbrlFactExtractionService
                .BeginAttempt(document, null, Entitlement(due, document))
                .Should()
                .BeTrue();
            document.XbrlFactsAttempts.Should().Be(0);
            document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
        }
        due.Should().BeEmpty();
    }

    // Recent inline Form 8-K / 8-K/A filings replay once for cover-page rename extraction; older
    // 8-Ks and other forms stay out of the bounded window.
    [Theory]
    [InlineData(XbrlFactExtractionService.CoverNameReplayVersion - 1, "EightK", "2026-12-11", true)]
    [InlineData(
        XbrlFactExtractionService.CoverNameReplayVersion - 1,
        "EightKa",
        "2026-09-01",
        true
    )]
    [InlineData(XbrlFactExtractionService.CoverNameReplayVersion, "EightK", "2026-12-11", false)]
    [InlineData(
        XbrlFactExtractionService.CoverNameReplayVersion - 1,
        "EightK",
        "2026-08-31",
        false
    )]
    [InlineData(
        XbrlFactExtractionService.CoverNameReplayVersion - 1,
        "Def14A",
        "2026-12-11",
        false
    )]
    public void SelectDueDocuments_RecentInline8KBelowCoverNameReplayVersion_IsReplayed(
        int version,
        string form,
        string filed,
        bool due
    )
    {
        var document = Filing(version, form, filed);
        document.XbrlType = XbrlType.InlineIxbrl;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // Every captured periodic financial report, whatever its XBRL representation or age, re-reads
    // once so its stored facts take the reported precision; a report read at that version stays put.
    [Theory]
    [InlineData("TenK", XbrlType.InlineIxbrl)]
    [InlineData("TenKa", XbrlType.StandaloneXbrl)]
    [InlineData("TenQ", XbrlType.InlineIxbrl)]
    [InlineData("TenQa", XbrlType.InlineIxbrl)]
    [InlineData("TwentyF", XbrlType.InlineIxbrl)]
    [InlineData("TwentyFa", XbrlType.StandaloneXbrl)]
    [InlineData("FortyF", XbrlType.InlineIxbrl)]
    [InlineData("FortyFa", XbrlType.InlineIxbrl)]
    [InlineData("SixK", XbrlType.InlineIxbrl)]
    [InlineData("SixKa", XbrlType.InlineIxbrl)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl)]
    [InlineData("EsefReport", XbrlType.JsonXbrl)]
    public void SelectDueDocuments_PeriodicReportBelowThePrecisionReplayVersion_IsReplayed(
        string form,
        XbrlType type
    )
    {
        var stale = Filing(
            XbrlFactExtractionService.PrecisionReplayVersion - 1,
            form,
            "2019-03-01"
        );
        stale.XbrlType = type;
        var read = Filing(XbrlFactExtractionService.PrecisionReplayVersion, form, "2019-03-01");
        read.XbrlType = type;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { stale, read }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .Equal(stale);
    }

    [Theory]
    [InlineData("EightK", 0)]
    [InlineData("EightKa", 0)]
    public void SelectDueDocuments_EightK_IsNotPrecisionReplayed(string form, int attempts)
    {
        var document = Filing(
            XbrlFactExtractionService.PrecisionReplayVersion - 1,
            form,
            "2019-03-01"
        );
        document.XbrlType = XbrlType.InlineIxbrl;
        document.XbrlFactsAttempts = attempts;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .BeEmpty();
    }

    // A report whose calendar evidence is still missing for one old period stops at the retry limit
    // with the rest of its facts saved, so an earlier reading's limit cannot hold for a new one.
    [Theory]
    [InlineData("TenK", XbrlFactExtractionService.PrecisionReplayVersion - 1)]
    [InlineData("TenQ", 0)]
    [InlineData("TwentyF", 8)]
    [InlineData("EsefAnnualReport", 0)]
    public void SelectDueDocuments_PeriodicReportAnEarlierVersionGaveUpOn_IsReplayed(
        string form,
        int version
    )
    {
        var document = Filing(version, form, "2019-03-01");
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .Equal(document);
    }

    [Theory]
    [InlineData(XbrlType.JsonXbrl, 24, 25)]
    [InlineData(XbrlType.InlineIxbrl, 23, 24)]
    public void BeginAttempt_CalendarChangedDuringReplay_RestartsTheReadWithFreshAttempts(
        XbrlType type,
        int version,
        int attemptVersion
    )
    {
        var report = Filing(version, "EsefAnnualReport", "2026-03-31");
        report.XbrlType = type;
        report.XbrlFactsAttemptVersion = attemptVersion;
        report.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        report.XbrlCalendarEvidenceFingerprint = "before";

        // The calendar settles it, whatever a replay owes the report.
        XbrlFactExtractionService
            .BeginAttempt(report, "after", AttemptEntitlement.Unknown)
            .Should()
            .BeTrue();

        report.XbrlFactsVersion.Should().Be(0);
        report.XbrlFactsAttempts.Should().Be(0);
        report.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        report.XbrlCalendarEvidenceFingerprint.Should().Be("after");
    }

    // A version that owes a European report nothing leaves it the tries it has: only the refusal replay, for an inline
    // report without any, and the currency replay, for a report on its list, give new ones after version 25.
    [Theory]
    [InlineData(XbrlType.JsonXbrl, 24, 3, 25, false, 3)]
    [InlineData(XbrlType.JsonXbrl, 24, 3, 27, false, 3)]
    [InlineData(XbrlType.JsonXbrl, 24, Document.MaxXbrlFactsAttempts, 25, false, 5)]
    [InlineData(XbrlType.JsonXbrl, 24, Document.MaxXbrlFactsAttempts, 25, true, 0)]
    [InlineData(XbrlType.JsonXbrl, 24, 3, 26, true, 0)]
    [InlineData(XbrlType.JsonXbrl, 24, 3, 27, true, 3)]
    [InlineData(XbrlType.InlineIxbrl, 23, 3, 24, false, 3)]
    [InlineData(XbrlType.InlineIxbrl, 23, 3, 26, false, 3)]
    [InlineData(XbrlType.InlineIxbrl, 26, 3, 26, false, 3)]
    [InlineData(XbrlType.InlineIxbrl, 26, 3, 26, true, 0)]
    [InlineData(XbrlType.InlineIxbrl, 23, Document.MaxXbrlFactsAttempts, 25, false, 0)]
    [InlineData(XbrlType.InlineIxbrl, 23, Document.MaxXbrlFactsAttempts, 26, false, 5)]
    [InlineData(XbrlType.InlineIxbrl, 23, Document.MaxXbrlFactsAttempts, 26, true, 0)]
    [InlineData(XbrlType.InlineIxbrl, 23, Document.MaxXbrlFactsAttempts, 27, true, 5)]
    [InlineData(null, 23, 3, 26, false, 3)]
    [InlineData(null, 23, Document.MaxXbrlFactsAttempts, 25, false, 0)]
    public void BeginAttempt_EuropeanReport_OnlyAReplayThatReachesItGivesNewTries(
        XbrlType? type,
        int version,
        int attempts,
        int attemptVersion,
        bool currencyDue,
        int expected
    )
    {
        var report = Filing(version, "EsefAnnualReport", "2026-03-31");
        report.XbrlType = type;
        report.XbrlFactsAttempts = attempts;
        report.XbrlFactsAttemptVersion = attemptVersion;

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { report }.AsQueryable(),
            Checkpoints(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts,
            perShareCurrencyReplay: currencyDue ? [report.Id] : []
        );

        var begins = XbrlFactExtractionService.BeginAttempt(report, null, Entitlement(due, report));

        // Without any left the report is not read, and keeps the stamp a later replay goes by.
        begins.Should().Be(expected < Document.MaxXbrlFactsAttempts);
        report.XbrlFactsAttempts.Should().Be(expected);
        report
            .XbrlFactsAttemptVersion.Should()
            .Be(begins ? XbrlFactExtractionService.CurrentVersion : attemptVersion);
        report.XbrlFactsVersion.Should().Be(version);
    }

    // Without the currency list only a European report with some tries spent before that replay waits, unless another
    // replay owes it new ones. Each other row is a report whose tries are renewed, untouched or gone whatever the list
    // says, or that the list never names. No checkpoint is no new calendar.
    [Theory]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 24, 4, 25, "known", true)]
    [InlineData("EsefReport", XbrlType.JsonXbrl, 24, 1, 26, "known", true)]
    [InlineData("EsefAnnualReport", XbrlType.InlineIxbrl, 23, 4, 24, "known", true)]
    [InlineData("EsefAnnualReport", null, 23, 4, 26, "known", true)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 24, 4, 25, null, true)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 24, 4, 25, "changed", false)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 23, 4, 24, "known", false)]
    [InlineData("EsefAnnualReport", XbrlType.InlineIxbrl, 22, 4, 23, "known", false)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 24, 0, 25, "known", false)]
    [InlineData("EsefAnnualReport", XbrlType.InlineIxbrl, 23, 5, 25, "known", false)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 24, 4, 27, "known", false)]
    [InlineData("EsefAnnualReport", XbrlType.JsonXbrl, 27, 4, 26, "known", false)]
    [InlineData("TenK", XbrlType.InlineIxbrl, 24, 4, 25, "known", false)]
    [InlineData("TwentyF", XbrlType.InlineIxbrl, 18, 4, 25, "known", false)]
    public void WithUnknownAllowance_OnlyAPartlySpentEuropeanReport_Waits(
        string form,
        XbrlType? type,
        int version,
        int attempts,
        int attemptVersion,
        string calendar,
        bool waits
    )
    {
        var document = Filing(version, form, "2026-03-31");
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        document.XbrlType = type;
        document.XbrlFactsAttempts = attempts;
        document.XbrlFactsAttemptVersion = attemptVersion;
        document.XbrlCalendarEvidenceFingerprint = "known";
        var checkpoint = new FinancialFactsSyncStatus
        {
            EquityIssuerId = IssuerId,
            CalendarEvidenceFingerprint = calendar,
        };
        // The stored rows name it for the replays of versions 24 and 25, which reach no report tried since.
        var others = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { document }.AsQueryable(),
            Checkpoints(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts,
            perShareScaleReplay: [document.Id],
            jsonPerShareReplay: new[] { document }
                .Where(d =>
                    d.XbrlType == XbrlType.JsonXbrl
                    && d.XbrlFactsAttemptVersion
                        < XbrlFactExtractionService.JsonPerShareReplayVersion
                )
                .Select(d => d.Id)
                .AsQueryable()
        );
        var owed = Entitlement(others, document);

        var unknown = XbrlFactsExtractionWorker
            .WithUnknownAllowance(
                new[] { document }.AsQueryable(),
                new[] { checkpoint }.AsQueryable()
            )
            .Any();

        (unknown && owed != AttemptEntitlement.Due).Should().Be(waits);
        // What waits is exactly what an unknown answer leaves as it is.
        if (!waits)
            return;
        XbrlFactExtractionService
            .BeginAttempt(document, calendar, AttemptEntitlement.Unknown)
            .Should()
            .BeFalse();
        document.XbrlFactsAttempts.Should().Be(attempts);
        document.XbrlFactsAttemptVersion.Should().Be(attemptVersion);
        document.XbrlCalendarEvidenceFingerprint.Should().Be("known");
    }

    [Fact]
    public void BeginAttempt_GivesAnEarlierVersionsStopOneNewBudget()
    {
        var document = Filing(0, "TenQ", "2019-03-01");
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new[] { document }.AsQueryable(),
            Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
            Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
            NoCoverCounts
        );

        XbrlFactExtractionService
            .BeginAttempt(document, null, Entitlement(due, document))
            .Should()
            .BeTrue();
        document.XbrlFactsAttempts.Should().Be(0);

        // The evidence is still missing, so this version stops at the limit too, for good.
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        due.Should().BeEmpty();
        XbrlFactExtractionService
            .BeginAttempt(document, null, Entitlement(due, document))
            .Should()
            .BeFalse();
        document.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
    }

    // The three answers for a report with four tries spent. Only "due" renews them, once: after the stamp neither an old
    // answer nor an unknown one matters, as no replay gives tries past version 28. An unknown one before it stops the read.
    [Theory]
    [InlineData(25, AttemptEntitlement.Due, true, 0)]
    [InlineData(25, AttemptEntitlement.NotDue, true, 4)]
    [InlineData(25, AttemptEntitlement.Unknown, false, 4)]
    [InlineData(27, AttemptEntitlement.Unknown, false, 4)]
    [InlineData(28, AttemptEntitlement.Due, true, 4)]
    [InlineData(28, AttemptEntitlement.Unknown, true, 4)]
    [InlineData(29, AttemptEntitlement.Due, true, 4)]
    [InlineData(30, AttemptEntitlement.NotDue, true, 4)]
    public void BeginAttempt_PartlySpentReport_FollowsTheAnswerOnce(
        int attemptVersion,
        AttemptEntitlement entitlement,
        bool begins,
        int attempts
    )
    {
        var report = Filing(24, "EsefAnnualReport", "2026-03-31");
        report.XbrlType = XbrlType.JsonXbrl;
        report.XbrlFactsAttempts = 4;
        report.XbrlFactsAttemptVersion = attemptVersion;
        report.XbrlCalendarEvidenceFingerprint = "known";

        XbrlFactExtractionService.BeginAttempt(report, null, entitlement).Should().Be(begins);

        report.XbrlFactsAttempts.Should().Be(attempts);
        report
            .XbrlFactsAttemptVersion.Should()
            .Be(
                begins
                    ? Math.Max(attemptVersion, XbrlFactExtractionService.CurrentVersion)
                    : attemptVersion
            );
        report.XbrlFactsVersion.Should().Be(24);
        report.XbrlCalendarEvidenceFingerprint.Should().Be("known");

        // A second delivery brings the answer of before the first one's stamp.
        report.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        XbrlFactExtractionService.BeginAttempt(report, null, entitlement).Should().BeFalse();
        report.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
    }

    [Fact]
    public void CurrentVersion_CanProveACompleteCommonTitle()
    {
        XbrlFactExtractionService
            .CurrentVersion.Should()
            .BeGreaterThanOrEqualTo(BareCommonTitle.ReadInFullVersion);
    }

    // The filing behind a stored 12(b) row naming a right, or titled just "Common", re-reads once, whatever its form or age; one behind any
    // other title, or stored for another issuer, stays put.
    [Theory]
    [InlineData(
        XbrlFactExtractionService.RightTitleReplayVersion - 1,
        "Rights to Purchase Preferred Stock",
        true,
        true
    )]
    [InlineData(XbrlFactExtractionService.RightTitleReplayVersion - 1, "Common Stock", true, false)]
    [InlineData(
        XbrlFactExtractionService.RightTitleReplayVersion - 1,
        "Rights to Purchase Preferred Stock",
        false,
        false
    )]
    [InlineData(
        XbrlFactExtractionService.RightTitleReplayVersion,
        "Rights to Purchase Preferred Stock",
        true,
        false
    )]
    [InlineData(24, "Common", true, true)]
    [InlineData(24, "COMMON", true, true)]
    [InlineData(24, "Common Units", true, false)]
    [InlineData(24, "Common", false, false)]
    [InlineData(25, "Common", true, true)]
    [InlineData(26, "Common", true, true)]
    [InlineData(27, "Common", true, true)]
    [InlineData(28, "Common", true, true)]
    [InlineData(29, "Common", true, false)]
    public void SelectDueDocuments_FilingBehindAStoredTitleToReadAgain_IsReplayed(
        int version,
        string title,
        bool ofTheSameIssuer,
        bool due
    )
    {
        var document = Filing(version, "EightK", "2019-03-01");
        document.AccessionNumber = "0001193125-19-000001";
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        var registration = new IssuerSecurityRegistration
        {
            EquityIssuerId = ofTheSameIssuer ? IssuerId : Guid.NewGuid(),
            TradingSymbol = "ACME",
            Title = title,
            AccessionNumber = document.AccessionNumber,
        };

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                new[] { registration }.AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // A filing behind a stored 12(b) row whose title stopped at a split boundary, stands as bare
    // "Depositary Shares", or leaves an unclosed parenthesis re-reads once below SplitTitleReplayVersion.
    [Theory]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares, Each Representing a 1/125th Interest in a Share of",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares, Each Representing a 1/125th Interest in a Share Of",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "5.250% Senior Notes due",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "5.250% Senior Notes Due",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares,",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Common Stock, par value $0.01 per",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Common Stock, par value $1.00 per sha",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "2.676% Fixed/Floating Rate",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "depositary share",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "6.75% Senior Notes due 2024 (",
        true,
        true
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Common Stock, par value $1.00 per share",
        true,
        false
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares (each representing 1/1,000th of Series A Preferred Stock)",
        true,
        false
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion - 1,
        "Depositary Shares, Each Representing a 1/125th Interest in a Share of",
        false,
        false
    )]
    [InlineData(
        XbrlFactExtractionService.SplitTitleReplayVersion,
        "Depositary Shares, Each Representing a 1/125th Interest in a Share of",
        true,
        false
    )]
    public void SelectDueDocuments_FilingBehindAStoredSplitTitle_IsReplayed(
        int version,
        string title,
        bool ofTheSameIssuer,
        bool due
    )
    {
        var document = Filing(version, "EightK", "2019-03-01");
        document.AccessionNumber = "0001193125-19-000002";
        var registration = new IssuerSecurityRegistration
        {
            EquityIssuerId = ofTheSameIssuer ? IssuerId : Guid.NewGuid(),
            TradingSymbol = "WTFCN",
            Title = title,
            AccessionNumber = document.AccessionNumber,
        };

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Array.Empty<FinancialFactsSyncStatus>().AsQueryable(),
                new[] { registration }.AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // A recent 10-Q/10-K without a consolidated cover count of its own re-reads once: one with no row, one whose
    // only row is a class's or a co-registrant's, one whose row belongs to another filing or issuer. A stored count,
    // an older filing and any other form stay put.
    [Theory]
    [InlineData("TenQ", "2026-11-05", "none", true)]
    [InlineData("TenQa", "2026-11-05", "none", true)]
    [InlineData("TenK", "2026-11-05", "none", true)]
    [InlineData("TenKa", "2026-11-05", "none", true)]
    [InlineData("TenQ", "2026-11-05", "dimensional", true)]
    [InlineData("TenQ", "2026-11-05", "other-filing", true)]
    [InlineData("TenQ", "2026-11-05", "other-issuer", true)]
    [InlineData("TenQ", "2026-11-05", "balance-sheet", true)]
    [InlineData("TenQ", "2026-11-05", "impossible-date", true)]
    [InlineData("TenQ", "2026-11-05", "stated", false)]
    [InlineData("TenK", "2026-11-05", "missing-period", true)]
    [InlineData("TenQ", "2025-12-31", "none", false)]
    [InlineData("TwentyF", "2026-11-05", "none", false)]
    [InlineData("EightK", "2026-11-05", "none", false)]
    public void SelectDueDocuments_RecentReportWithoutItsCoverCount_IsReplayed(
        string form,
        string filed,
        string stored,
        bool due
    )
    {
        var document = Filing(XbrlFactExtractionService.CoverCountReplayVersion - 1, form, filed);
        var count = CoverCount(document);
        if (stored == "dimensional")
            count.DimensionsKey = new string('a', 64);
        if (stored == "other-filing")
            count.AccessionNumber = "0000831001-26-000045";
        if (stored == "other-issuer")
            count.EquityIssuerId = Guid.NewGuid();
        if (stored == "balance-sheet")
            count.FinancialConcept = new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = "CommonStockSharesOutstanding",
            };
        if (stored == "impossible-date")
            count.PeriodEnd = document.ReportingForDate.AddDays(-240);
        if (stored == "missing-period")
            document.ReportingForDate = DateOnly.MinValue;

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { document }.AsQueryable(),
                Checkpoints(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                stored == "none" ? NoCoverCounts : new[] { count }.AsQueryable()
            )
            .Should()
            .HaveCount(due ? 1 : 0);
    }

    // A filing an earlier version gave up on gets one new budget; one read at the replay version stays put.
    [Fact]
    public void SelectDueDocuments_CoverCountReplay_ReadsAReportOnce()
    {
        var gaveUp = Filing(0, "TenQ", "2026-11-05");
        gaveUp.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        gaveUp.XbrlFactsAttemptVersion = XbrlFactExtractionService.CoverCountReplayVersion - 1;
        var stopped = Filing(0, "TenQ", "2026-11-05");
        stopped.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        stopped.XbrlFactsAttemptVersion = XbrlFactExtractionService.CoverCountReplayVersion;
        var read = Filing(XbrlFactExtractionService.CoverCountReplayVersion, "TenQ", "2026-11-05");

        XbrlFactsExtractionWorker
            .SelectDueDocuments(
                new[] { gaveUp, stopped, read }.AsQueryable(),
                Checkpoints(),
                Array.Empty<IssuerSecurityRegistration>().AsQueryable(),
                NoCoverCounts
            )
            .Should()
            .Equal(gaveUp);
    }

    // What AttemptEntitlementReader answers for a document when its lists are the ones this selection was given.
    private static AttemptEntitlement Entitlement(IQueryable<Document> due, Document document) =>
        AttemptEntitlementReader.OwedAttempts(due).Contains(document)
            ? AttemptEntitlement.Due
            : AttemptEntitlement.NotDue;

    private static readonly IQueryable<FinancialFact> NoCoverCounts = Array
        .Empty<FinancialFact>()
        .AsQueryable();

    // Company Facts has read the issuer past every filing here, so its gap never picks one.
    private static IQueryable<FinancialFactsSyncStatus> Checkpoints() =>
        new[]
        {
            new FinancialFactsSyncStatus
            {
                EquityIssuerId = IssuerId,
                LastFiledDateSeen = new DateOnly(2026, 12, 31),
            },
        }.AsQueryable();

    // The count the filing's own cover page states, dated between its period and its filing.
    private static FinancialFact CoverCount(Document document) =>
        new()
        {
            EquityIssuerId = document.EquityIssuerId,
            FinancialConcept = new FinancialConcept
            {
                Taxonomy = FactTaxonomy.Dei,
                Tag = "EntityCommonStockSharesOutstanding",
            },
            AccessionNumber = document.AccessionNumber,
            DimensionsKey = "",
            PeriodEnd = document.ReportingDate,
            Value = 1_655_204_519m,
        };

    private static Document Filing(int version, string form, string filed) =>
        new()
        {
            EquityIssuerId = IssuerId,
            DocumentType = DocumentType.FromValue(form),
            ReportingDate = DateOnly.Parse(filed),
            ReportingForDate = DateOnly.Parse(filed).AddDays(-36),
            AccessionNumber = "0000831001-26-000056",
            XbrlFactsVersion = version,
        };
}
