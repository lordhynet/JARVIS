namespace Jarvis.Contracts;

// Original, public worked examples. No notebook, owner input, mastery or executable instructions. A version pins BOTH
// interactive playback and video export. These are illustrations, not outputs of an engineering simulator (ADR 0058).
public sealed record LabExplanation(string Id, int Version, string Title, string Concept, string AnalogyLimit,
    IReadOnlyList<LabExplanationScene> Scenes)
{
    public string Kind => "authored-public";
}

// Three fixed slots, and a highlighted route between two of them. All content is plain text. The native renderer supplies
// shapes/motion; neither HTML, SVG, URLs nor code is accepted as a rendering instruction.
public sealed record LabExplanationScene(string Heading, string Caption, string Narration,
    IReadOnlyList<string> Nodes, int From, int To, int Seconds, bool Analogy, string? Predict = null);
