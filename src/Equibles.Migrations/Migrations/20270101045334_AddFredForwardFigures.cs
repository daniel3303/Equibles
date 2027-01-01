using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFredForwardFigures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FredForwardFigure",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FredReleaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    FredSeriesId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetPeriod = table.Column<DateOnly>(type: "date", nullable: false),
                    ReleaseStage = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SourceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Measure = table.Column<int>(type: "integer", nullable: false),
                    Value = table.Column<decimal>(type: "numeric", nullable: false),
                    Units = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    MatchesSeriesMeasureAndUnits = table.Column<bool>(type: "boolean", nullable: false),
                    PublishedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AnnouncementDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Retrospective = table.Column<bool>(type: "boolean", nullable: false),
                    EvidenceFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FredForwardFigure", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FredForwardFigure_FredRelease_FredReleaseId",
                        column: x => x.FredReleaseId,
                        principalTable: "FredRelease",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FredForwardFigure_FredSeries_FredSeriesId",
                        column: x => x.FredSeriesId,
                        principalTable: "FredSeries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FredForwardFigure_FredSeriesId",
                table: "FredForwardFigure",
                column: "FredSeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_FredForwardFigure_Identity",
                table: "FredForwardFigure",
                columns: new[] { "FredReleaseId", "FredSeriesId", "TargetPeriod", "ReleaseStage", "Kind", "SourceKey", "Measure", "PublishedOn", "EvidenceFingerprint", "Value", "Units", "MatchesSeriesMeasureAndUnits", "AnnouncementDate" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FredForwardFigure");
        }
    }
}
