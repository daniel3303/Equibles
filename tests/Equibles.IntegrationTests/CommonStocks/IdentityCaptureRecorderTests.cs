using System.Data.Common;
using Equibles.CommonStocks.BusinessLogic.IdentityEvidence;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class IdentityCaptureRecorderTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Feed = "sample-feed";
    private static readonly DateTime FirstRead = new(2026, 12, 18, 22, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly FirstDate = new(2026, 12, 18);

    private static readonly IdentityStatement Alpha = Share("ALFA", "000000001");
    private static readonly IdentityStatement Beta = Share("BETA", "000000002");
    private static readonly IdentityStatement Gamma = Share("GAMA", "000000003");

    [Fact]
    public async Task Record_TheSameRowsAgain_AddsACaptureAndSharesTheSet()
    {
        var first = await Record(Accepted(FirstRead, Alpha, Beta));
        var second = await Record(Accepted(FirstRead.AddDays(1), Beta, Alpha, Beta));

        second.Id.Should().NotBe(first.Id);
        second.ObservationSetId.Should().Be(first.ObservationSetId);
        second.RowsKept.Should().Be(2);
        (await Counts()).Should().Be((2, 1, 2));
    }

    [Fact]
    public async Task Record_AChangedRow_StartsANewSetOverTheUnchangedObservations()
    {
        var first = await Record(Accepted(FirstRead, Alpha, Beta));
        var renamed = Beta with { Name = "Beta Holdings" };
        var second = await Record(Accepted(FirstRead.AddDays(1), Alpha, renamed));

        (await Counts()).Should().Be((3, 2, 2));
        (await Members(first.Id)).Select(row => row.Name).Should().BeEquivalentTo("ALFA", "BETA");
        (await Members(second.Id))
            .Select(row => row.Name)
            .Should()
            .BeEquivalentTo("ALFA", "Beta Holdings");
        var sets = await DbContext.Set<IdentityObservationSet>().AsNoTracking().ToListAsync();
        sets.Should()
            .OnlyContain(set => set.ObservationIds.Count == 2 && set.ObservationCount == 2);
        foreach (var set in sets)
        {
            set.ObservationIds.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public async Task Record_EveryFieldAndTheStanding_AreKeptAsStated()
    {
        var swap = new IdentityStatement(IdentityEvidenceStanding.SecurityTypeConflict)
        {
            Cik = "0000000042",
            Isin = "US0000000019",
            Cusip = "000000001",
            Symbol = "ALFA",
            Venue = "New York Stock Exchange Inc.",
            Name = "ALFA €",
            StatedAssetClass = "Equity",
            StatedSecurityType = "SWAP",
            StatedSecurityGroup = " ",
        };
        var capture = await Record(
            Accepted(
                FirstRead,
                swap,
                swap with
                {
                    StatedSecurityType = null,
                    Standing = IdentityEvidenceStanding.Qualifying,
                }
            )
        );

        var rows = await Members(capture.Id);
        rows.Should().HaveCount(2);
        rows.Single(row => row.Standing == IdentityEvidenceStanding.SecurityTypeConflict)
            .Should()
            .BeEquivalentTo(swap with { StatedSecurityGroup = null });
    }

    [Theory]
    [InlineData(IdentityCaptureOutcome.DownloadFailed)]
    [InlineData(IdentityCaptureOutcome.Unpublished)]
    [InlineData(IdentityCaptureOutcome.Unsupported)]
    [InlineData(IdentityCaptureOutcome.Refused)]
    [InlineData(IdentityCaptureOutcome.Abandoned)]
    public async Task Record_AnAttemptWithoutEvidence_KeepsItsOutcomeAndNoSet(
        IdentityCaptureOutcome outcome
    )
    {
        const string secret = "token=abc123";
        var attempt = Accepted(FirstRead) with
        {
            Outcome = outcome,
            Sha256 = null,
            Failure = IdentityCaptureFailure.Of(new InvalidDataException(secret)),
        };

        var capture = await Record(attempt);

        capture.Outcome.Should().Be(outcome);
        capture.ObservationSetId.Should().BeNull();
        capture.FailureCode.Should().Be(IdentityCaptureFailure.InvalidContent);
        capture.ExceptionType.Should().Be(nameof(InvalidDataException));
        var stored = await DbContext
            .Database.SqlQuery<string>(
                $"""SELECT to_jsonb(c)::text AS "Value" FROM "IdentityCapture" c"""
            )
            .SingleAsync();
        stored.Should().NotContain("abc123");
        (await Counts()).Should().Be((0, 0, 1));
    }

    [Fact]
    public async Task Record_AnAcceptedReadWithNoRows_IsEmptyAndNotEvidence()
    {
        var capture = await Record(Accepted(FirstRead) with { RowsRead = 12 });

        capture.Outcome.Should().Be(IdentityCaptureOutcome.Empty);
        capture.ObservationSetId.Should().BeNull();
        capture.RowsRead.Should().Be(12);
        capture.RowsKept.Should().Be(0);
    }

    [Fact]
    public async Task Record_RowsOnAFailedAttempt_AreRefused()
    {
        var act = () =>
            Record(Accepted(FirstRead, Alpha) with { Outcome = IdentityCaptureOutcome.Refused });

        await act.Should().ThrowAsync<ArgumentException>();
        (await Counts()).Should().Be((0, 0, 0));
    }

    [Fact]
    public async Task Record_TheSameAttemptTwice_StoresItOnce()
    {
        var attempt = Accepted(FirstRead, Alpha);
        var first = await Record(attempt);
        var again = await Record(attempt);

        again.Id.Should().Be(first.Id);
        again.ObservationSetId.Should().Be(first.ObservationSetId);
        (await Counts()).Should().Be((1, 1, 1));
    }

    public static TheoryData<IdentityStatement> UnstorableRows =>
        new()
        {
            Beta with
            {
                Isin = new string('X', 33),
            },
            Beta with
            {
                Symbol = new string('X', 65),
            },
            Beta with
            {
                Venue = new string('X', 201),
            },
            Beta with
            {
                Name = "Be\0ta",
            },
            Beta with
            {
                Name = "Beta \ud83d",
            },
        };

    [Theory]
    [MemberData(nameof(UnstorableRows))]
    public async Task Record_ARowNoColumnCanHold_RefusesTheReadAndKeepsTheAttempt(
        IdentityStatement row
    )
    {
        var attempt = Accepted(FirstRead, Alpha, row);

        var capture = await Record(attempt);

        capture.Id.Should().Be(attempt.Id);
        capture.Outcome.Should().Be(IdentityCaptureOutcome.Refused);
        capture.FailureCode.Should().Be("not-storable");
        capture.Sha256.Should().Be(attempt.Sha256);
        capture.RowsRead.Should().Be(2);
        capture.RowsKept.Should().Be(0);
        (await Counts()).Should().Be((0, 0, 1));
    }

    [Fact]
    public async Task Record_AFieldThatFillsItsColumnInCharacters_IsStored()
    {
        // 64 characters, each two UTF-16 units.
        var symbol = string.Concat(Enumerable.Repeat("\U0001F600", 64));

        var capture = await Record(Accepted(FirstRead, Alpha with { Symbol = symbol }));

        capture.Outcome.Should().Be(IdentityCaptureOutcome.Accepted);
        (await Members(capture.Id)).Single().Symbol.Should().Be(symbol);
    }

    [Fact]
    public async Task Record_ABlankAndAMissingField_AreOneObservation()
    {
        var capture = await Record(
            Accepted(FirstRead, Alpha with { Venue = "" }, Alpha with { Venue = null })
        );

        capture.RowsKept.Should().Be(1);
        (await Members(capture.Id)).Single().Venue.Should().BeNull();
    }

    [Fact]
    public async Task Record_APartialRead_KeepsUnusableRowsApartFromRepeatedOnes()
    {
        var capture = await Record(
            Accepted(FirstRead, Alpha, Alpha, Beta) with
            {
                RowsRead = 10,
                RowsUnusable = 7,
            }
        );

        capture.Outcome.Should().Be(IdentityCaptureOutcome.Accepted);
        (capture.RowsRead, capture.RowsUnusable, capture.RowsKept).Should().Be((10, 7, 2));
    }

    [Fact]
    public async Task Record_ACommitWhoseAnswerWasLost_IsRetriedAndStoredOnce()
    {
        var lost = new LostCommitAnswer();
        await using var services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ =>
                Fixture.CreateDbContext(
                    options => options.AddInterceptors(lost),
                    npgsql => npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null),
                    includeLegacyMappings: false
                )
            )
            .BuildServiceProvider();
        var attempt = Accepted(FirstRead, Alpha, Beta);

        var capture = await new IdentityCaptureRecorder(
            services.GetRequiredService<IServiceScopeFactory>()
        ).Record(attempt);

        lost.Transactions.Should().Be(2, "the strategy ran the store again");
        capture.Id.Should().Be(attempt.Id);
        (await Counts()).Should().Be((2, 1, 1));
    }

    [Fact]
    public async Task Record_ACorrection_LeavesTheOriginalCaptureAndItsSetIntact()
    {
        var original = await Record(Accepted(FirstRead, Alpha, Beta));
        var captureBefore = await StoredCapture(original.Id);
        var setBefore = await StoredSet(original.ObservationSetId!.Value);

        var correction = await Record(
            Accepted(FirstRead.AddHours(2), Alpha, Gamma) with
            {
                CorrectsCaptureId = original.Id,
            }
        );

        correction.CorrectsCaptureId.Should().Be(original.Id);
        correction.ObservationSetId.Should().NotBe(original.ObservationSetId);
        (await StoredCapture(original.Id)).Should().Be(captureBefore);
        (await StoredSet(original.ObservationSetId.Value)).Should().Be(setBefore);
        (await Members(original.Id)).Select(row => row.Symbol).Should().Equal("ALFA", "BETA");
    }

    [Fact]
    public async Task Record_HttpValidators_AreKeptAndNeverBecomeAvailability()
    {
        var capture = await Record(
            Accepted(FirstRead, Alpha) with
            {
                SourceUrl = new Uri("https://user:pass@files.example.com/a/file.csv?key=abc123#x"),
                HttpLastModified = "Fri, 18 Dec 2026 21:00:00 GMT",
                HttpETag = "W/\"1a2b\"",
            }
        );

        capture.SourceUrl.Should().Be("https://files.example.com/a/file.csv");
        capture.HttpLastModified.Should().Be("Fri, 18 Dec 2026 21:00:00 GMT");
        capture.HttpETag.Should().Be("W/\"1a2b\"");
        capture.SourceAvailableAt.Should().BeNull();
        capture.AvailabilityBasis.Should().Be(IdentityAvailabilityBasis.NotDemonstrated);
    }

    [Fact]
    public async Task Record_ATimeTheSourceStates_IsKeptWithItsBasis()
    {
        var stated = FirstRead.AddHours(-1);
        var capture = await Record(
            Accepted(FirstRead, Alpha) with
            {
                SourceAvailableAt = stated,
                HttpETag = new string('e', 257),
            }
        );

        capture.SourceAvailableAt.Should().Be(stated);
        capture.AvailabilityBasis.Should().Be(IdentityAvailabilityBasis.StatedBySource);
        capture.HttpETag.Should().BeNull("a cut header is a value the source never sent");
    }

    [Fact]
    public async Task Captures_AreReadBackPerCapturePerEffectiveDateAndPerNewYorkDay()
    {
        // 23:30 and 00:30 in New York, on two dates there and one in UTC.
        var late = new DateTime(2026, 12, 19, 4, 30, 0, DateTimeKind.Utc);
        var early = late.AddHours(1);
        var first = await Record(Accepted(late, Alpha) with { StatedEffectiveOn = FirstDate });
        var second = await Record(
            Accepted(early, Alpha, Beta) with
            {
                StatedEffectiveOn = FirstDate.AddDays(1),
            }
        );

        (await Members(first.Id)).Should().ContainSingle();
        var onFirstDate = await DbContext
            .Set<IdentityCapture>()
            .AsNoTracking()
            .SingleAsync(row => row.FeedKey == Feed && row.StatedEffectiveOn == FirstDate);
        onFirstDate.Id.Should().Be(first.Id);
        onFirstDate.CapturedAt.Should().Be(late);
        (await NewYorkDay(first.Id)).Should().Be(FirstDate);
        (await NewYorkDay(second.Id)).Should().Be(FirstDate.AddDays(1));
    }

    [Fact]
    public async Task Record_ConcurrentRecorders_StoreEachRowOnceAndEveryCapture()
    {
        IdentityStatement[] rows =
        [
            .. Enumerable.Range(0, 200).Select(index => Share($"S{index}", $"{index:D9}")),
        ];
        // Overlapping files in opposite orders, the shape that would deadlock unordered inserts.
        var captures = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(index =>
                {
                    var part = rows.Skip(index % 2 * 50).Take(150);
                    return Record(
                        Accepted(
                            FirstRead.AddMinutes(index),
                            [.. index % 4 < 2 ? part : part.Reverse()]
                        )
                    );
                })
        );

        captures.Select(capture => capture.ObservationSetId).Distinct().Should().HaveCount(2);
        captures.Should().OnlyContain(capture => capture.RowsKept == 150);
        (await Counts()).Should().Be((200, 2, 8));
    }

    [Fact]
    public async Task Record_ARowAnotherRecorderIsStoring_WaitsForItAndUsesIt()
    {
        await Record(Accepted(FirstRead, Alpha));
        var alphaHash = (
            await DbContext.Set<IdentityObservation>().AsNoTracking().SingleAsync()
        ).ContentHash;
        await Fixture.ResetAsync();

        await using var other = Fixture.CreateNativeDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        var held = new IdentityObservation
        {
            ContentHash = alphaHash,
            Symbol = Alpha.Symbol,
            Standing = Alpha.Standing,
        };
        other.Add(held);
        await other.SaveChangesAsync();

        var recording = Record(Accepted(FirstRead, Alpha, Beta));
        await WaitForABlockedInsert();
        recording.IsCompleted.Should().BeFalse();
        await transaction.CommitAsync();

        var capture = await recording;
        var set = await DbContext
            .Set<IdentityObservationSet>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == capture.ObservationSetId);
        set.ObservationIds.Should().HaveCount(2).And.Contain(held.Id);
    }

    [Theory]
    [InlineData("IdentityObservation", "\"Name\" = 'changed'")]
    [InlineData("IdentityObservationSet", "\"ObservationCount\" = 9")]
    [InlineData("IdentityCapture", "\"RowsRead\" = 9")]
    public async Task Evidence_RefusesAChangeThatMatchesNoRow(string table, string change)
    {
        (await Counts()).Should().Be((0, 0, 0));

        await RefusesEveryChange(table, change);
    }

    [Theory]
    [InlineData("IdentityObservation", "\"Name\" = 'changed'")]
    [InlineData("IdentityObservationSet", "\"ObservationCount\" = 9")]
    [InlineData("IdentityCapture", "\"RowsRead\" = 9")]
    public async Task Evidence_RefusesEveryChange(string table, string change)
    {
        await Record(Accepted(FirstRead, Alpha));
        var before = await Counts();

        await RefusesEveryChange(table, change);

        (await Counts()).Should().Be(before);
    }

    private async Task RefusesEveryChange(string table, string change)
    {
        string[] statements =
        [
            $"UPDATE \"{table}\" SET {change}",
            $"DELETE FROM \"{table}\"",
            $"TRUNCATE \"{table}\" CASCADE",
        ];

        foreach (var statement in statements)
        {
            var act = () => DbContext.Database.ExecuteSqlRawAsync(statement);
            (await act.Should().ThrowAsync<PostgresException>())
                .Which.MessageText.Should()
                .Contain("append-only");
        }
    }

    private static IdentityStatement Share(string symbol, string cusip) =>
        new(IdentityEvidenceStanding.Qualifying)
        {
            Symbol = symbol,
            Cusip = cusip,
            Name = symbol,
            StatedAssetClass = "Equity",
        };

    private static IdentityCaptureAttempt Accepted(
        DateTime capturedAt,
        params IdentityStatement[] statements
    ) =>
        new()
        {
            FeedKey = Feed,
            SubjectKey = "file.csv",
            SourceUrl = new Uri("https://files.example.com/file.csv"),
            RequestedAt = capturedAt.AddSeconds(-2),
            RequestsSent = 1,
            LastRequestSentAt = capturedAt.AddSeconds(-1),
            CapturedAt = capturedAt,
            ParserVersion = 1,
            Outcome = IdentityCaptureOutcome.Accepted,
            Sha256 = new string('A', 64),
            RowsRead = statements.Length,
            Statements = statements,
        };

    private async Task<IdentityCapture> Record(IdentityCaptureAttempt attempt)
    {
        await using var services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateNativeDbContext())
            .BuildServiceProvider();
        return await new IdentityCaptureRecorder(
            services.GetRequiredService<IServiceScopeFactory>()
        ).Record(attempt);
    }

    private async Task<(int Observations, int Sets, int Captures)> Counts() =>
        (
            await DbContext.Set<IdentityObservation>().CountAsync(),
            await DbContext.Set<IdentityObservationSet>().CountAsync(),
            await DbContext.Set<IdentityCapture>().CountAsync()
        );

    private Task<List<IdentityObservation>> Members(Guid captureId) =>
        DbContext
            .Set<IdentityCapture>()
            .Where(capture => capture.Id == captureId)
            .SelectMany(capture =>
                DbContext
                    .Set<IdentityObservation>()
                    .Where(row => capture.ObservationSet.ObservationIds.Contains(row.Id))
            )
            .AsNoTracking()
            .OrderBy(row => row.Symbol)
            .ToListAsync();

    private Task<string> StoredCapture(Guid id) =>
        DbContext
            .Database.SqlQuery<string>(
                $"""SELECT to_jsonb(c)::text AS "Value" FROM "IdentityCapture" c WHERE c."Id" = {id}"""
            )
            .SingleAsync();

    private Task<string> StoredSet(long id) =>
        DbContext
            .Database.SqlQuery<string>(
                $"""SELECT to_jsonb(s)::text AS "Value" FROM "IdentityObservationSet" s WHERE s."Id" = {id}"""
            )
            .SingleAsync();

    private Task<DateOnly> NewYorkDay(Guid id) =>
        DbContext
            .Database.SqlQuery<DateOnly>(
                $"""SELECT (c."CapturedAt" AT TIME ZONE 'America/New_York')::date AS "Value" FROM "IdentityCapture" c WHERE c."Id" = {id}"""
            )
            .SingleAsync();

    private async Task WaitForABlockedInsert()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (
            !await DbContext
                .Database.SqlQuery<bool>(
                    $"""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE wait_event_type = 'Lock' AND query LIKE '%INSERT INTO "IdentityObservation"%'
                    ) AS "Value"
                    """
                )
                .SingleAsync(timeout.Token)
        )
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    // The commit stands and the client never hears so, which is when a strategy runs it again.
    private sealed class LostCommitAnswer : DbTransactionInterceptor
    {
        public int Transactions { get; private set; }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            Transactions++;
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new TimeoutException("The commit's answer was lost.");
    }
}
