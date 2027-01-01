using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Each test of <see cref="OneForOneContinuityRule"/> on one number, with the figures behind it.</summary>
public sealed record OneForOneContinuity
{
    public required UnrecordedVerdict Baseline { get; init; }

    /// <summary>The class of the number (<see cref="CusipClassKey"/>); null when it is not known in full.</summary>
    public string OldClassKey { get; init; }

    public OneForOneTestResult Predecessor { get; init; }

    public required NamedPredecessor Named { get; init; }

    public bool IsStatedByAnother { get; init; }

    public OneForOneTestResult MarketExit { get; init; }

    public DateOnly? ExitOn { get; init; }

    public DateOnly LastSeenOn { get; init; }

    public OneForOneTestResult OwnNumbers { get; init; }

    public string OwnCusipEnded { get; init; }

    public DateOnly? OwnCusipEndedOn { get; init; }

    public OneForOneTestResult Solvency { get; init; }

    public DateOnly? BankruptcyOn { get; init; }

    public OneForOneTestResult Holders { get; init; }

    /// <summary>What the holders were read as; null while they are unread.</summary>
    public UnrecordedHolders HoldersRead { get; init; }

    public OneForOneTestResult LatePositions { get; init; }

    public required LateCusipSequence Late { get; init; }

    public OneForOneTestResult Exchange { get; init; }

    public int VerifiedFilings { get; init; }

    public int ContraryFilings { get; init; }

    public int UnreadableFilings { get; init; }

    /// <summary>The CIKs whose filing list is not read far enough for a test.</summary>
    public IReadOnlySet<string> FilingListsNeeded { get; init; } = new HashSet<string>();

    public OneForOneOutcome Outcome =>
        new[]
        {
            Predecessor,
            MarketExit,
            OwnNumbers,
            Solvency,
            Holders,
            LatePositions,
            Exchange,
        }.All(result => result == OneForOneTestResult.Passed)
            ? OneForOneOutcome.Admit
            : OneForOneOutcome.KeepGap;
}
