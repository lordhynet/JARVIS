using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LabNotebooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LabMutationReceipts",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotebookId = table.Column<Guid>(type: "uuid", nullable: false),
                    Incarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    InputFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResultRevision = table.Column<long>(type: "bigint", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LabMutationReceipts", x => new { x.OwnerScope, x.OperationId });
                });

            migrationBuilder.CreateTable(
                name: "LabNotebooks",
                columns: table => new
                {
                    OwnerScope = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Incarnation = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Canvas = table.Column<string>(type: "text", nullable: true),
                    CanvasChecksum = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedEpoch = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LabNotebooks", x => new { x.OwnerScope, x.Id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_LabMutationReceipts_OwnerScope_NotebookId",
                table: "LabMutationReceipts",
                columns: new[] { "OwnerScope", "NotebookId" });

            migrationBuilder.CreateIndex(
                name: "IX_LabNotebooks_OwnerScope_UpdatedAt",
                table: "LabNotebooks",
                columns: new[] { "OwnerScope", "UpdatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LabMutationReceipts");

            migrationBuilder.DropTable(
                name: "LabNotebooks");
        }
    }
}
