using Jarvis.Contracts;

namespace Jarvis.Api.Voice;

// The live realtime window's own Core-held context for one tool call (never model input): its audio lease, window number,
// whether the connection negotiated continuous voice, and its usage reservation. A tool that records a Forge practice request
// sets BoundaryRequested, so the session ends this window after the acknowledgement and rolls over to the successor window
// that consumes the request (design R2, "Boundary and continuation").
public sealed class ForgeTurn(AudioLease lease, long window, bool continuous, Guid reservationId)
{
    public AudioLease Lease { get; } = lease;
    public long Window { get; } = window;
    public bool Continuous { get; } = continuous;
    public Guid ReservationId { get; } = reservationId;
    public bool BoundaryRequested { get; private set; }
    public void RequestBoundary() => BoundaryRequested = true;
    public Jarvis.Orchestrator.Forge.ForgeVoiceContext Context => new(Lease, Window, Continuous);
}
