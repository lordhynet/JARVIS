namespace Jarvis.Contracts;

// Original, public worked examples. No notebook, owner input, mastery or executable instructions. A version pins BOTH
// interactive playback and video export. These are illustrations, not outputs of an engineering simulator (ADR 0058).
// ADR 0060: Practice lists up to three existing training questions chosen by hand for this lesson version (empty when none
// fits). Title and domain come from the question bank; a reference answer or follow-up is never included.
public sealed record LabExplanation(string Id, int Version, string Title, string Concept, string AnalogyLimit,
    IReadOnlyList<LabExplanationScene> Scenes, IReadOnlyList<LabExplanationPractice>? Practice = null)
{
    public string Kind => "authored-public";
}

// ADR 0060: a link to one existing training question version. Practice uses the ordinary drills; nothing here starts one.
public sealed record LabExplanationPractice(Guid QuestionId, int QuestionVersion, string Title, string Domain);

// Three fixed slots, and a highlighted route between two of them. All content is plain text. The native renderer supplies
// shapes/motion; neither HTML, SVG, URLs nor code is accepted as a rendering instruction.
public sealed record LabExplanationScene(string Heading, string Caption, string Narration,
    IReadOnlyList<string> Nodes, int From, int To, int Seconds, bool Analogy, string? Predict = null);
