using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;

namespace Jarvis.Orchestrator.Training;

/// <summary>
/// ADR 0055 plan slice 3: the opt-in resolver for authored questions, the bank first and then the lab exercises. Only the exam drill
/// start and the answer submit use it; every <c>QuestionBank.All</c> consumer is unchanged, so lab tasks never appear in ordinary
/// drills, topics, voice practice, the AI tutor, cards or dashboards.
/// </summary>
public static class AuthoredQuestions
{
    public static TrainingQuestion Get(Guid id) =>
        LabExercises.Current(id) is { } exercise ? LabExercises.AsQuestion(exercise) : QuestionBank.Get(id);

    public const string LabExamOnly = "A lab exercise starts only as an exam rapid drill, with no topic.";
}
