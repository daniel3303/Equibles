using Equibles.Web.DatabaseMigrations;

namespace Equibles.UnitTests.Web.DatabaseMigrations;

public class DatabaseMigrationOptionsTests
{
    [Theory]
    // Npgsql reads zero as no limit.
    [InlineData(null, true, 0)]
    [InlineData(null, false, 3600)]
    [InlineData(90, true, 90)]
    [InlineData(90, false, 90)]
    public void ResolveCommandTimeoutSeconds_LimitsAMigrateOnlyRunOnlyWhenConfigured(
        int? configured,
        bool migrateOnly,
        int expected
    )
    {
        var options = new DatabaseMigrationOptions { CommandTimeoutSeconds = configured };

        options.ResolveCommandTimeoutSeconds(migrateOnly).Should().Be(expected);
    }
}
