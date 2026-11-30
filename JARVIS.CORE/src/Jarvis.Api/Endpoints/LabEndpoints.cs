using Jarvis.Api.Security;

namespace Jarvis.Api.Endpoints;

// Engineering Lab (ADR 0041-0044). This first slice exposes only an access check: no notebook data routes yet. Every route in
// the group requires CorePolicies.LabDevice.
public static class LabEndpoints
{
    public const string Prefix = "/api/lab/v1";

    public sealed record LabAccessView(bool Granted, string Actor);

    public static void MapLabEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix).WithTags("Engineering Lab").RequireAuthorization(CorePolicies.LabDevice);
        group.MapGet("/access", (HttpContext context) =>
            new LabAccessView(true, context.User.HasClaim("jarvis_actor", "owner") ? "owner" : "device"));
    }
}
