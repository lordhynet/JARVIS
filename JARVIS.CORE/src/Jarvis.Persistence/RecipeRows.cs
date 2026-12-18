using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0089 §8: recipes in their own table. The identity, revision, change number and deletion are columns; the recipe itself, with the
// cooking place, is bounded JSON. The change number is unique for an owner, so two changes can never share one.
public sealed class RecipeRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public int Revision { get; set; }
    public long ChangeNumber { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Json { get; set; } = "{}";
    public Recipe Contract()
    {
        var recipe = JsonSerializer.Deserialize<Recipe>(Json) ?? throw new InvalidDataException("Null persisted recipe.");
        if (recipe.OwnerScope != OwnerScope || recipe.Id != Id || recipe.RequestId != RequestId || recipe.Revision != Revision ||
            recipe.ChangeNumber != ChangeNumber || recipe.DeletedAt is null != DeletedAt is null) throw new InvalidDataException("A recipe differs from its row.");
        return recipe;
    }
    public void Apply(Recipe recipe)
    {
        OwnerScope = recipe.OwnerScope; Id = recipe.Id; RequestId = recipe.RequestId; Revision = recipe.Revision; ChangeNumber = recipe.ChangeNumber;
        DeletedAt = recipe.DeletedAt; Json = JsonSerializer.Serialize(recipe);
    }
    public static void Configure(ModelBuilder model) => model.Entity<RecipeRow>(b =>
    {
        b.ToTable("Recipes"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Json).HasColumnType("jsonb");
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.OwnerScope, x.ChangeNumber }).IsUnique();
    });
}
