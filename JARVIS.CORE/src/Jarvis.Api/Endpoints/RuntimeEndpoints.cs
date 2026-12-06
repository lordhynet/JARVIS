namespace Jarvis.Api.Endpoints;

public static class RuntimeEndpoints
{
    public static void MapRuntimeEndpoints(this WebApplication app)
    {
        app.MapDeviceEndpoints();
        app.MapLearningEndpoints();
        app.MapTrainingEndpoints();
        app.MapCoachingEndpoints();
        app.MapStoryEndpoints();
        app.MapInterviewEndpoints();
        app.MapCareerEndpoints();
        app.MapWorkflowEndpoints();
        app.MapToolEndpoints();
        app.MapIntegrationEndpoints();
    }
}
