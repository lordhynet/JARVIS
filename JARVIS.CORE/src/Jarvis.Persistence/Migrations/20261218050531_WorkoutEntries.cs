using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WorkoutEntries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WorkoutEntries",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Json = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkoutEntries", x => new { x.OwnerScope, x.Id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkoutEntries_OwnerScope_Date",
                table: "WorkoutEntries",
                columns: new[] { "OwnerScope", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkoutEntries_OwnerScope_RequestId",
                table: "WorkoutEntries",
                columns: new[] { "OwnerScope", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0091: never drop what the owner said about training, or the ids that stop an old request from working again.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "WorkoutEntries") THEN
                        RAISE EXCEPTION 'WorkoutEntries holds owner records; refusing to drop it.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "WorkoutEntries");
        }
    }
}
