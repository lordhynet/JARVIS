using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LabDerivations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LabDerivationRequests",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    VersionSequence = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ModelRoute = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Paid = table.Column<bool>(type: "boolean", nullable: false),
                    RejectedCheck = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    Reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LabDerivationRequests", x => new { x.OwnerScope, x.RequestId });
                });

            migrationBuilder.CreateTable(
                name: "LabDerivedItems",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    VersionSequence = table.Column<int>(type: "integer", nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TermsSequence = table.Column<int>(type: "integer", nullable: false),
                    Licence = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Attribution = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    PrivateUseOnly = table.Column<bool>(type: "boolean", nullable: false),
                    ModelRoute = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: true),
                    ContentBytes = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    WithdrawnAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LabDerivedItems", x => new { x.OwnerScope, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "LabValidationRecords",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Check = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Passed = table.Column<bool>(type: "boolean", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: true),
                    Position = table.Column<int>(type: "integer", nullable: true),
                    Length = table.Column<int>(type: "integer", nullable: true),
                    DerivedItemId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LabValidationRecords", x => new { x.OwnerScope, x.RequestId, x.Check });
                });

            migrationBuilder.CreateIndex(
                name: "IX_LabDerivedItems_OwnerScope_RequestId",
                table: "LabDerivedItems",
                columns: new[] { "OwnerScope", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LabDerivedItems_OwnerScope_SourceKey_VersionSequence",
                table: "LabDerivedItems",
                columns: new[] { "OwnerScope", "SourceKey", "VersionSequence" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LabDerivationRequests");

            migrationBuilder.DropTable(
                name: "LabDerivedItems");

            migrationBuilder.DropTable(
                name: "LabValidationRecords");
        }
    }
}
