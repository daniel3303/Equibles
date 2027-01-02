using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CorporateActions;

public partial class CashDividendPriceCheckTests
{
    private static readonly DateOnly ReviewedExDate = new(2026, 11, 6);
    private static readonly DateTime AppliedAt = new(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
    private const decimal ReviewedAmount = 35.3004m;

    [Fact]
    public async Task RefuseStored_HostProtectsAppliedPayment_KeepsIt()
    {
        await SeedAppliedPayment();
        var checkedPayment = false;
        var hooks = new CashDividendPriceReviewHooks
        {
            AllowRefusal = (listing, row, _) =>
            {
                DbContext.Database.CurrentTransaction.Should().NotBeNull();
                listing.Id.Should().Be(_listing.Id);
                checkedPayment = true;
                return Task.FromResult(row.PriceAdjustmentAppliedTime != AppliedAt);
            },
        };

        (await RefuseAppliedPayment(hooks)).Should().Be(0);

        checkedPayment.Should().BeTrue();
        var stored = (await Stored()).Should().ContainSingle().Subject;
        stored.AmountPerShare.Should().Be(ReviewedAmount);
        stored.PriceAdjustmentAppliedTime.Should().Be(AppliedAt);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(ReviewedAmount);
        (await Refused()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseStored_HookFailsOrCancels_RollsBackRemovalAndHostWrites(bool cancel)
    {
        await SeedAppliedPayment();
        using var cancellation = new CancellationTokenSource();
        var shouldFail = true;
        var leaseHeld = false;
        var writes = 0;
        var hooks = new CashDividendPriceReviewHooks
        {
            AcquireListingLease = (listingId, _) =>
            {
                listingId.Should().Be(_listing.Id);
                DbContext.Database.CurrentTransaction.Should().BeNull();
                leaseHeld.Should().BeFalse();
                leaseHeld = true;
                return Task.FromResult<IAsyncDisposable>(
                    new ListingLease(() =>
                    {
                        DbContext.Database.CurrentTransaction.Should().BeNull();
                        leaseHeld = false;
                    })
                );
            },
            BeforeRefusalCommit = async (listing, removed, token) =>
            {
                leaseHeld.Should().BeTrue();
                DbContext.Database.CurrentTransaction.Should().NotBeNull();
                var row = removed.Should().ContainSingle().Subject;
                row.PriceAdjustmentAppliedTime.Should().Be(AppliedAt);
                row.PriceAdjustmentAppliedAmountPerShare.Should().Be(ReviewedAmount);
                DbContext.AddRange(
                    new CorporateActionPriceReconciliationCursor
                    {
                        Name = $"review-delete-{row.Id}",
                        LastEquityListingId = listing.Id,
                    },
                    new CorporateActionPriceReconciliationCursor
                    {
                        Name = $"review-reprice-{row.Id}",
                        LastEquityListingId = listing.Id,
                    }
                );
                writes++;
                if (!shouldFail)
                    return;

                await DbContext.SaveChangesAsync(token);
                (await Stored()).Should().BeEmpty();
                (await Refused()).Should().ContainSingle();
                (await HostWrites()).Should().HaveCount(2);
                if (cancel)
                    cancellation.Cancel();
                else
                    throw new InvalidOperationException("Could not stage host work.");
            },
        };

        var refuse = () => RefuseAppliedPayment(hooks, cancellation.Token);
        if (cancel)
            await refuse.Should().ThrowAsync<OperationCanceledException>();
        else
            await refuse
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("Could not stage host work.");
        leaseHeld.Should().BeFalse();

        await DbContext.SaveChangesAsync();
        (await Stored())
            .Should()
            .ContainSingle()
            .Which.PriceAdjustmentAppliedTime.Should()
            .Be(AppliedAt);
        (await Refused()).Should().BeEmpty();
        (await HostWrites()).Should().BeEmpty();

        shouldFail = false;
        (await RefuseAppliedPayment(hooks)).Should().Be(1);
        (await RefuseAppliedPayment(hooks)).Should().Be(0);
        writes.Should().Be(2);
        leaseHeld.Should().BeFalse();
        (await Stored()).Should().BeEmpty();
        (await Refused()).Should().ContainSingle().Which.PreviousClose.Should().Be(33.60m);
        (await HostWrites()).Should().HaveCount(2);
    }

    [Fact]
    public async Task RestoreAllowed_HostVeto_KeepsRefusedEvidenceAndExistingPayment()
    {
        await SeedAppliedPayment();
        (await Review().RefuseStored(ReviewedExDate, ReviewedExDate)).Should().Be(1);
        var evidence = (await Refused()).Should().ContainSingle().Subject;
        await RestateCloses(2m);
        await Store("2026-11-06", 0.30m);

        var calls = 0;
        var allowRestore = false;
        var leaseHeld = false;
        var hooks = new CashDividendPriceReviewHooks
        {
            AcquireListingLease = (listingId, _) =>
            {
                listingId.Should().Be(_listing.Id);
                DbContext.Database.CurrentTransaction.Should().BeNull();
                leaseHeld = true;
                return Task.FromResult<IAsyncDisposable>(
                    new ListingLease(() =>
                    {
                        DbContext.Database.CurrentTransaction.Should().BeNull();
                        leaseHeld = false;
                    })
                );
            },
            RestoreAdmission = (listing, source) =>
                (held, stated, _) =>
                {
                    leaseHeld.Should().BeTrue();
                    DbContext.Database.CurrentTransaction.Should().NotBeNull();
                    listing.Id.Should().Be(_listing.Id);
                    source.Should().Be(CashDividendSource.ChartFeed);
                    held.Should().ContainSingle().Which.AmountPerShare.Should().Be(0.30m);
                    stated
                        .Should()
                        .ContainSingle()
                        .Which.AmountPerShare.Should()
                        .Be(ReviewedAmount);
                    calls++;
                    return Task.FromResult(allowRestore ? stated : []);
                },
        };

        (await Review().RestoreAllowed(hooks, default)).Should().Be(0);
        leaseHeld.Should().BeFalse();
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(0.30m);
        (await Refused())
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                evidence,
                options => options.Excluding(row => row.Listing).Excluding(row => row.Issuer)
            );

        allowRestore = true;
        (await Review().RestoreAllowed(hooks, default)).Should().Be(1);
        (await Review().RestoreAllowed(hooks, default)).Should().Be(0);
        calls.Should().Be(2);
        leaseHeld.Should().BeFalse();
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(ReviewedAmount);
        (await Refused()).Should().BeEmpty();
    }

    [Fact]
    public async Task RestoreAllowed_VetoedSource_KeepsItsEvidenceWhenAnotherSourceIsAdmitted()
    {
        await SeedAppliedPayment();
        (await Review().RefuseStored(ReviewedExDate, ReviewedExDate)).Should().Be(1);
        var evidence = (await Refused()).Should().ContainSingle().Subject;
        DbContext.Add(
            new CashDividendRefusal
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _listing.Id,
                Currency = "USD",
                ExDate = ReviewedExDate,
                AmountPerShare = ReviewedAmount,
                Source = CashDividendSource.External,
                PreviousClose = evidence.PreviousClose,
                PreviousCloseDate = evidence.PreviousCloseDate,
                Reason = evidence.Reason,
            }
        );
        await DbContext.SaveChangesAsync();
        var hooks = new CashDividendPriceReviewHooks
        {
            RestoreAdmission = (_, source) =>
                source == CashDividendSource.ChartFeed
                    ? (_, _, _) => Task.FromResult<IReadOnlyCollection<CapturedDividend>>([])
                    : null,
        };

        (await Review().RestoreAllowed(hooks, default)).Should().Be(0);
        (await Stored()).Should().BeEmpty();
        (await Refused()).Should().HaveCount(2);

        await RestateCloses(2m);
        (await Review().RestoreAllowed(hooks, default)).Should().Be(1);
        (await Stored())
            .Should()
            .ContainSingle()
            .Which.Source.Should()
            .Be(CashDividendSource.External);
        (await Refused())
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                evidence,
                options => options.Excluding(row => row.Listing).Excluding(row => row.Issuer)
            );

        (await Review().RestoreAllowed()).Should().Be(1);
        (await Review().RestoreAllowed()).Should().Be(0);
        (await Stored())
            .Should()
            .ContainSingle()
            .Which.Source.Should()
            .Be(CashDividendSource.ChartFeed);
        (await Refused()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreAllowed_LeaseUnavailableOrCancelled_KeepsRefusedEvidence(bool cancel)
    {
        await SeedAppliedPayment();
        (await Review().RefuseStored(ReviewedExDate, ReviewedExDate)).Should().Be(1);
        await RestateCloses(2m);
        using var cancellation = new CancellationTokenSource();
        var hooks = new CashDividendPriceReviewHooks
        {
            AcquireListingLease = (listingId, token) =>
            {
                listingId.Should().Be(_listing.Id);
                token.Should().Be(cancellation.Token);
                DbContext.Database.CurrentTransaction.Should().BeNull();
                if (cancel)
                    cancellation.Cancel();
                return Task.FromResult<IAsyncDisposable>(null);
            },
        };

        if (cancel)
        {
            var restore = () => Review().RestoreAllowed(hooks, cancellation.Token);
            await restore.Should().ThrowAsync<OperationCanceledException>();
        }
        else
            (await Review().RestoreAllowed(hooks, cancellation.Token)).Should().Be(0);

        (await Stored()).Should().BeEmpty();
        (await Refused()).Should().ContainSingle();
    }

    private async Task SeedAppliedPayment()
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 33.60m, 2900), ("2026-11-06", 35.35m, 19600));
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _listing.Id,
                Currency = "USD",
                ExDate = ReviewedExDate,
                AmountPerShare = ReviewedAmount,
                Source = CashDividendSource.ChartFeed,
                PriceAdjustmentAppliedTime = AppliedAt,
                PriceAdjustmentAppliedAmountPerShare = ReviewedAmount,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private Task<int> RefuseAppliedPayment(
        CashDividendPriceReviewHooks hooks,
        CancellationToken cancellationToken = default
    ) => Review().RefuseStored(ReviewedExDate, ReviewedExDate, hooks, cancellationToken);

    private Task<List<CorporateActionPriceReconciliationCursor>> HostWrites() =>
        DbContext
            .Set<CorporateActionPriceReconciliationCursor>()
            .AsNoTracking()
            .Where(row => row.LastEquityListingId == _listing.Id)
            .ToListAsync();

    private sealed class ListingLease(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            release();
            return ValueTask.CompletedTask;
        }
    }
}
