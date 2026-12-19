using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jarvis.Persistence.Migrations
{
    /// <summary>
    /// ADR 0089 §7: the owner's recipe change number on each captured turn. Turns stored before this have none, so they can't change a
    /// recipe. Going down loses only those numbers, none of the owner's words, and then every earlier turn is refused in the same way.
    /// </summary>
    public partial class RecipeVoice : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.AddColumn<long>(name: "RecipeChangeNumber", table: "RuntimeVoiceTurns", type: "bigint", nullable: true);

        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.DropColumn(name: "RecipeChangeNumber", table: "RuntimeVoiceTurns");
    }
}
