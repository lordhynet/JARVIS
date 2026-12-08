namespace Jarvis.Orchestrator.Lab;

/// <summary>ADR 0075 slice 3: the shared refusal for a retry of a Lab request that retention retired to a tombstone.</summary>
public static class LabRetention
{
    public const string RetiredRequest = "That request is no longer kept, so it can't be repeated. Send a new request.";
}
