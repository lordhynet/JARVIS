using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Cqrs.Learning;

public sealed record CreateLearningItem(CreateLearningRequest Request) : ICommand<LearningItem>;
public sealed record ReviewLearningItem(Guid ItemId, ReviewLearningRequest Request) : ICommand<LearningItem>;

public sealed class LearningCommandHandlers(LearningService learning, IRuntimeReader reader) :
    ICommandHandler<CreateLearningItem, LearningItem>, ICommandHandler<ReviewLearningItem, LearningItem>
{
    public Task<LearningItem> HandleAsync(CreateLearningItem command, CancellationToken ct = default) => learning.CreateAsync(command.Request, ct);
    // ADR 0052: a reviewed card's answer is withheld too while its question is open in an exam (read after the review).
    public async Task<LearningItem> HandleAsync(ReviewLearningItem command, CancellationToken ct = default)
    {
        var reviewed = await learning.ReviewAsync(command.ItemId, command.Request, ct);
        return Jarvis.Orchestrator.Training.ExamPolicy.Project(reviewed, await reader.ReadExamWithheldAsync(ct));
    }
}
