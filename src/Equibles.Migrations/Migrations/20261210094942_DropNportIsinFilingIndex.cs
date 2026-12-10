using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Contract step after IndexNportPositionsByIsin: drops the Isin-only NPORT index now that
    /// IX_NportHolding_PositionsByIsin serves every read by ISIN from the index alone. Dropped
    /// concurrently so readers and writers of NportHolding are never queued; an interrupted drop
    /// leaves the index invalid and a re-run finishes it.
    /// </summary>
    public partial class DropNportIsinFilingIndex : Migration
    {
        private const string IsinFiling = "IX_NportHolding_IsinFiling";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{IsinFiling}\";",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{IsinFiling}\" ON \"NportHolding\" "
                    + "(\"Isin\") INCLUDE (\"NportFilingId\");",
                suppressTransaction: true
            );
        }
    }
}
