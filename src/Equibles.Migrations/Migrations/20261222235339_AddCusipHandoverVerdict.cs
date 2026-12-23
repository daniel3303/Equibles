using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCusipHandoverVerdict : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "EquitySecurityId",
                table: "EquityIssuerCusipAlias",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "FirstSettledOn",
                table: "EquityIssuerCusipAlias",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "LastSettledOn",
                table: "EquityIssuerCusipAlias",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProofKind",
                table: "EquityIssuerCusipAlias",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProofSource",
                table: "EquityIssuerCusipAlias",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RuleVersion",
                table: "EquityIssuerCusipAlias",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CusipHandoverVerdict",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ListedTicker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Verdict = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ProofKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    HandoverPath = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FirstSettledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    NextCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    NextStartsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    OldClass = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    MainClass = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    BankruptcyOn = table.Column<DateOnly>(type: "date", nullable: true),
                    BankruptcyCheckedThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    FollowerCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    WithdrawalProof = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    RuleVersion = table.Column<int>(type: "integer", nullable: true),
                    EvaluatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipHandoverVerdict", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CusipHandoverVerdict_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquityIssuerCusipAlias_EquitySecurityId",
                table: "EquityIssuerCusipAlias",
                column: "EquitySecurityId");

            migrationBuilder.CreateIndex(
                name: "IX_CusipHandoverVerdict_EquityIssuerId_ListedTicker_Cusip",
                table: "CusipHandoverVerdict",
                columns: new[] { "EquityIssuerId", "ListedTicker", "Cusip" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CusipHandoverVerdict_EvaluatedAt",
                table: "CusipHandoverVerdict",
                column: "EvaluatedAt");

            migrationBuilder.AddForeignKey(
                name: "FK_EquityIssuerCusipAlias_EquitySecurity_EquitySecurityId",
                table: "EquityIssuerCusipAlias",
                column: "EquitySecurityId",
                principalTable: "EquitySecurity",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_EquityIssuerCusipAlias_EquitySecurity_EquitySecurityId",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropTable(
                name: "CusipHandoverVerdict");

            migrationBuilder.DropIndex(
                name: "IX_EquityIssuerCusipAlias_EquitySecurityId",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "EquitySecurityId",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "FirstSettledOn",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "LastSettledOn",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "ProofKind",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "ProofSource",
                table: "EquityIssuerCusipAlias");

            migrationBuilder.DropColumn(
                name: "RuleVersion",
                table: "EquityIssuerCusipAlias");
        }
    }
}
