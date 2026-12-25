using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddNportDerivative : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NportDerivative",
                columns: table => new
                {
                    NportHoldingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Part = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SchedulePosition = table.Column<int>(type: "integer", nullable: false),
                    Category = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    Description = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CounterpartyName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CounterpartyLei = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ReferenceName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ReferenceTitle = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ReferenceDescription = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    IndexIdentifier = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ReferenceCusip = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReferenceIsin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ReferenceTicker = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReferenceOtherIdentifier = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ReferenceOtherDescription = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    NotionalAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    NotionalCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    PrincipalAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    PrincipalCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ShareCount = table.Column<decimal>(type: "numeric", nullable: true),
                    PurchasedAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    PurchasedCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    SoldAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    SoldCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ExpirationDate = table.Column<DateOnly>(type: "date", nullable: true),
                    StrikePrice = table.Column<decimal>(type: "numeric", nullable: true),
                    StrikeCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    PutOrCall = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    WrittenOrPurchased = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PayoffProfile = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReceiveType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReceiveFixedRate = table.Column<decimal>(type: "numeric", nullable: true),
                    ReceiveFloatingIndex = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ReceiveFloatingSpread = table.Column<decimal>(type: "numeric", nullable: true),
                    ReceiveAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    ReceiveCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ReceiveDescription = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PayType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PayFixedRate = table.Column<decimal>(type: "numeric", nullable: true),
                    PayFloatingIndex = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PayFloatingSpread = table.Column<decimal>(type: "numeric", nullable: true),
                    PayAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    PayCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    PayDescription = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    UpfrontPaymentAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    UpfrontPaymentCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    UpfrontReceiptAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    UpfrontReceiptCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ComponentValue = table.Column<decimal>(type: "numeric", nullable: true),
                    ComponentCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    UnrealizedAppreciation = table.Column<decimal>(type: "numeric", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NportDerivative", x => new { x.NportHoldingId, x.Ordinal });
                    table.ForeignKey(
                        name: "FK_NportDerivative_NportHolding_NportHoldingId",
                        column: x => x.NportHoldingId,
                        principalTable: "NportHolding",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NportDerivative");
        }
    }
}
