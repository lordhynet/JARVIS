using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LabPracticePublishing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PracticeDomain",
                table: "LabSources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CardId",
                table: "LabDerivedItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PromptHash",
                table: "LabDerivedItems",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PublishRequestId",
                table: "LabDerivedItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PublishedAt",
                table: "LabDerivedItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PublishedDomain",
                table: "LabDerivedItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RemovedReason",
                table: "LabDerivedItems",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LabDerivedItems_OwnerScope_PromptHash",
                table: "LabDerivedItems",
                columns: new[] { "OwnerScope", "PromptHash" },
                unique: true,
                filter: "\"PromptHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LabDerivedItems_OwnerScope_PublishRequestId",
                table: "LabDerivedItems",
                columns: new[] { "OwnerScope", "PublishRequestId" },
                unique: true,
                filter: "\"PublishRequestId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LabDerivedItems_OwnerScope_PromptHash",
                table: "LabDerivedItems");

            migrationBuilder.DropIndex(
                name: "IX_LabDerivedItems_OwnerScope_PublishRequestId",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "PracticeDomain",
                table: "LabSources");

            migrationBuilder.DropColumn(
                name: "CardId",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "PromptHash",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "PublishRequestId",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "PublishedAt",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "PublishedDomain",
                table: "LabDerivedItems");

            migrationBuilder.DropColumn(
                name: "RemovedReason",
                table: "LabDerivedItems");
        }
    }
}
