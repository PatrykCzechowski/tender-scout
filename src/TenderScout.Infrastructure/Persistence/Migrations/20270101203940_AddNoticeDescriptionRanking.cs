using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace TenderScout.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNoticeDescriptionRanking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Vector>(
                name: "description_embedding",
                table: "notices",
                type: "vector(1024)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "description_embedding_model",
                table: "notices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "performance_regions",
                table: "notices",
                type: "text[]",
                nullable: false,
                defaultValueSql: "ARRAY[]::text[]");

            migrationBuilder.AddColumn<string>(
                name: "short_description",
                table: "notices",
                type: "character varying(650)",
                maxLength: 650,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_notice_description_embedding_hnsw",
                table: "notices",
                column: "description_embedding")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_notice_description_embedding_hnsw",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "description_embedding",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "description_embedding_model",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "performance_regions",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "short_description",
                table: "notices");
        }
    }
}
