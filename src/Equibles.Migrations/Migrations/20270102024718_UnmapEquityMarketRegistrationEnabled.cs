using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class UnmapEquityMarketRegistrationEnabled : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Older workers still map this required column, and new workers omit it from inserts.
            migrationBuilder.Sql(
                """ALTER TABLE "EquityMarketRegistration" ALTER COLUMN "Enabled" SET DEFAULT false;"""
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """ALTER TABLE "EquityMarketRegistration" ALTER COLUMN "Enabled" DROP DEFAULT;"""
            );
        }
    }
}
