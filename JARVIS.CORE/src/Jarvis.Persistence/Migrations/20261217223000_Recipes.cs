using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Recipes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Recipes",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ChangeNumber = table.Column<long>(type: "bigint", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Recipes", x => new { x.OwnerScope, x.Id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Recipes_OwnerScope_ChangeNumber",
                table: "Recipes",
                columns: new[] { "OwnerScope", "ChangeNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Recipes_OwnerScope_RequestId",
                table: "Recipes",
                columns: new[] { "OwnerScope", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0089: never drop the owner's recipes, or the ids and change number that stop an old request from working again.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "Recipes") THEN
                        RAISE EXCEPTION 'Recipes holds owner records; refusing to drop it.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "Recipes");
        }
    }
}
