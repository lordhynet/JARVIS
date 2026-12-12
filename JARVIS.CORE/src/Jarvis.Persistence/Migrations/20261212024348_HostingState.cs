using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HostingState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HostingState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    RestoredSetId = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    RestoredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RetiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostingState", x => x.Id);
                    table.CheckConstraint("CK_HostingState_Single", "\"Id\"=1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0078: never drop a retirement marker or restored identity silently. Clear them with the hosting modes first.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "HostingState" WHERE "RetiredAt" IS NOT NULL OR "RestoredSetId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'HostingState holds a retirement marker or a restored identity; refusing to drop it.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "HostingState");
        }
    }
}
