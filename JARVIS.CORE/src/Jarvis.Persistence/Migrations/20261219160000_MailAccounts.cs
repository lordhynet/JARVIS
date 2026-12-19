using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MailAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MailAccounts",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Address = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    Label = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Scopes = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TokenEpoch = table.Column<long>(type: "bigint", nullable: true),
                    TokenVersion = table.Column<int>(type: "integer", nullable: true),
                    TokenKeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TokenNonce = table.Column<byte[]>(type: "bytea", nullable: true),
                    TokenCiphertext = table.Column<byte[]>(type: "bytea", nullable: true),
                    TokenTag = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailAccounts", x => new { x.OwnerScope, x.Id });
                    table.CheckConstraint("CK_MailAccounts_Token", "\"Revision\">0 AND ((\"State\"='connected' AND \"TokenEpoch\" IS NOT NULL AND \"TokenVersion\"=1 AND \"TokenKeyId\" IS NOT NULL AND octet_length(\"TokenNonce\")=12 AND octet_length(\"TokenTag\")=16 AND octet_length(\"TokenCiphertext\") BETWEEN 1 AND 4096) OR (\"State\"='needs-sign-in' AND \"TokenEpoch\" IS NULL AND \"TokenVersion\" IS NULL AND \"TokenKeyId\" IS NULL AND \"TokenNonce\" IS NULL AND \"TokenTag\" IS NULL AND \"TokenCiphertext\" IS NULL))");
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailAccounts_Provider_Address",
                table: "MailAccounts",
                columns: new[] { "Provider", "Address" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0094: never drop connected accounts or their protected sign-ins; disconnect them (or erase Core) first.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "MailAccounts") THEN
                        RAISE EXCEPTION 'MailAccounts holds connected Gmail accounts; refusing to drop it.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "MailAccounts");
        }
    }
}
