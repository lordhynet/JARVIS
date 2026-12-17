using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class JobApplicationInterviewDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "InterviewOn",
                table: "JobApplications",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ADR 0090: never drop a date the owner saved.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "JobApplications" WHERE "InterviewOn" IS NOT NULL) THEN
                        RAISE EXCEPTION 'JobApplications holds interview dates; refusing to drop them.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropColumn(
                name: "InterviewOn",
                table: "JobApplications");
        }
    }
}
