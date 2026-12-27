using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Adds the period a filing states, null where ReportingForDate holds the -infinity that stands for none. PostgreSQL 18
    /// computes it on read, so the table is not rewritten; an older server knows only stored generated columns and
    /// rewrites the table once. The statement is built at run time because an older server cannot parse VIRTUAL.
    /// </summary>
    public partial class AddDocumentStatedPeriod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    EXECUTE 'ALTER TABLE "Document" ADD COLUMN "StatedReportingForDate" date '
                        || 'GENERATED ALWAYS AS (NULLIF("ReportingForDate", ''-infinity''::date)) '
                        || CASE WHEN current_setting('server_version_num')::int >= 180000 THEN 'VIRTUAL' ELSE 'STORED' END;
                END
                $$;
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StatedReportingForDate",
                table: "Document");
        }
    }
}
