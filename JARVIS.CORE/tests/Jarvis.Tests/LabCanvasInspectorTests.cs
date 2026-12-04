using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0050 §1a: Core's read-only reading of a notebook canvas, against the fixtures the phone's own writer is proven to produce
// (JARVIS.MOBILE/app/src/test/resources/lab-canvas, InkSyncTest). Only visible owner strokes count; anything that isn't a
// version-1 snapshot is refused, never guessed.
public sealed class LabCanvasInspectorTests
{
    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "JARVIS.MOBILE"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "JARVIS.MOBILE", "app", "src", "test", "resources", "lab-canvas", name)).Trim();
    }

    private static (int, string) Refusal(Action act) { var e = Assert.Throws<DomainException>(act); return (e.StatusCode, e.Message); }
    private const string Nothing = "There's nothing in this notebook to ask about.";
    private const string Unknown = "This notebook was saved in a format this Core doesn't understand. Update the app or Core first.";

    [Fact]
    public void The_phones_snapshot_gives_its_visible_owner_strokes()
    {
        Assert.Equal(["a", "c"], LabCanvasInspector.VisibleOwnerStrokes(Fixture("v1-owner-strokes.json")).Order(StringComparer.Ordinal));
        Assert.Equal(["a", "c"], LabCanvasInspector.RequireSelection(Fixture("v1-owner-strokes.json"), ["c", "a"]));
        Assert.Equal((1, 0), (LabProtocol.CanvasVersion, LabProtocol.CanvasOwnerLayer));
    }

    [Fact]
    public void An_empty_or_future_canvas_is_refused()
    {
        Assert.Equal((409, Nothing), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes(Fixture("empty.json"))));
        Assert.Equal((409, Unknown), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes(Fixture("future-version.json"))));
        Assert.Equal((409, Nothing), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes(null)));
        Assert.Equal((409, Nothing), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes("")));
        Assert.Equal((409, Nothing), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes("{\"v\":1,\"strokes\":[],\"removed\":[]}")));
        Assert.Equal((409, Nothing), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes("{\"v\":1}")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"strokes\":[]}")]                                                         // no version
    [InlineData("{\"v\":\"1\",\"strokes\":[]}")]                                             // a string version
    [InlineData("{\"v\":1.5,\"strokes\":[]}")]
    [InlineData("{\"v\":1,\"strokes\":null}")]
    [InlineData("{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5]]}]}")]                 // a three-number point
    [InlineData("{\"v\":1,\"strokes\":[{\"id\":7,\"layer\":0,\"w\":3,\"c\":1,\"p\":[]}]}")]                             // a numeric id
    [InlineData("{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":null,\"w\":3,\"c\":1,\"p\":[]}]}")]                      // a null layer
    [InlineData("{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[]}],\"removed\":[1]}")]         // a numeric removed id
    public void Anything_but_a_well_formed_version_1_snapshot_is_refused_as_unknown(string canvas) =>
        Assert.Equal((409, Unknown), Refusal(() => LabCanvasInspector.VisibleOwnerStrokes(canvas)));

    [Fact]
    public void Only_visible_owner_strokes_can_be_selected()
    {
        // Layer 1 is not the owner's (a future AI layer would be); "b" is removed; "q" doesn't exist.
        const string canvas = "{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]},{\"id\":\"ai\",\"layer\":1,\"w\":3,\"c\":1,\"p\":[]}," +
            "{\"id\":\"b\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[]}],\"removed\":[\"b\"]}";
        Assert.Equal(["a"], LabCanvasInspector.VisibleOwnerStrokes(canvas));
        const string notThere = "The selection includes a stroke that isn't in your drawing now.";
        Assert.Equal((400, notThere), Refusal(() => LabCanvasInspector.RequireSelection(canvas, ["a", "ai"])));
        Assert.Equal((400, notThere), Refusal(() => LabCanvasInspector.RequireSelection(canvas, ["b"])));
        Assert.Equal((400, notThere), Refusal(() => LabCanvasInspector.RequireSelection(canvas, ["q"])));
        Assert.Equal((400, "Select part of the drawing first."), Refusal(() => LabCanvasInspector.RequireSelection(canvas, [])));
        Assert.Equal((400, "Select part of the drawing first."), Refusal(() => LabCanvasInspector.RequireSelection(canvas, null)));
        Assert.Equal((400, "A stroke was selected twice."), Refusal(() => LabCanvasInspector.RequireSelection(canvas, ["a", "a"])));
        Assert.Equal((400, "A selected stroke ID is missing."), Refusal(() => LabCanvasInspector.RequireSelection("{}", ["a", ""])));   // LCINV-L1, before the canvas
        Assert.Equal(400, Refusal(() => LabCanvasInspector.RequireSelection(canvas, Enumerable.Range(0, 501).Select(i => $"s{i}").ToArray())).Item1);
        // A malformed selection is refused before the canvas is read: a bad request, not a conflict about the notebook.
        Assert.Equal(400, Refusal(() => LabCanvasInspector.RequireSelection("{}", [])).Item1);
    }
}
