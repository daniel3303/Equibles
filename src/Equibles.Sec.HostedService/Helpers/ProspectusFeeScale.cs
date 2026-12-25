using Equibles.Sec.HostedService.Models;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Finds fee tables where the filer tagged a percentage as a fraction: 0.65 for 0.65%, which reads as
/// 65%. Nothing in the filing says which line is right, so the table is never rescaled.
/// </summary>
internal static class ProspectusFeeScale
{
    // Across every table filed from July 2025 to November 2026, the highest management fee on the
    // right scale was 3.5% and the lowest on the wrong one read 5%.
    private const decimal ManagementFeeLimit = 0.05m;

    // Funds of business development companies do state totals up to 14%.
    private const decimal PaidExpensesLimit = 0.2m;

    // Every line is rounded to 0.01%, so a part may exceed the whole by one step.
    private const decimal RoundingStep = 0.0001m;

    // Rounded gross, waiver and net lines can drift by two steps across a sum.
    private const decimal WaiverRoundingTolerance = 2 * RoundingStep;

    internal static bool IsImplausible(ProspectusFeeData fee) =>
        fee.ManagementFee >= ManagementFeeLimit
        || (fee.NetExpenses ?? fee.TotalExpenses) >= PaidExpensesLimit
        || fee.TotalExpenses < 0
        || fee.NetExpenses < 0
        || IsAboveTotal(fee.ManagementFee, fee)
        || IsAboveTotal(fee.DistributionFee, fee)
        || IsAboveTotal(fee.NonPlanDistributionFee, fee)
        || IsAboveTotal(fee.OtherExpenses, fee)
        || IsAboveTotal(fee.AcquiredFundFees, fee)
        || HasInconsistentWaiver(fee);

    private static bool IsAboveTotal(decimal? part, ProspectusFeeData fee) =>
        part > fee.TotalExpenses + RoundingStep;

    private static bool HasInconsistentWaiver(ProspectusFeeData fee)
    {
        if (fee.FeeWaiver is not { } waiver)
            return fee.NetExpenses > fee.TotalExpenses + RoundingStep;
        if (fee.TotalExpenses is not { } total)
            return Math.Abs(waiver) >= PaidExpensesLimit;
        if (fee.NetExpenses is not { } net)
            return Math.Abs(waiver) > total + RoundingStep;
        return waiver <= 0
            ? Math.Abs(total + waiver - net) > WaiverRoundingTolerance
            : Math.Abs(total - waiver - net) > WaiverRoundingTolerance
                && Math.Abs(total + waiver - net) > WaiverRoundingTolerance;
    }
}
