using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public partial class PrintedMoneyScaleCheckServiceTests
{
    [Fact]
    public async Task PerShare_OptInOnly_StoresEvidenceWithoutChangingMoney()
    {
        var report = await Seed(1998, WithEarnings());
        var files = Files();
        (await Run(files)).Judged.Should().Be(1);
        (await Run(files)).Checked.Should().Be(0);
        var money = await Checks().SingleAsync();
        AssertPerShare(money, null);

        (await Observe(files)).PerShareObserved.Should().Be(1);
        (await Observe(files)).Selected.Should().Be(0);
        await files.Received(2).OpenRead(Arg.Any<File>());
        var row = await Checks().SingleAsync();
        row.PerShareContentId.Should().Be(report.XbrlContentId);
        row.PerShareVersion.Should().Be(PrintedPerShareReading.Version);
        row.PerShareAttempts.Should().Be(0);
        row.Should()
            .BeEquivalentTo(
                money,
                options =>
                    options
                        .Excluding(check => check.PerShare)
                        .Excluding(check => check.PerShareVersion)
                        .Excluding(check => check.PerShareContentId)
                        .Excluding(check => check.Document)
            );
        using var json = JsonDocument.Parse(row.PerShare);
        json.RootElement.GetProperty("status").GetString().Should().Be("Observed");
        var first = json.RootElement.GetProperty("examples")[0];
        first.GetProperty("printed").GetString().Should().Be("0,0048");
        first.GetProperty("signEvidence").GetString().Should().Be("Disagrees");
        first.GetProperty("scaleEvidence").GetString().Should().Be("Candidate");
        first.GetProperty("value").GetDecimal().Should().Be(0.48m);
    }

    [Fact]
    public async Task PerShare_EmptyCountsAsProgressAndDoesNotRunAgain()
    {
        await Seed(2025, Report("DKK million"));
        await Run();

        (await RunWorker(new() { BatchSize = 1, PerShareEnabled = true }, Files()))
            .Should()
            .BeTrue();
        await AssertTerminal("Empty");
        (await Observe()).Selected.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PerShare_TimeoutOrExcessSize_IsTerminal(bool tooLarge)
    {
        var report = await Seed(2025, WithEarnings());
        await Run();
        if (tooLarge)
            await DbContext
                .Set<Document>()
                .Where(row => row.Id == report.Id)
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(
                        row => row.XbrlUncompressedSize,
                        XbrlFactExtractionService.MaxParseableEnvelopeBytes + 1
                    )
                );
        var files = Files();
        (await Observe(files, seconds: 0)).PerShareNotJudged.Should().Be(1);
        if (tooLarge)
            await files.DidNotReceive().OpenRead(Arg.Any<File>());
        await AssertTerminal(tooLarge ? "TooLarge" : "TimedOut");
        (await Observe()).Selected.Should().Be(0);
    }

    [Fact]
    public async Task PerShare_UnreadableMoneyIsNeverSelected()
    {
        var report = await Seed(2025, WithEarnings());
        var failed = Files(report.XbrlContentId);
        for (var index = 0; index < PrintedMoneyScaleCheck.MaxAttempts; index++)
            (await Observe(failed)).NotJudged.Should().Be(1);
        (await Observe()).Selected.Should().Be(0);
        AssertPerShare(await Checks().SingleAsync(), null);
    }

    [Fact]
    public async Task PerShare_RestartAfterFifthClaim_OnlyANewerRuleGetsAFreshBudget()
    {
        var report = await Seed(2025, WithEarnings());
        await Run();
        var failed = Files(report.XbrlContentId);
        for (var index = 1; index < PrintedMoneyScaleCheck.MaxAttempts; index++)
        {
            (await RunWorker(new() { BatchSize = 1, PerShareEnabled = true }, failed))
                .Should()
                .BeFalse();
            (await Checks().SingleAsync()).PerShareAttempts.Should().Be(index);
        }
        using var stop = new CancellationTokenSource();
        var files = Files();
        files.When(manager => manager.OpenRead(Arg.Any<File>())).Do(_ => stop.Cancel());
        var attempt = () => Observe(files, token: stop.Token);
        await attempt.Should().ThrowAsync<OperationCanceledException>();
        var lost = await Checks().SingleAsync();
        lost.PerShareAttempts.Should().Be(PrintedMoneyScaleCheck.MaxAttempts);
        lost.PerShare.Should().BeNull();
        (await Observe()).Selected.Should().Be(0);

        await DbContext
            .Set<PrintedMoneyScaleCheck>()
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(
                    check => check.PerShareVersion,
                    PrintedPerShareReading.Version - 1
                )
            );
        (await Observe()).PerShareObserved.Should().Be(1);
        await AssertTerminal("Observed");
    }

    [Fact]
    public async Task PerShare_TwoClaimsForOneSelection_OnlyOneCanProceed()
    {
        await Seed(2025, WithEarnings());
        await Run();
        var work = await new PrintedMoneyScaleCheckRepository(DbContext)
            .GetOrderedPending(PrintedMoneyScale.Version, [], PrintedPerShareReading.Version)
            .SingleAsync();
        await using var other = Fixture.CreateDbContext();
        var claims = await Task.WhenAll(
            Service(DbContext).ClaimPerShare(work, CancellationToken.None),
            Service(other).ClaimPerShare(work, CancellationToken.None)
        );
        claims.Count(won => won).Should().Be(1);
        (await Checks().SingleAsync()).PerShareAttempts.Should().Be(1);
    }

    [Fact]
    public async Task PerShare_LateCompletion_CannotReplaceTheNextAttemptsOutcome()
    {
        await Seed(2025, WithEarnings());
        await Run();
        var files = Files();
        files
            .OpenRead(Arg.Any<File>())
            .Returns<Task<Stream>>(async _ =>
            {
                (await Observe()).PerShareObserved.Should().Be(1);
                return new MemoryStream(Compress(Report("DKK million")), writable: false);
            });

        (await Observe(files)).PerShareObserved.Should().Be(0);
        await AssertTerminal("Observed");
    }

    [Fact]
    public async Task PerShare_ReplacementDuringRead_CannotReceiveTheOldObservation()
    {
        var report = await Seed(2025, WithEarnings());
        await Run();
        var replacement = StoredFile("replacement", Compress(Report("DKK million")));
        DbContext.Add(replacement);
        await DbContext.SaveChangesAsync();
        var files = Files();
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(_ =>
                DbContext
                    .Set<Document>()
                    .Where(row => row.Id == report.Id)
                    .ExecuteUpdate(setters =>
                        setters.SetProperty(row => row.XbrlContentId, replacement.Id)
                    )
            );

        (await Observe(files)).PerShareObserved.Should().Be(0);
        (await Checks().SingleAsync()).PerShare.Should().BeNull();
        (await Observe()).Judged.Should().Be(1);
        AssertPerShare(await Checks().SingleAsync(), null);
        (await Observe()).PerShareObserved.Should().Be(1);
        await AssertTerminal("Empty");
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("capture")]
    [InlineData("type")]
    [InlineData("form")]
    [InlineData("money")]
    public async Task PerShare_EligibilityLostDuringRead_DiscardsThenRetries(string change)
    {
        var report = await Seed(2025, WithEarnings());
        await Run();
        var original = await Checks().SingleAsync();

        int Change(bool restore)
        {
            var documents = DbContext.Set<Document>().Where(row => row.Id == report.Id);
            return change switch
            {
                "issuer" => DbContext
                    .Set<EquityIssuer>()
                    .Where(row => row.Id == report.EquityIssuerId)
                    .ExecuteUpdate(setters =>
                        setters.SetProperty(
                            row => row.LegalEntityIdentifier,
                            restore ? Lei : "81560013EACB40B52D17"
                        )
                    ),
                "capture" => documents.ExecuteUpdate(setters =>
                    setters.SetProperty(
                        row => row.XbrlStatus,
                        restore ? XbrlCaptureStatus.Captured : XbrlCaptureStatus.NotPresent
                    )
                ),
                "type" => documents.ExecuteUpdate(setters =>
                    setters.SetProperty(
                        row => row.XbrlType,
                        restore ? XbrlType.InlineIxbrl : XbrlType.JsonXbrl
                    )
                ),
                "form" => documents.ExecuteUpdate(setters =>
                    setters.SetProperty(
                        row => row.DocumentType,
                        restore ? DocumentType.EsefAnnualReport : DocumentType.TwentyF
                    )
                ),
                "money" => DbContext
                    .Set<PrintedMoneyScaleCheck>()
                    .Where(row => row.DocumentId == report.Id)
                    .ExecuteUpdate(setters =>
                        setters
                            .SetProperty(
                                row => row.RuleVersion,
                                restore ? original.RuleVersion : original.RuleVersion + 1
                            )
                            .SetProperty(
                                row => row.Verdict,
                                restore ? original.Verdict : PrintedMoneyScaleVerdict.NotJudged
                            )
                    ),
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            };
        }

        var changed = 0;
        var files = Files();
        files.When(manager => manager.OpenRead(Arg.Any<File>())).Do(_ => changed = Change(false));

        var result = await Observe(files);
        changed.Should().Be(1);
        result.PerShareObserved.Should().Be(0);
        var ignored = await Checks().SingleAsync();
        ignored.PerShare.Should().BeNull();
        ignored.PerShareAttempts.Should().Be(1);
        ignored.PerShareContentId.Should().Be(report.XbrlContentId);

        Change(true).Should().Be(1);
        (await Observe()).PerShareObserved.Should().Be(1);
        await AssertTerminal("Observed");
    }

    [Fact]
    public async Task PerShare_FifthClaim_CanStillFinish()
    {
        var report = await Seed(2025, WithEarnings());
        await Run();
        var failed = Files(report.XbrlContentId);
        for (var index = 1; index < PrintedMoneyScaleCheck.MaxAttempts; index++)
            (await Observe(failed)).PerShareNotJudged.Should().Be(1);

        (await Observe()).PerShareObserved.Should().Be(1);
        await AssertTerminal("Observed");
        (await Observe()).Selected.Should().Be(0);
    }

    [Fact]
    public async Task PerShare_MoneyRuleChange_PreservesANewerObservation()
    {
        await Seed(2025, WithEarnings());
        await Run();
        await Observe();
        var recorded = await Checks().SingleAsync();
        await DbContext
            .Set<PrintedMoneyScaleCheck>()
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(row => row.RuleVersion, PrintedMoneyScale.Version - 1)
                    .SetProperty(row => row.PerShareVersion, PrintedPerShareReading.Version + 1)
            );

        (await Observe()).Judged.Should().Be(1);
        (await Observe()).Selected.Should().Be(0);
        var current = await Checks().SingleAsync();
        current.PerShare.Should().Be(recorded.PerShare);
        current.PerShareVersion.Should().Be(PrintedPerShareReading.Version + 1);
    }

    [Fact]
    public async Task PerShare_SharedBudget_FreshMoneyThenFreshObservationBeforeEitherRetry()
    {
        var shareRetry = await Seed(2026, WithEarnings());
        await Run();
        (await Observe(Files(shareRetry.XbrlContentId))).PerShareNotJudged.Should().Be(1);
        var moneyRetry = await Seed(2025, WithEarnings());
        await Run(Files(moneyRetry.XbrlContentId));
        var old = await Seed(2001, WithEarnings());
        await Run(batchSize: 1);
        var stale = await Seed(2002, WithEarnings());
        DbContext.Add(
            new PrintedMoneyScaleCheck
            {
                DocumentId = stale.Id,
                XbrlContentId = stale.XbrlContentId.Value,
                RuleVersion = PrintedMoneyScale.Version - 1,
                Attempts = 5,
                Verdict = PrintedMoneyScaleVerdict.NotJudged,
                JudgedAt = DateTime.UtcNow,
            }
        );
        await DbContext.SaveChangesAsync();

        var order = new List<Guid>();
        var files = Files();
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(call => order.Add(call.Arg<File>().Id));
        var batch = await Observe(files, size: 2);
        batch.Selected.Should().Be(2);
        batch.Judged.Should().Be(1);
        batch.PerShareObserved.Should().Be(1);
        order.Should().Equal(stale.XbrlContentId.Value, old.XbrlContentId.Value);
        (await Observe(size: 1)).PerShareObserved.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PerShare_StaleObservationOrAttempts_GetAFreshTurn(bool oldContent)
    {
        var report = await Seed(2010, WithEarnings());
        await Run();
        await Observe();
        var original = await Checks().SingleAsync();
        var stamp = oldContent ? Guid.NewGuid() : report.XbrlContentId.Value;
        var version = PrintedPerShareReading.Version;
        await DbContext
            .Set<PrintedMoneyScaleCheck>()
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(row => row.PerShareContentId, stamp)
                    .SetProperty(row => row.PerShareVersion, oldContent ? version : version - 1)
                    .SetProperty(row => row.PerShareAttempts, oldContent ? 5 : 0)
            );

        (await Observe()).PerShareObserved.Should().Be(1);

        var current = await Checks().SingleAsync();
        current.PerShareContentId.Should().Be(report.XbrlContentId);
        current.PerShareVersion.Should().Be(version);
        current.JudgedAt.Should().Be(original.JudgedAt);
        current.Examples.Should().Be(original.Examples);
        await AssertTerminal("Observed");
    }

    [Fact]
    public async Task PerShare_NewerRuleDuringRead_BlocksTheOldCompletion()
    {
        await Seed(2025, WithEarnings());
        await Run();
        var files = Files();
        files
            .When(manager => manager.OpenRead(Arg.Any<File>()))
            .Do(_ =>
                DbContext
                    .Set<PrintedMoneyScaleCheck>()
                    .ExecuteUpdate(setters =>
                        setters.SetProperty(
                            row => row.PerShareVersion,
                            PrintedPerShareReading.Version + 1
                        )
                    )
            );

        (await Observe(files)).PerShareObserved.Should().Be(0);
        (await Checks().SingleAsync()).PerShare.Should().BeNull();
        (await Observe()).Selected.Should().Be(0);
    }

    private static string WithEarnings() =>
        Report("DKK million")
            .Replace(
                "</body>",
                "<p>-<ix:nonFraction name=\"ifrs-full:BasicEarningsLossPerShare\" "
                    + "contextRef=\"y2025\" unitRef=\"eps\" decimals=\"2\" scale=\"2\" "
                    + "format=\"ixt:num-comma-decimal\">0,0048</ix:nonFraction></p></body>"
            );

    private async Task<PrintedMoneyScaleCheckResult> Observe(
        IFileManager files = null,
        int size = 20,
        int seconds = 60,
        CancellationToken token = default
    )
    {
        await using var context = Fixture.CreateDbContext();
        return await Service(
                context,
                files,
                new()
                {
                    BatchSize = size,
                    PerShareEnabled = true,
                    MaxSecondsPerReport = seconds,
                }
            )
            .CheckBatch([], token);
    }

    private async Task AssertTerminal(string status)
    {
        var check = await Checks().SingleAsync();
        check.PerShareAttempts.Should().Be(0);
        using var json = JsonDocument.Parse(check.PerShare);
        json.RootElement.GetProperty("status").GetString().Should().Be(status);
    }
}
