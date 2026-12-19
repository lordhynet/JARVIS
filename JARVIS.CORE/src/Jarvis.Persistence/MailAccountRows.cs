using Jarvis.Orchestrator.Mail;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0094 §1: connected Gmail accounts, one row each, unique on (provider, address). The refresh token is the protected-record envelope
// in its own columns, present exactly when the account is connected; nothing here can open it.
public sealed class MailAccountRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public string Provider { get; set; } = "";
    public string Address { get; set; } = "";
    public string Label { get; set; } = "";
    public string Scopes { get; set; } = "";
    public string State { get; set; } = "";
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long? TokenEpoch { get; set; }
    public int? TokenVersion { get; set; }
    public string? TokenKeyId { get; set; }
    public byte[]? TokenNonce { get; set; }
    public byte[]? TokenCiphertext { get; set; }
    public byte[]? TokenTag { get; set; }

    public MailAccountRecord Contract()
    {
        MailTokenEnvelope? token = TokenCiphertext is null ? null
            : new(TokenEpoch!.Value, new ProtectedRecordEnvelope(TokenVersion!.Value, TokenKeyId!, [.. TokenNonce!], [.. TokenCiphertext], [.. TokenTag!]));
        var account = new MailAccountRecord(OwnerScope, Id, Provider, Address, Label, Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), State,
            CreatedAt, UpdatedAt, Revision, token);
        try { MailAccounts.RequireValid(account); }
        catch (DomainException) { throw new InvalidDataException("A stored Gmail account is invalid."); }
        return account;
    }

    public void Apply(MailAccountRecord account)
    {
        OwnerScope = account.OwnerScope; Id = account.Id; Provider = account.Provider; Address = account.Address; Label = account.Label;
        Scopes = string.Join(' ', account.Scopes); State = account.State; Revision = account.Revision; CreatedAt = account.CreatedAt; UpdatedAt = account.UpdatedAt;
        TokenEpoch = account.Token?.Epoch; TokenVersion = account.Token?.Envelope.Version; TokenKeyId = account.Token?.Envelope.KeyId;
        TokenNonce = account.Token is null ? null : [.. account.Token.Envelope.Nonce];
        TokenCiphertext = account.Token is null ? null : [.. account.Token.Envelope.Ciphertext];
        TokenTag = account.Token is null ? null : [.. account.Token.Envelope.Tag];
    }

    public static void Configure(ModelBuilder model) => model.Entity<MailAccountRow>(b =>
    {
        b.ToTable("MailAccounts", table => table.HasCheckConstraint("CK_MailAccounts_Token",
            "\"Revision\">0 AND ((\"State\"='connected' AND \"TokenEpoch\" IS NOT NULL AND \"TokenVersion\"=1 AND \"TokenKeyId\" IS NOT NULL AND octet_length(\"TokenNonce\")=12 AND octet_length(\"TokenTag\")=16 AND octet_length(\"TokenCiphertext\") BETWEEN 1 AND 4096) OR (\"State\"='needs-sign-in' AND \"TokenEpoch\" IS NULL AND \"TokenVersion\" IS NULL AND \"TokenKeyId\" IS NULL AND \"TokenNonce\" IS NULL AND \"TokenTag\" IS NULL AND \"TokenCiphertext\" IS NULL))"));
        b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Provider).HasMaxLength(16); b.Property(x => x.Address).HasMaxLength(254); b.Property(x => x.Label).HasMaxLength(40);
        b.Property(x => x.Scopes).HasMaxLength(200); b.Property(x => x.State).HasMaxLength(16); b.Property(x => x.TokenKeyId).HasMaxLength(64);
        b.HasIndex(x => new { x.Provider, x.Address }).IsUnique();
    });
}
