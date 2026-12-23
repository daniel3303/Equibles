using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;

namespace Equibles.UnitTests.InsiderTrading;

// Amendment pairing across a holder-to-issuer move: an amendment and an original pair only when
// the original was filed no later than the amendment, inside the indexing-shift window.
public class InsiderTransactionPairingCounterpartTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid IssuerId = Guid.NewGuid();
    private static readonly DateOnly StatedOriginal = new(2026, 9, 16);

    private static InsiderTransaction Row(DateOnly filed, DateOnly? amends) =>
        new()
        {
            InsiderOwnerId = OwnerId,
            EquityIssuerId = IssuerId,
            FilingForm = InsiderOwnershipForm.Form4,
            TransactionCode = TransactionCode.Sale,
            SecurityTitle = "Common Stock",
            Shares = 100,
            FilingDate = filed,
            IsAmendment = amends != null,
            OriginalFilingDate = amends,
        };

    private static bool Pairs(InsiderTransaction stored, DateOnly filed, DateOnly? amends) =>
        InsiderTransactionRepository
            .PairingCounterpart(
                OwnerId,
                IssuerId,
                InsiderOwnershipForm.Form4,
                filed,
                amends,
                dateShiftToleranceDays: 4
            )
            .Compile()(stored);

    [Theory]
    [InlineData(16, true)]
    [InlineData(18, false)]
    public void PairingCounterpart_ArrivingAmendment_PairsOnlyAnOriginalFiledNoLater(
        int originalFiledOn,
        bool pairs
    )
    {
        var original = Row(new DateOnly(2026, 9, originalFiledOn), amends: null);

        Pairs(original, filed: new DateOnly(2026, 9, 16), amends: StatedOriginal)
            .Should()
            .Be(pairs);
    }

    [Theory]
    [InlineData(18, true)]
    [InlineData(16, false)]
    public void PairingCounterpart_ArrivingOriginal_PairsOnlyAnAmendmentFiledNoEarlier(
        int amendmentFiledOn,
        bool pairs
    )
    {
        var amendment = Row(new DateOnly(2026, 9, amendmentFiledOn), amends: StatedOriginal);

        Pairs(amendment, filed: new DateOnly(2026, 9, 18), amends: null).Should().Be(pairs);
    }
}
