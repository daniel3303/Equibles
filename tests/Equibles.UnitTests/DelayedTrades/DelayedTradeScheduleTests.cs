using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: the intraday poll runs on weekdays from five minutes before the open to thirty minutes
/// after the closing auction at the poll cadence, in the market's own clock across a DST change; the
/// settle runs hourly while the last completed weekday session is not settled, counting from the
/// settle window start; the recheck runs once a day three hours after the open.
/// </summary>
public class DelayedTradeScheduleTests
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
    private static readonly EquityMarket Paris = EquityMarketCatalog.TryGet("euronext-paris");
    private static readonly TimeZoneInfo LisbonZone = TimeZoneInfo.FindSystemTimeZoneById(
        "Europe/Lisbon"
    );
    private static readonly TimeZoneInfo ParisZone = TimeZoneInfo.FindSystemTimeZoneById(
        "Europe/Paris"
    );
    private static readonly DelayedTradeScraperOptions Options = new();

    private static DelayedTradePlan Plan(
        EquityMarket market,
        TimeZoneInfo zone,
        DateTime utc,
        DelayedTradeMarketState state = null
    ) =>
        DelayedTradeSchedule.Plan(
            market,
            zone,
            utc,
            Options,
            state
                ?? new DelayedTradeMarketState
                {
                    SettledThroughDate = new DateOnly(2030, 1, 1),
                    LastRecheckDate = DateOnly.FromDateTime(utc).AddDays(1),
                    ClosingPollResolvedDate = DelayedTradeClock.LocalDate(utc, zone),
                }
        );

    [Fact]
    public void EveryCatalogMarketZone_Resolves()
    {
        foreach (var market in EquityMarketCatalog.All)
            DelayedTradeClock.Zone(market).Id.Should().Be(market.TimeZoneId);
    }

    [Theory]
    [InlineData(2026, 9, 15, 6, 54, false)]
    [InlineData(2026, 9, 15, 6, 55, true)]
    [InlineData(2026, 9, 15, 12, 0, true)]
    [InlineData(2026, 9, 15, 16, 5, true)]
    [InlineData(2026, 9, 15, 16, 6, false)]
    [InlineData(2026, 9, 19, 12, 0, false)]
    public void Intraday_FollowsLisbonSummerHours(
        int y,
        int m,
        int d,
        int h,
        int min,
        bool expected
    )
    {
        // Lisbon in September is UTC+1: the window is 07:55 to 16:05 local, 06:55 to 15:05 UTC... plus the post-auction slack.
        Plan(Lisbon, LisbonZone, new DateTime(y, m, d, h, min, 0, DateTimeKind.Utc))
            .Intraday.Should()
            .Be(expected);
    }

    [Fact]
    public void Intraday_ShiftsWithTheDstChange()
    {
        // 07:30 UTC is 08:30 local before 2026-10-25 (in the window) and 07:30 local after it (before the window).
        Plan(Lisbon, LisbonZone, new DateTime(2026, 10, 23, 7, 30, 0, DateTimeKind.Utc))
            .Intraday.Should()
            .BeTrue();
        Plan(Lisbon, LisbonZone, new DateTime(2026, 10, 26, 7, 30, 0, DateTimeKind.Utc))
            .Intraday.Should()
            .BeFalse();
        Plan(Lisbon, LisbonZone, new DateTime(2026, 10, 26, 8, 0, 0, DateTimeKind.Utc))
            .Intraday.Should()
            .BeTrue();
    }

    [Theory]
    [InlineData(15, 50, 16, 6, false, true)] // last poll 16:50 local, before 16:51 completion time: closing poll owed
    [InlineData(15, 52, 16, 7, true, false)] // last poll 16:52 local already resolved the closing poll
    [InlineData(16, 6, 16, 22, true, false)] // the closing poll itself resolved the day
    [InlineData(15, 50, 16, 5, false, true)] // still inside the window, the cadence alone decides
    [InlineData(15, 52, 16, 7, false, true)] // partial closing poll left unresolved retries on cadence
    public void Intraday_GrantsOneClosingPoll_UntilResolvedPastCompletionTime(
        int lastHour,
        int lastMinute,
        int nowHour,
        int nowMinute,
        bool resolved,
        bool expected
    )
    {
        // Lisbon in September: the window closes 17:05 local (16:05 UTC), the closing auction's prints have aged
        // past the delay at 16:51 local (15:51 UTC).
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 16),
            LastIntradayPollUtc = new DateTime(
                2026,
                9,
                15,
                lastHour,
                lastMinute,
                0,
                DateTimeKind.Utc
            ),
            ClosingPollResolvedDate = resolved ? new DateOnly(2026, 9, 15) : null,
        };
        Plan(
            Lisbon,
            LisbonZone,
            new DateTime(2026, 9, 15, nowHour, nowMinute, 0, DateTimeKind.Utc),
            state
        )
            .Intraday.Should()
            .Be(expected);
    }

    [Fact]
    public void ClosingPoll_AfterARestartPastCompletionTime_RunsOnceUntilResolved()
    {
        // Worker restarts at 18:00 Lisbon (17:00 UTC) with no LastIntradayPollUtc and no kept whole snapshot.
        var restart = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 15),
        };
        var afterClose = new DateTime(2026, 9, 15, 17, 0, 0, DateTimeKind.Utc);
        Plan(Lisbon, LisbonZone, afterClose, restart).Intraday.Should().BeTrue();

        // Once resolved (whole kept, NoSession, or holiday serving another session), polling stops until tomorrow.
        restart.LastIntradayPollUtc = afterClose;
        restart.ClosingPollResolvedDate = new DateOnly(2026, 9, 15);
        Plan(Lisbon, LisbonZone, afterClose.AddMinutes(30), restart).Intraday.Should().BeFalse();

        // Weekend never runs a closing poll even if ClosingPollResolvedDate is null.
        var saturday = new DateTime(2026, 9, 19, 17, 0, 0, DateTimeKind.Utc);
        Plan(
            Lisbon,
            LisbonZone,
            saturday,
            new DelayedTradeMarketState
            {
                SettledThroughDate = new DateOnly(2030, 1, 1),
                LastRecheckDate = new DateOnly(2026, 9, 19),
            }
        )
            .Intraday.Should()
            .BeFalse();
    }

    [Fact]
    public void ClosingPoll_NeverCrossesIntoTheNextDay()
    {
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 17),
            LastIntradayPollUtc = new DateTime(2026, 9, 15, 15, 50, 0, DateTimeKind.Utc),
        };
        Plan(Lisbon, LisbonZone, new DateTime(2026, 9, 16, 5, 0, 0, DateTimeKind.Utc), state)
            .Intraday.Should()
            .BeFalse("yesterday's short poll is not today's closing poll");
    }

    [Fact]
    public void CompletionTime_IsTheAuctionEndPlusTheDelayAndAMinute()
    {
        DelayedTradeSchedule.CompletionTime(Lisbon, Options).Should().Be(new TimeOnly(16, 51));
        DelayedTradeSchedule.CompletionTime(Paris, Options).Should().Be(new TimeOnly(17, 51));
    }

    public static TheoryData<string, string, string, bool, string> SettledThroughCases =>
        new()
        {
            // The file carried the target: settled through it.
            { null, "2026-09-14", "2026-09-14", false, "2026-09-14" },
            { null, "2026-09-14", "2026-09-14", true, "2026-09-14" },
            // An older session with no intraday sighting of the target: a holiday, nothing to wait for.
            { null, "2026-09-11", "2026-09-14", false, "2026-09-14" },
            // An older session while the polls saw the target's prints: the file has not flipped, keep settling.
            { null, "2026-09-11", "2026-09-14", true, "2026-09-11" },
            // Never regresses what an earlier pass settled.
            { "2026-09-14", "2026-09-11", "2026-09-15", true, "2026-09-14" },
            { "2026-09-15", "2026-09-14", "2026-09-15", false, "2026-09-15" },
        };

    [Theory]
    [MemberData(nameof(SettledThroughCases))]
    public void SettledThrough_WaitsOnlyForASessionThePollsSaw(
        string current,
        string sessionDate,
        string target,
        bool targetSeenIntraday,
        string expected
    )
    {
        DelayedTradeSchedule
            .SettledThrough(
                current == null ? null : DateOnly.Parse(current),
                sessionDate == null ? null : DateOnly.Parse(sessionDate),
                DateOnly.Parse(target),
                targetSeenIntraday
            )
            .Should()
            .Be(DateOnly.Parse(expected));
    }

    [Fact]
    public void Intraday_RespectsThePollCadence()
    {
        var now = new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 15),
        };
        state.LastIntradayPollUtc = now.AddMinutes(-14);
        Plan(Paris, ParisZone, now, state).Intraday.Should().BeFalse();
        state.LastIntradayPollUtc = now.AddMinutes(-15);
        Plan(Paris, ParisZone, now, state).Intraday.Should().BeTrue();
    }

    [Theory]
    [InlineData(2026, 9, 15, 0, 10, 2026, 9, 11)]
    [InlineData(2026, 9, 15, 0, 30, 2026, 9, 14)]
    [InlineData(2026, 9, 15, 23, 0, 2026, 9, 14)]
    [InlineData(2026, 9, 12, 9, 0, 2026, 9, 11)]
    [InlineData(2026, 9, 13, 9, 0, 2026, 9, 11)]
    [InlineData(2026, 9, 14, 9, 0, 2026, 9, 11)]
    public void SettleTarget_IsTheLastWeekdayTheVenueHasFlippedTo(
        int y,
        int m,
        int d,
        int h,
        int min,
        int ty,
        int tm,
        int td
    )
    {
        DelayedTradeSchedule
            .SettleTarget(new DateTime(y, m, d, h, min, 0), Options)
            .Should()
            .Be(new DateOnly(ty, tm, td));
    }

    [Fact]
    public void Settle_RunsHourlyUntilTheTargetIsSettled()
    {
        var now = new DateTime(2026, 9, 15, 2, 0, 0, DateTimeKind.Utc);
        var state = new DelayedTradeMarketState { LastRecheckDate = new DateOnly(2026, 9, 15) };
        Plan(Paris, ParisZone, now, state).Settle.Should().BeTrue("a fresh process knows nothing");
        state.LastSettleAttemptUtc = now.AddMinutes(-30);
        Plan(Paris, ParisZone, now, state).Settle.Should().BeFalse();
        state.LastSettleAttemptUtc = now.AddMinutes(-60);
        Plan(Paris, ParisZone, now, state).Settle.Should().BeTrue();
        state.SettledThroughDate = new DateOnly(2026, 9, 14);
        Plan(Paris, ParisZone, now, state)
            .Settle.Should()
            .BeFalse("Monday's session is settled and Tuesday's has not flipped");
    }

    [Fact]
    public void Recheck_RunsOnceADay_ThreeHoursAfterTheOpen()
    {
        var state = new DelayedTradeMarketState { SettledThroughDate = new DateOnly(2030, 1, 1) };
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 9, 59, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeFalse("11:59 Paris");
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeTrue("12:00 Paris");
        state.LastRecheckDate = new DateOnly(2026, 9, 15);
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeFalse();
        Plan(Paris, ParisZone, new DateTime(2026, 9, 19, 10, 0, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeFalse("Saturday");
    }

    // The first tick after a restart past the recheck time finds both due; the settle spends the day's recheck, so it
    // must re-derive, or a session marked by an older release (before the funds file was read) would keep that read.
    [Fact]
    public void ARestartPastTheRecheckTime_SettlesWithARederive()
    {
        var restart = new DelayedTradeMarketState();
        var plan = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 11, 0, 0, DateTimeKind.Utc),
            restart
        );
        plan.Settle.Should().BeTrue();
        plan.Recheck.Should().BeTrue();
        plan.Rederive.Should().BeTrue();

        var beforeTheRecheck = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 2, 0, 0, DateTimeKind.Utc),
            new DelayedTradeMarketState()
        );
        beforeTheRecheck.Settle.Should().BeTrue();
        beforeTheRecheck.Rederive.Should().BeFalse("a settle alone derives only what is unmarked");
    }

    // A session settled without one of its files leaves the market where it was, so the hourly settle runs again
    // until the file reads.
    [Fact]
    public void SettledThrough_APartialSession_SettlesNothingYet()
    {
        var target = new DateOnly(2026, 9, 14);
        DelayedTradeSchedule
            .SettledThrough(new DateOnly(2026, 9, 11), target, target, false, sessionWhole: false)
            .Should()
            .Be(new DateOnly(2026, 9, 11));
        DelayedTradeSchedule
            .SettledThrough(null, target, target, false, sessionWhole: false)
            .Should()
            .BeNull();
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = DelayedTradeSchedule.SettledThrough(
                null,
                target,
                target,
                false,
                sessionWhole: false
            ),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 1, 0, 0, DateTimeKind.Utc),
        };
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 2, 0, 0, DateTimeKind.Utc), state)
            .Settle.Should()
            .BeTrue();
    }

    [Fact]
    public void Recheck_CanBeDisabled()
    {
        var options = new DelayedTradeScraperOptions { RecheckMinutesAfterOpen = 0 };
        var state = new DelayedTradeMarketState { SettledThroughDate = new DateOnly(2030, 1, 1) };
        DelayedTradeSchedule
            .Plan(
                Paris,
                ParisZone,
                new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc),
                options,
                state
            )
            .Recheck.Should()
            .BeFalse();
    }

    // Deutsche Börse publishes a part a minute: the poll runs from two hours before the 09:00 open, every two
    // minutes, to thirty minutes after the 17:35 auction, and a session's parts are never re-read by a recheck.
    [Theory]
    [InlineData(5, 59, false)]
    [InlineData(6, 0, true)]
    [InlineData(12, 0, true)]
    [InlineData(17, 5, true)]
    [InlineData(17, 6, false)]
    public void APartsVenue_IsPolledFromTwoHoursBeforeTheOpen(int hour, int minute, bool expected)
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var utc = new DateTime(2026, 12, 7, hour, minute, 0, DateTimeKind.Utc);
        var state = new DelayedTradeMarketState { SettledThroughDate = new DateOnly(2030, 1, 1) };

        var plan = DelayedTradeSchedule.Plan(xetra, zone, utc, Options, state, readsParts: true);

        plan.Intraday.Should().Be(expected);
        plan.Recheck.Should().BeFalse();
    }

    [Fact]
    public void APartsVenue_IsPolledEveryTwoMinutes()
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var now = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastIntradayPollUtc = now.AddMinutes(-1),
        };

        DelayedTradeSchedule
            .Plan(xetra, zone, now, Options, state, readsParts: true)
            .Intraday.Should()
            .BeFalse();
        state.LastIntradayPollUtc = now.AddMinutes(-2);
        DelayedTradeSchedule
            .Plan(xetra, zone, now, Options, state, readsParts: true)
            .Intraday.Should()
            .BeTrue();
        DelayedTradeSchedule
            .Plan(xetra, zone, now, Options, state)
            .Intraday.Should()
            .BeFalse("a file venue waits 15");
    }

    [Fact]
    public void FallbackDue_FiresAtNextCalendarDaySessionOpen_IncludingSaturdayForFriday()
    {
        // Paris SessionOpen is 09:00 local; Lisbon SessionOpen is 08:00 local.
        var friday = new DateOnly(2026, 9, 18);
        DelayedTradeSchedule
            .FallbackDue(
                friday,
                new DateOnly(2026, 9, 17),
                new DateTime(2026, 9, 19, 8, 59, 0),
                Paris
            )
            .Should()
            .BeFalse();
        DelayedTradeSchedule
            .FallbackDue(
                friday,
                new DateOnly(2026, 9, 17),
                new DateTime(2026, 9, 19, 9, 0, 0),
                Paris
            )
            .Should()
            .BeTrue("Saturday at SessionOpen for Friday's session");

        var monday = new DateOnly(2026, 9, 14);
        DelayedTradeSchedule
            .FallbackDue(monday, null, new DateTime(2026, 9, 15, 7, 59, 0), Lisbon)
            .Should()
            .BeFalse();
        DelayedTradeSchedule
            .FallbackDue(monday, null, new DateTime(2026, 9, 15, 8, 0, 0), Lisbon)
            .Should()
            .BeTrue("next local calendar day at Lisbon 08:00 SessionOpen");
    }

    [Fact]
    public void FallbackDue_FiresImmediatelyWithZeroGrace_WhenVenueSkipsPastOwedSession()
    {
        var owed = new DateOnly(2026, 12, 24);
        DelayedTradeSchedule
            .FallbackDue(
                owed,
                servedSession: new DateOnly(2026, 12, 28),
                localNow: new DateTime(2026, 12, 24, 23, 0, 0),
                Paris
            )
            .Should()
            .BeTrue("servedSession > owedSession skips grace");
    }

    [Fact]
    public void Plan_DueFallbackDeadline_TriggersSettleImmediatelyWithoutWaitingSettlePollMinutes()
    {
        // Paris in September is UTC+2: 08:30 local = 06:30 UTC, 09:00 local = 07:00 UTC.
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 11),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 6, 30, 0, DateTimeKind.Utc),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            ClosingPollResolvedDate = new DateOnly(2026, 9, 15),
        };
        state.OwedSessions.Add(new DateOnly(2026, 9, 14));

        // 08:59 local: only 29m since 08:30 and before 09:00 deadline.
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 6, 59, 0, DateTimeKind.Utc), state)
            .Settle.Should()
            .BeFalse();

        // 09:00 local: deadline crossed -> triggers Settle immediately (not waiting until 09:30).
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 7, 0, 0, DateTimeKind.Utc), state)
            .Settle.Should()
            .BeTrue();

        // Once attempted at 09:00 local, does not re-trigger every minute if the session stays owed (lost file).
        state.LastSettleAttemptUtc = new DateTime(2026, 9, 15, 7, 0, 0, DateTimeKind.Utc);
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 7, 1, 0, DateTimeKind.Utc), state)
            .Settle.Should()
            .BeFalse();
    }

    [Fact]
    public void Plan_UnspentRecheckAfterException_RetriesOnSettlePollMinutesNotEveryMinute()
    {
        // Paris in September (UTC+2): 12:00 local = 10:00 UTC.
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc),
            LastRecheckDate = null,
            ClosingPollResolvedDate = new DateOnly(2026, 9, 15),
        };

        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 10, 1, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeFalse("waits SettlePollMinutes after a failed recheck");
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 11, 0, 0, DateTimeKind.Utc), state)
            .Recheck.Should()
            .BeTrue("retries after SettlePollMinutes");
    }

    [Fact]
    public void Plan_FallbackNewestMarker_TriggersOneLateAuthoritativeCheckAfterNextDayClosingPoll()
    {
        // Monday 2026-09-14 settled from fallback; Tuesday 2026-09-15 Paris CompletionTime = 17:51 local (15:51 UTC).
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 14),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc),
            ClosingPollResolvedDate = null,
            NewestMarkerFallbackDate = new DateOnly(2026, 9, 14),
        };

        // Even past CompletionTime, lateAuthoritativeCheck waits until the day's closing poll has resolved.
        var beforeClosingPollResolved = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 15, 52, 0, DateTimeKind.Utc),
            state
        );
        beforeClosingPollResolved.Intraday.Should().BeTrue();
        beforeClosingPollResolved.LateAuthoritativeCheck.Should().BeFalse();
        beforeClosingPollResolved.Settle.Should().BeFalse();

        state.ClosingPollResolvedDate = new DateOnly(2026, 9, 15);
        var beforeCompletion = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 15, 51, 0, DateTimeKind.Utc),
            state
        );
        beforeCompletion.LateAuthoritativeCheck.Should().BeFalse();
        beforeCompletion.Settle.Should().BeFalse();

        var afterCompletion = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 15, 52, 0, DateTimeKind.Utc),
            state
        );
        afterCompletion.LateAuthoritativeCheck.Should().BeTrue();
        afterCompletion.Settle.Should().BeTrue();
        afterCompletion.Rederive.Should().BeFalse();

        state.LastLateAuthoritativeCheckDate = new DateOnly(2026, 9, 15);
        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 16, 30, 0, DateTimeKind.Utc), state)
            .LateAuthoritativeCheck.Should()
            .BeFalse();

        // Never probes on a weekend (Saturday 2026-09-19 after Friday 2026-09-18 fallback).
        var weekendState = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 18),
            NewestMarkerFallbackDate = new DateOnly(2026, 9, 18),
            ClosingPollResolvedDate = new DateOnly(2026, 9, 19),
        };
        Plan(Paris, ParisZone, new DateTime(2026, 9, 19, 16, 0, 0, DateTimeKind.Utc), weekendState)
            .LateAuthoritativeCheck.Should()
            .BeFalse("no weekend probe");
    }

    [Fact]
    public void Plan_RefusedKeptFallbackRetry_SchedulesRetryKeptFallbackWithoutVenueSettle()
    {
        // Older session 2026-09-11 was skipped and its disk fallback was refused at 09:00 local (07:00 UTC);
        // target 2026-09-14 is already settled through. One hour later (08:00 UTC), RetryKeptFallback is due
        // without triggering a venue Settle fetch.
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 14),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 7, 0, 0, DateTimeKind.Utc),
            ClosingPollResolvedDate = new DateOnly(2026, 9, 15),
        };
        state.OwedSessions.Add(new DateOnly(2026, 9, 11));
        state.KeptOwedSessions.Add(new DateOnly(2026, 9, 11));

        var tooSoon = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 7, 30, 0, DateTimeKind.Utc),
            state
        );
        tooSoon.RetryKeptFallback.Should().BeFalse();
        tooSoon.Settle.Should().BeFalse();

        var due = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc),
            state
        );
        due.RetryKeptFallback.Should().BeTrue();
        due.Settle.Should().BeFalse("disk retry must not fetch PreviousSession from the venue");
        due.Recheck.Should().BeFalse();
    }

    [Fact]
    public void Plan_PendingGapWork_IsRetriedHourlyWithoutVenueSettle()
    {
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 14),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 7, 0, 0, DateTimeKind.Utc),
            ClosingPollResolvedDate = new DateOnly(2026, 9, 15),
            GapWorkPending = true,
        };

        Plan(Paris, ParisZone, new DateTime(2026, 9, 15, 7, 30, 0, DateTimeKind.Utc), state)
            .RetryKeptFallback.Should()
            .BeFalse();
        var due = Plan(
            Paris,
            ParisZone,
            new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc),
            state
        );
        due.RetryKeptFallback.Should().BeTrue();
        due.Settle.Should().BeFalse();
    }

    [Theory]
    [InlineData(22, 44, 22, 37, false)] // 23:44 Lisbon: only the cadence decides, and it is not due
    [InlineData(22, 45, 22, 37, true)] // 23:45: the day's last chance does not wait for the cadence
    [InlineData(22, 59, 22, 46, false)] // it was taken at 23:46 and runs once
    public void ClosingPoll_StillMissing_IsAskedOnceMoreBeforeMidnight(
        int hour,
        int minute,
        int lastHour,
        int lastMinute,
        bool expected
    )
    {
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastIntradayPollUtc = new DateTime(
                2026,
                9,
                15,
                lastHour,
                lastMinute,
                0,
                DateTimeKind.Utc
            ),
        };
        var now = new DateTime(2026, 9, 15, hour, minute, 0, DateTimeKind.Utc);

        Plan(Lisbon, LisbonZone, now, state).Intraday.Should().Be(expected);

        state.ClosingPollResolvedDate = new DateOnly(2026, 9, 15);
        Plan(Lisbon, LisbonZone, now, state).Intraday.Should().BeFalse("the day is resolved");
    }

    [Fact]
    public void Plan_LateAuthoritativeCheck_DoesNotWaitForAClosingFileThatStaysUnreadable()
    {
        // Paris, whose final refresh is due from 18:05 local (16:05 UTC) and was tried in vain.
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 14),
            LastRecheckDate = new DateOnly(2026, 9, 15),
            LastSettleAttemptUtc = new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc),
            LastIntradayPollUtc = new DateTime(2026, 9, 15, 15, 55, 0, DateTimeKind.Utc),
            NewestMarkerFallbackDate = new DateOnly(2026, 9, 14),
        };
        var now = new DateTime(2026, 9, 15, 16, 11, 0, DateTimeKind.Utc);
        Plan(Paris, ParisZone, now, state).LateAuthoritativeCheck.Should().BeFalse();

        state.LastIntradayPollUtc = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);
        Plan(Paris, ParisZone, now, state).LateAuthoritativeCheck.Should().BeTrue();
    }

    [Fact]
    public void Plan_PendingDeliveries_AreRetriedHourlyWithoutVenueSettle()
    {
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2030, 1, 1),
            LastRecheckDate = new DateOnly(2026, 9, 19),
            LastDeliveryAttemptUtc = new DateTime(2026, 9, 19, 7, 0, 0, DateTimeKind.Utc),
            DeliveriesPending = true,
        };
        var saturday = new DateTime(2026, 9, 19, 7, 59, 0, DateTimeKind.Utc);
        Plan(Paris, ParisZone, saturday, state).IsEmpty.Should().BeTrue();

        var due = Plan(Paris, ParisZone, saturday.AddMinutes(1), state);
        due.RetryDeliveries.Should().BeTrue();
        due.Settle.Should().BeFalse();
        due.Recheck.Should().BeFalse();

        state.DeliveriesPending = false;
        Plan(Paris, ParisZone, saturday.AddHours(3), state).IsEmpty.Should().BeTrue();
    }
}
