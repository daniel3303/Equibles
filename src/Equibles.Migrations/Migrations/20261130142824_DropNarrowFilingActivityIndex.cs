using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Drops the narrower index on (EquityIssuerId, FilingDate): IX_InstitutionalHolding_FilingActivity
    /// has the same key and carries every column this one did, so no read can need it. Dropped
    /// concurrently, because a plain DROP INDEX queues every reader and writer of the table behind
    /// its ACCESS EXCLUSIVE lock.
    /// </summary>
    public partial class DropNarrowFilingActivityIndex : Migration
    {
        private const string IndexName = "IX_InstitutionalHolding_EquityIssuerId_FilingDate";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{IndexName}\";",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{IndexName}\" ON \"InstitutionalHolding\" "
                    + "(\"EquityIssuerId\", \"FilingDate\") "
                    + "INCLUDE (\"AccessionNumber\", \"InstitutionalHolderId\");",
                suppressTransaction: true
            );
        }
    }
}
