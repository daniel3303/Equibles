using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

public class CompanySyncServiceCoverNameResolutionTests
{
    private static IssuerCoverNameChange Rename(
        string former,
        string current,
        DateOnly? eventDate = null,
        DateOnly? filedDate = null,
        string accession = "0001193125-26-493784"
    ) =>
        new()
        {
            Form = DocumentType.EightK,
            FiledDate = filedDate ?? new DateOnly(2026, 12, 11),
            EventDate = eventDate ?? new DateOnly(2026, 12, 9),
            AccessionNumber = accession,
            FormerName = former,
            RegistrantName = current,
        };

    [Fact]
    public void ResolveEffectiveName_SecDirectoryStillListsFormerName_AppliesCoverName()
    {
        var (name, fromCover) = CompanySyncService.ResolveEffectiveName(
            "ODYSSEY MARINE EXPLORATION INC",
            Rename("Odyssey Marine Exploration, Inc.", "AMERICAN OCEAN MINERALS CORPORATION")
        );

        name.Should().Be("American Ocean Minerals Corporation");
        fromCover.Should().BeTrue();
    }

    [Fact]
    public void ResolveEffectiveName_EdgarUpdatedToNewName_LetsDirectoryStand()
    {
        var (name, fromCover) = CompanySyncService.ResolveEffectiveName(
            "AMERICAN OCEAN MINERALS CORPORATION",
            Rename("Odyssey Marine Exploration, Inc.", "AMERICAN OCEAN MINERALS CORPORATION")
        );

        name.Should().Be("American Ocean Minerals Corporation");
        fromCover.Should().BeFalse();
    }

    [Fact]
    public void ResolveEffectiveName_LaterLegitimateDirectoryRename_IsPermitted()
    {
        var (name, fromCover) = CompanySyncService.ResolveEffectiveName(
            "PACIFIC DEEP SEA CORP",
            Rename("Odyssey Marine Exploration, Inc.", "AMERICAN OCEAN MINERALS CORPORATION")
        );

        name.Should().Be("Pacific Deep Sea Corp");
        fromCover.Should().BeFalse();
    }

    [Fact]
    public void ResolveEffectiveName_FormerLineWasAnAddressNotCurrentSecName_IgnoresCover()
    {
        var (name, fromCover) = CompanySyncService.ResolveEffectiveName(
            "ODYSSEY MARINE EXPLORATION INC",
            Rename("205 S. Hoover Blvd., Tampa, FL 33609", "AMERICAN OCEAN MINERALS CORPORATION")
        );

        name.Should().Be("Odyssey Marine Exploration Inc");
        fromCover.Should().BeFalse();
    }

    [Fact]
    public void ResolveEffectiveName_ChainedRenamesWhileDirectoryStillAtFirst_ResolvesToLatest()
    {
        var changes = new[]
        {
            Rename(
                "Alpha Corp.",
                "BETA HOLDINGS INC",
                new DateOnly(2026, 11, 1),
                new DateOnly(2026, 11, 3),
                "0001193125-26-100001"
            ),
            Rename(
                "Beta Holdings, Inc.",
                "GAMMA RESOURCES CORPORATION",
                new DateOnly(2026, 12, 9),
                new DateOnly(2026, 12, 11),
                "0001193125-26-200001"
            ),
        };

        var (nameFromA, fromCoverA) = CompanySyncService.ResolveEffectiveName(
            "ALPHA CORP",
            changes
        );
        nameFromA.Should().Be("Gamma Resources Corporation");
        fromCoverA.Should().BeTrue();

        var (nameFromB, fromCoverB) = CompanySyncService.ResolveEffectiveName(
            "BETA HOLDINGS INC",
            changes
        );
        nameFromB.Should().Be("Gamma Resources Corporation");
        fromCoverB.Should().BeTrue();

        // A newer unrelated directory name D stands untouched.
        var (nameFromD, fromCoverD) = CompanySyncService.ResolveEffectiveName(
            "DELTA VENTURES CORP",
            changes
        );
        nameFromD.Should().Be("Delta Ventures Corp");
        fromCoverD.Should().BeFalse();
    }

    [Fact]
    public void ResolveEffectiveName_Amended8KCorrectingSameRename_UsesLatestAmendment()
    {
        var changes = new[]
        {
            Rename(
                "Old Name Inc.",
                "NEW NAME TYPO CORP",
                new DateOnly(2026, 12, 9),
                new DateOnly(2026, 12, 11),
                "0001193125-26-493784"
            ),
            Rename(
                "Old Name Inc.",
                "NEW NAME CORRECT CORP",
                new DateOnly(2026, 12, 9),
                new DateOnly(2026, 12, 12),
                "0001193125-26-493999"
            ),
        };

        var (name, fromCover) = CompanySyncService.ResolveEffectiveName("OLD NAME INC", changes);

        name.Should().Be("New Name Correct Corp");
        fromCover.Should().BeTrue();
    }
}
