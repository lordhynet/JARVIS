using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProtectedMarkers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProtectedMarkers",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ProgrammeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpectedRevision = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    KeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    RetryVersion = table.Column<int>(type: "integer", nullable: false),
                    RetryKeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RetryMac = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProtectedMarkers", x => new { x.OwnerScope, x.ProgrammeId, x.Id, x.Revision });
                    table.CheckConstraint("CK_ProtectedMarkers_Envelope", "\"Revision\">0 AND \"ExpectedRevision\">=0 AND \"ExpectedRevision\"::bigint+1=\"Revision\" AND \"Epoch\">=0\nAND \"Version\"=1 AND \"RetryVersion\"=1 AND octet_length(\"Nonce\")=12 AND octet_length(\"Tag\")=16\nAND octet_length(\"Ciphertext\")<=65536 AND octet_length(\"RetryMac\")=32");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProtectedMarkers_OwnerScope_ProgrammeId_RequestId",
                table: "ProtectedMarkers",
                columns: new[] { "OwnerScope", "ProgrammeId", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0073: never drop the D1 marker silently. Erase Core (which clears it) before rolling this migration back.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "ProtectedMarkers") THEN
                        RAISE EXCEPTION 'ProtectedMarkers holds rows; refusing to drop it.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "ProtectedMarkers");
        }
    }
}
