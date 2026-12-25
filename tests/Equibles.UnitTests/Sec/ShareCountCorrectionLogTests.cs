using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.TestSupport;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class ShareCountCorrectionLogTests
{
    private const long Cover = 31_012_335;
    private const long Corrected = 25_955_564;

    [Theory]
    [InlineData(Cover, Corrected, 1)]
    [InlineData(Corrected, Corrected, 0)] // the count was stored before
    [InlineData(Cover, 25_900_000, 0)] // another source's count was stored instead
    public async Task LogNewCorrection_LeavesALineOnlyForACorrectedCountThatWasStoredNow(
        long sharesBefore,
        long sharesAfter,
        int lines
    )
    {
        var provider = Substitute.For<ISharesOutstandingProvider>();
        provider
            .GetNewlyCorrectedShares(
                Arg.Any<EquityIssuer>(),
                Arg.Any<long>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new CurrentSharesOutstanding(
                    Corrected,
                    new DateOnly(2026, 11, 25),
                    new DateOnly(2026, 11, 30),
                    SharesOutstandingSourceKind.PeriodicCover
                )
                {
                    Correction = new(
                        ShareCountCorrectionReason.OwnShares,
                        CoverShares: Cover,
                        MovedShares: Cover - Corrected,
                        Shares: Corrected
                    ),
                }
            );
        var logger = Substitute.For<ILogger>();

        await provider.LogNewCorrection(
            logger,
            EquityIssuerSeed.Create(Ticker: "ESE"),
            sharesBefore,
            sharesAfter
        );

        Lines(logger).Should().HaveCount(lines);
    }

    [Theory]
    [InlineData(Corrected, 0, true, false, "is unproven since filing 27-1")] // it begins
    [InlineData(0, 0, true, true, null)] // it lasts
    [InlineData(0, Corrected, false, true, "is known again by filing 27-1")] // it ends
    [InlineData(0, Corrected, false, false, null)] // a first count
    [InlineData(Cover, 0, false, false, null)] // cleared for another reason
    public async Task LogNewCorrection_LeavesALineWhenACountBecomesUnprovenAndWhenThatEnds(
        long sharesBefore,
        long sharesAfter,
        bool isUnproven,
        bool wasUnproven,
        string line
    )
    {
        var unproven = new CurrentSharesOutstanding(
            0,
            new DateOnly(2027, 2, 3),
            new DateOnly(2027, 2, 8),
            SharesOutstandingSourceKind.PeriodicCover
        )
        {
            AccessionNumber = "27-1",
            Unproven = new(
                ShareCountCorrectionReason.OwnShares,
                CoverShares: Cover,
                MovedShares: Cover - Corrected,
                ProvenAsOf: new DateOnly(2026, 11, 25)
            ),
        };
        var known = unproven with { Shares = Corrected, Unproven = null };
        var provider = Substitute.For<ISharesOutstandingProvider>();
        provider
            .GetCurrentSharesEvidence(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(isUnproven ? unproven : known);
        provider
            .GetSharesEvidenceBeforeNewestReport(
                Arg.Any<EquityIssuer>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(wasUnproven ? unproven : known);
        var logger = Substitute.For<ILogger>();

        await provider.LogNewCorrection(
            logger,
            EquityIssuerSeed.Create(Ticker: "ESE"),
            sharesBefore,
            sharesAfter
        );

        if (line == null)
            Lines(logger).Should().BeEmpty();
        else
            Lines(logger).Should().ContainSingle().Which.Should().Contain(line);
    }

    private static List<string> Lines(ILogger logger) =>
        logger
            .ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(call => call is [LogLevel.Warning, ..])
            .Select(call => call[2].ToString())
            .ToList();
}
