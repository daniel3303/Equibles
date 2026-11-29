using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddGovernmentSubcontractOwnerLists : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GovernmentSubcontractOwnerList",
                columns: table => new
                {
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedDocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ListArtifactId = table.Column<Guid>(type: "uuid", nullable: true),
                    ListFiledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    FailedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GovernmentSubcontractOwnerList", x => x.EquityIssuerId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GovernmentSubcontractOwnerList");
        }
    }
}
