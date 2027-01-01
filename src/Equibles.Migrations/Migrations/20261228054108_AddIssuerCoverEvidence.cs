using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddIssuerCoverEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IssuerCoverEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    XbrlContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Form = table.Column<string>(type: "text", nullable: false),
                    FiledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ReaderVersion = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    AttemptVersion = table.Column<int>(type: "integer", nullable: false),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuerCoverEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IssuerCoverEvidence_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_IssuerCoverEvidence_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_IssuerCoverEvidence_File_XbrlContentId",
                        column: x => x.XbrlContentId,
                        principalTable: "File",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "IssuerCoverRegistration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    TradingSymbol = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FiledTradingSymbol = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ExchangeName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    IssuerCoverEvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    ContextId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: true),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: true),
                    DimensionsKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ClassEvidence = table.Column<int>(type: "integer", nullable: false),
                    ClassAxis = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ClassMember = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RegistrantEvidence = table.Column<int>(type: "integer", nullable: false),
                    RegistrantCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    LegalEntityMember = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Conflicts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuerCoverRegistration", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IssuerCoverRegistration_IssuerCoverEvidence_IssuerCoverEvid~",
                        column: x => x.IssuerCoverEvidenceId,
                        principalTable: "IssuerCoverEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "IssuerCoverShareCount",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Value = table.Column<decimal>(type: "numeric", nullable: true),
                    Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Decimals = table.Column<int>(type: "integer", nullable: true),
                    AsOfDate = table.Column<DateOnly>(type: "date", nullable: true),
                    IssuerCoverEvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    RowNumber = table.Column<int>(type: "integer", nullable: false),
                    ContextId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: true),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: true),
                    DimensionsKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ClassEvidence = table.Column<int>(type: "integer", nullable: false),
                    ClassAxis = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ClassMember = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RegistrantEvidence = table.Column<int>(type: "integer", nullable: false),
                    RegistrantCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    LegalEntityMember = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Conflicts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuerCoverShareCount", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IssuerCoverShareCount_IssuerCoverEvidence_IssuerCoverEviden~",
                        column: x => x.IssuerCoverEvidenceId,
                        principalTable: "IssuerCoverEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverEvidence_DocumentId",
                table: "IssuerCoverEvidence",
                column: "DocumentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverEvidence_EquityIssuerId_FiledDate",
                table: "IssuerCoverEvidence",
                columns: new[] { "EquityIssuerId", "FiledDate" });

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverEvidence_XbrlContentId",
                table: "IssuerCoverEvidence",
                column: "XbrlContentId");

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverRegistration_IssuerCoverEvidenceId_RowNumber",
                table: "IssuerCoverRegistration",
                columns: new[] { "IssuerCoverEvidenceId", "RowNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverShareCount_IssuerCoverEvidenceId_RowNumber",
                table: "IssuerCoverShareCount",
                columns: new[] { "IssuerCoverEvidenceId", "RowNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IssuerCoverRegistration");

            migrationBuilder.DropTable(
                name: "IssuerCoverShareCount");

            migrationBuilder.DropTable(
                name: "IssuerCoverEvidence");
        }
    }
}
