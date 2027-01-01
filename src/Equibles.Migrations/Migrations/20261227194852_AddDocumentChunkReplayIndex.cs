using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentChunkReplayIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A concurrent build that failed leaves an invalid index with this name.
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS \"IX_Document_ChunkReplay\";",
                suppressTransaction: true);
            migrationBuilder.CreateIndex(
                name: "IX_Document_ChunkReplay",
                table: "Document",
                columns: new[] { "DocumentType", "ChunkerVersion", "ReportingDate", "Id" },
                descending: new[] { false, false, true, false },
                filter: "\"ChunkedAt\" IS NOT NULL")
                .Annotation("Npgsql:CreatedConcurrently", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS \"IX_Document_ChunkReplay\";",
                suppressTransaction: true);
        }
    }
}
