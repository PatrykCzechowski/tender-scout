using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TenderScout.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNoticeProcedureId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "procedure_id",
                table: "notices",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_notices_procedure_id",
                table: "notices",
                column: "procedure_id",
                filter: "procedure_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_notices_procedure_id",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "procedure_id",
                table: "notices");
        }
    }
}
