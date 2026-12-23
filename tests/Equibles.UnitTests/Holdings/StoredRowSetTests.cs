using Equibles.Holdings.HostedService.Services;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// A refresh writes nothing when its computed rows equal the stored ones, so the comparison must
/// hold equal rows equal whatever was stamped afresh, and tell any real difference apart.
/// </summary>
public class StoredRowSetTests
{
    private static readonly DateTime Earlier = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Matches_RowsDifferingOnlyInRegeneratedColumnsAndDecimalScale_AreEqual()
    {
        using var context = new RowContext();
        // Postgres reads a numeric back at the scale it stored, 0.80 for a computed 0.8.
        var stored = new[] { Row("a", 0.80m, Earlier), Row("b", null, Earlier) };
        var computed = new[] { Row("b", null, DateTime.UtcNow), Row("a", 0.8m, DateTime.UtcNow) };

        StoredRowSet
            .Matches(context, stored, computed, nameof(Refreshed.Id), nameof(Refreshed.ComputedAt))
            .Should()
            .BeTrue();
        StoredRowSet
            .Matches(context, stored, computed, nameof(Refreshed.ComputedAt))
            .Should()
            .BeFalse("each generation draws new ids");
    }

    [Fact]
    public void Matches_AChangedValueOrADifferentMultiplicity_IsAChange()
    {
        using var context = new RowContext();
        var stored = new[] { Row("a", 1m, Earlier), Row("a", 1m, Earlier), Row("b", 2m, Earlier) };
        string[] ignored = [nameof(Refreshed.Id), nameof(Refreshed.ComputedAt)];

        StoredRowSet
            .Matches(
                context,
                stored,
                [Row("a", 1m, Earlier), Row("b", 2m, Earlier), Row("b", 2m, Earlier)],
                ignored
            )
            .Should()
            .BeFalse();
        StoredRowSet
            .Matches(
                context,
                stored,
                [Row("a", 1m, Earlier), Row("a", 1m, Earlier), Row("b", 2.5m, Earlier)],
                ignored
            )
            .Should()
            .BeFalse();
        StoredRowSet.Matches(context, stored, stored.Take(2).ToArray(), ignored).Should().BeFalse();
    }

    private static Refreshed Row(string key, decimal? share, DateTime computedAt) =>
        new()
        {
            Key = key,
            Share = share,
            ComputedAt = computedAt,
        };

    private sealed class Refreshed
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Key { get; set; }
        public decimal? Share { get; set; }
        public DateTime ComputedAt { get; set; }
    }

    private sealed class RowContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseInMemoryDatabase(nameof(StoredRowSetTests));

        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<Refreshed>();
    }
}
