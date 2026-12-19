using System.Security.Cryptography;
using System.Text;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Mail;

/// <summary>
/// ADR 0094 §1 (review ADR94-1): the only mail code that touches Core's protected-record key. A Google refresh token is protected with
/// the existing <see cref="IProtectedRecordProtector"/> under a purpose used only for mail. Its authenticated data binds it to the
/// account id, the privacy epoch it was protected in and the account revision, so it can't be moved to another row, replayed from an
/// older revision, or read after an erasure. Keys come from the private <c>ProtectedRecords</c> configuration; ASP.NET Data Protection
/// is not used. This type grants nothing: callers authorise first. A token never leaves it except to be sent to Google.
/// </summary>
public sealed class MailRefreshTokens(IProtectedRecordProtector protector)
{
    public const string Purpose = "mail.google.refresh-token";
    private const int MaximumTokenBytes = 4096;

    private static ProtectedRecordContext Context(string ownerScope, Guid accountId, long epoch, int revision) =>
        new(Purpose, ownerScope, accountId, accountId, epoch, revision);

    /// <summary>Whether a protected-record key is configured. Without one, Gmail can't be connected (503 before any Google call).</summary>
    public bool Ready => protector.Ready;

    public MailTokenEnvelope Protect(string ownerScope, Guid accountId, long epoch, int revision, string refreshToken)
    {
        Guard.Require(refreshToken is { Length: > 0 } && refreshToken.All(c => c is > ' ' and < '\u007f'), 502, "Google returned a sign-in JARVIS can't keep.");
        var bytes = Encoding.ASCII.GetBytes(refreshToken);
        try
        {
            Guard.Require(bytes.Length <= MaximumTokenBytes, 502, "Google returned a sign-in JARVIS can't keep.");
            return new(epoch, protector.Protect(Context(ownerScope, accountId, epoch, revision), bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>
    /// The refresh token of a connected account, opened only in the current privacy epoch. A token from another epoch, revision or
    /// row is refused (409), as is a missing one (404). A missing key is a 503.
    /// </summary>
    public string Unprotect(MailAccountRecord account, long currentEpoch)
    {
        Guard.Require(account.Token is not null, 404, "That Gmail account has no stored sign-in.");
        Guard.Require(account.Token!.Epoch == currentEpoch, 409, "That Gmail sign-in belongs to erased data.");
        return protector.Unprotect(Context(account.OwnerScope, account.Id, account.Token.Epoch, account.Revision), account.Token.Envelope,
            plaintext => Encoding.ASCII.GetString(plaintext));
    }

    /// <summary>As <see cref="Unprotect"/>, but null when the token can't be opened, for steps that must never fail because of it.</summary>
    public string? TryUnprotect(MailAccountRecord account, long currentEpoch)
    {
        if (account.Token is null) return null;
        try { return Unprotect(account, currentEpoch); }
        catch (DomainException) { return null; }
    }
}
