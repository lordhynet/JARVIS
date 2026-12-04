using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// ADR 0050 §1a: a read-only reading of a notebook canvas, used only to check what an ask selects. Saving is unchanged: Core
/// still stores the canvas verbatim and never rewrites, normalises or validates it (ADR 0043). The format is the phone's
/// version-1 snapshot (<c>InkSync.Snapshot</c>): <c>{"v":1,"strokes":[{"id","layer","w","c","p"}],"removed":[ids]}</c>, with
/// the version and the owner layer shared through <see cref="LabProtocol"/> and the generated Android contract. The structure
/// is checked as strictly as the phone's own reader (SYNC6): anything else is refused, never guessed.
/// </summary>
public static class LabCanvasInspector
{
    public const int MaximumSelected = 500;

    /// <summary>The IDs of visible owner strokes: on the owner layer and not removed. Refuses (409) a canvas there is nothing to ask about.</summary>
    public static IReadOnlySet<string> VisibleOwnerStrokes(string? canvas)
    {
        const string nothing = "There's nothing in this notebook to ask about.";
        const string unknown = "This notebook was saved in a format this Core doesn't understand. Update the app or Core first.";
        Guard.Require(!string.IsNullOrEmpty(canvas), 409, nothing);
        JsonDocument document;
        try { document = JsonDocument.Parse(canvas!); }
        catch (JsonException) { throw new DomainException(409, unknown); }
        using (document)
        {
            var root = document.RootElement;
            Guard.Require(root.ValueKind == JsonValueKind.Object, 409, unknown);
            Guard.Require(root.EnumerateObject().Any(), 409, nothing);                                   // {} is an empty notebook
            Guard.Require(root.TryGetProperty("v", out var version) && version.ValueKind == JsonValueKind.Number &&
                version.TryGetInt32(out var v) && v == LabProtocol.CanvasVersion, 409, unknown);
            Guard.Require(WellFormed(root, out var strokes, out var removed), 409, unknown);
            var visible = strokes.Where(s => s.Layer == LabProtocol.CanvasOwnerLayer && !removed.Contains(s.Id)).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            Guard.Require(visible.Count > 0, 409, nothing);
            return visible;
        }
    }

    /// <summary>
    /// The selection an ask names: 1 to <see cref="MaximumSelected"/> distinct IDs, every one a visible owner stroke of this canvas.
    /// A malformed selection is a bad request (400); a canvas with nothing to ask about is a conflict (409).
    /// </summary>
    public static IReadOnlyList<string> RequireSelection(string? canvas, IReadOnlyList<string>? selected)
    {
        var normalized = NormalizeSelection(selected);
        var visible = VisibleOwnerStrokes(canvas);
        Guard.Require(normalized.All(visible.Contains), 400, "The selection includes a stroke that isn't in your drawing now.");
        return normalized;
    }

    /// <summary>The selection's shape alone, without reading any canvas: 1 to <see cref="MaximumSelected"/> distinct, non-empty IDs,
    /// sorted. A replayed ask is matched on this, so it doesn't depend on what the drawing holds now (LASK1).</summary>
    public static IReadOnlyList<string> NormalizeSelection(IReadOnlyList<string>? selected)
    {
        Guard.Require(selected is { Count: > 0 }, 400, "Select part of the drawing first.");
        Guard.Require(selected!.Count <= MaximumSelected, 400, $"Select at most {MaximumSelected} strokes.");
        Guard.Require(selected.All(id => !string.IsNullOrEmpty(id)), 400, "A selected stroke ID is missing.");   // LCINV-L1
        Guard.Require(selected.Distinct(StringComparer.Ordinal).Count() == selected.Count, 400, "A stroke was selected twice.");
        return selected.Order(StringComparer.Ordinal).ToArray();
    }

    private sealed record Stroke(string Id, int Layer);

    // The phone's SYNC6 shape: strokes and removed are arrays (absent means empty); each stroke an object with a string id, an
    // integer layer, a numeric width, an integer colour and points that are arrays of exactly four numbers; removed IDs are strings.
    private static bool WellFormed(JsonElement root, out IReadOnlyList<Stroke> strokes, out IReadOnlySet<string> removed)
    {
        strokes = []; removed = new HashSet<string>();
        var list = new List<Stroke>(); var gone = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("removed", out var r))
        {
            if (r.ValueKind != JsonValueKind.Array) return false;
            foreach (var id in r.EnumerateArray()) { if (id.ValueKind != JsonValueKind.String) return false; gone.Add(id.GetString()!); }
        }
        if (root.TryGetProperty("strokes", out var s))
        {
            if (s.ValueKind != JsonValueKind.Array) return false;
            foreach (var stroke in s.EnumerateArray())
            {
                if (stroke.ValueKind != JsonValueKind.Object) return false;
                if (!stroke.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) return false;
                if (!stroke.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.Number || !layer.TryGetInt32(out var layerValue)) return false;
                if (!stroke.TryGetProperty("w", out var w) || w.ValueKind != JsonValueKind.Number) return false;
                if (!stroke.TryGetProperty("c", out var c) || c.ValueKind != JsonValueKind.Number || !c.TryGetInt32(out _)) return false;
                if (!stroke.TryGetProperty("p", out var p) || p.ValueKind != JsonValueKind.Array) return false;
                foreach (var point in p.EnumerateArray())
                    if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 4 || point.EnumerateArray().Any(n => n.ValueKind != JsonValueKind.Number)) return false;
                list.Add(new(id.GetString()!, layerValue));
            }
        }
        strokes = list; removed = gone;
        return true;
    }
}
