using Equibles.Holdings.HostedService.Models;

namespace Equibles.Holdings.HostedService.Services;

internal static class Filing13FZeroPositionEvidence
{
    internal static bool IsOriginal(Parsed13FFiling filing) =>
        !filing.IsAmendment && HasVerifiedZeroQuantities(filing);

    internal static bool IsRestatement(Parsed13FFiling filing) =>
        filing.IsAmendment
        && string.Equals(filing.AmendmentType, "RESTATEMENT", StringComparison.OrdinalIgnoreCase)
        && HasVerifiedZeroQuantities(filing);

    // Declared tableEntryTotal 0 with placeholder rows is a restatement-only empty-book shape.
    // The matching-totals path stays CUSIP-agnostic; this exception requires the exact all-zero
    // identifier and never reads issuer-name text. Callers that have not yet marked the envelope
    // verified still use the same row and cover checks.
    internal static bool IsDeclaredZeroPlaceholderRestatement(Parsed13FFiling filing) =>
        filing.IsAmendment
        && string.Equals(filing.AmendmentType, "RESTATEMENT", StringComparison.OrdinalIgnoreCase)
        && !filing.ConfidentialOmitted
        && filing.ReportType == "13F HOLDINGS REPORT"
        && filing.OtherIncludedManagersCount == 0
        && filing.OtherManagers.Count == 0
        && filing.CoverPageOtherManagers.Count == 0
        && filing.Holdings.Count > 0
        && filing.TableEntryTotal == 0
        && filing.TableValueTotal == 0
        && filing.Holdings.All(h =>
            h.Cusip == "000000000"
            && h.HasExplicitZeroQuantities
            && string.IsNullOrWhiteSpace(h.PutCall)
            && string.IsNullOrWhiteSpace(h.OtherManagers)
        );

    private static bool HasVerifiedZeroQuantities(Parsed13FFiling filing) =>
        filing.CompleteSubmissionVerified
        && (
            (
                !filing.ConfidentialOmitted
                && filing.ReportType == "13F HOLDINGS REPORT"
                && filing.OtherIncludedManagersCount == 0
                && filing.OtherManagers.Count == 0
                && filing.CoverPageOtherManagers.Count == 0
                && filing.Holdings.Count > 0
                && filing.TableEntryTotal == filing.Holdings.Count
                && filing.TableValueTotal == 0
                && filing.Holdings.All(h =>
                    h.HasExplicitZeroQuantities && string.IsNullOrWhiteSpace(h.OtherManagers)
                )
            ) || IsDeclaredZeroPlaceholderRestatement(filing)
        );
}
