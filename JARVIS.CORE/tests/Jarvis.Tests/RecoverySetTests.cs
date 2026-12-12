using System.Diagnostics;
using System.Text;

namespace Jarvis.Tests;

/// <summary>age, age-keygen, tar and pwsh are available (Linux CI installs age; on Windows winget's link folder is also searched).</summary>
public sealed class AgeFactAttribute : FactAttribute
{
    public AgeFactAttribute() { if (RecoverySetTests.Tool("age") is null || RecoverySetTests.Tool("age-keygen") is null) Skip = "Needs age and age-keygen."; }
}

/// <summary>ADR 0078 slice 1: the encrypted recovery set. Synthetic data and keys only; no Docker, database or real secret is used.</summary>
public sealed class RecoverySetTests
{
    internal static string? Tool(string name)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).ToList();
        if (OperatingSystem.IsWindows()) dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
        return dirs.Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);
    }

    private static string TarExe => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetEnvironmentVariable("SystemRoot")!, "System32", "tar.exe") : "tar";

    private static string Scripts()
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
            if (File.Exists(Path.Combine(root.FullName, "scripts", "recovery-set-lib.ps1"))) return Path.Combine(root.FullName, "scripts");
        throw new InvalidOperationException("scripts/recovery-set-lib.ps1 was not found.");
    }

    private static (int Exit, string Out) Run(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(120_000), file + " timed out");
        return (p.ExitCode, o.Result + e.Result);
    }

    // Runs PowerShell with the library loaded; $age points at the age binary.
    private static (int Exit, string Out) Pwsh(string body) =>
        Run("pwsh", "-NoProfile", "-NonInteractive", "-Command",
            $"$ErrorActionPreference='Stop'; . '{Path.Combine(Scripts(), "recovery-set-lib.ps1")}'; $age='{Tool("age")}'; {body}");

    private const string ProtectedKey1 = "U1lOVEhFVElDLXByb3RlY3RlZC1rZXktb25lLTMyYnl0ZXM=";
    private const string ProtectedKey2 = "U1lOVEhFVElDLXByb3RlY3RlZC1rZXktdHdvLTMyYnl0ZXM=";
    private const string RecordingKey = "SYNTHETIC-recordings-key-value-7c41";

    private sealed record Fixture(DirectoryInfo Root, string Staging, string Identity, string Recipient) : IDisposable
    {
        public void Dispose() => Root.Delete(true);
    }

    private static Fixture Create(int recordings, bool recordingsKey = true)
    {
        var root = Directory.CreateTempSubdirectory("jarvis-set-test-");
        var staging = Directory.CreateDirectory(Path.Combine(root.FullName, "staging")).FullName;
        File.WriteAllBytes(Path.Combine(staging, "db.dump"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096));
        var rec = Directory.CreateDirectory(Path.Combine(root.FullName, "rec")).FullName;
        for (var i = 0; i < recordings; i++) File.WriteAllBytes(Path.Combine(rec, $"r{i}.enc"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(256));
        Assert.Equal(0, Run(TarExe, "-cf", Path.Combine(staging, "recordings.tar"), "-C", rec, ".").Exit);
        var recordingsSection = recordingsKey ? $$""", "Recordings": { "EncryptionKey": "{{RecordingKey}}" }""" : "";
        File.WriteAllText(Path.Combine(staging, "keys.json"),
            $$"""{ "ProtectedRecords": { "ActiveKeyId": "k2", "Keys": { "k1": "{{ProtectedKey1}}", "k2": "{{ProtectedKey2}}" } }{{recordingsSection}} }""");
        var identity = Path.Combine(root.FullName, "owner-identity.txt");
        Assert.Equal(0, Run(Tool("age-keygen")!, "-o", identity).Exit);
        var recipient = File.ReadAllLines(identity).First(l => l.StartsWith("# public key: ")).Substring("# public key: ".Length).Trim();
        return new(root, staging, identity, recipient);
    }

    private static string Manifest(Fixture f, bool enabled = true) =>
        $"New-RecoveryManifest -Staging '{f.Staging}' -SetId 'dell-20261212T160000Z-abc123' -SourceHost 'dell' -CapturedAt ([datetimeoffset]::UtcNow) " +
        $"-SchemaMigration '20261212024348_HostingState' -RecordingsEnabled ${enabled.ToString().ToLowerInvariant()} | Out-Null";

    [AgeFact]
    public void A_set_round_trips_through_age_and_verifies_with_no_key_value_outside_the_encryption()
    {
        using var f = Create(recordings: 2);
        var set = Path.Combine(f.Root.FullName, "set.age");
        var made = Pwsh(Manifest(f) + $"; Protect-RecoverySet -Staging '{f.Staging}' -Recipient '{f.Recipient}' -Target '{set}' -Age $age");
        Assert.True(made.Exit == 0, made.Out);

        Assert.StartsWith("age-encryption.org/v1", Encoding.ASCII.GetString(File.ReadAllBytes(set), 0, 21));
        var manifest = File.ReadAllText(Path.Combine(f.Staging, "manifest.json"));
        foreach (var secret in new[] { ProtectedKey1, ProtectedKey2, RecordingKey }) Assert.DoesNotContain(secret, manifest);
        Assert.Contains("\"k1\"", manifest); Assert.Contains("\"fileCount\": 2", manifest); Assert.Contains("\"verifiedAbsent\": false", manifest);
        Assert.Empty(Directory.GetFiles(f.Root.FullName, ".*.tar"));   // the plaintext archive was removed

        var plain = Path.Combine(f.Root.FullName, "set.tar");
        var decrypted = Run("pwsh", "-NoProfile", "-NonInteractive", "-File", Path.Combine(Scripts(), "decrypt-recovery-set.ps1"),
            "-SetPath", set, "-IdentityPath", f.Identity, "-OutputPath", plain, "-Age", Tool("age")!);
        Assert.True(decrypted.Exit == 0, decrypted.Out);
        Assert.Contains("Verified dell-20261212T160000Z-abc123", decrypted.Out);
        foreach (var secret in new[] { ProtectedKey1, ProtectedKey2, RecordingKey }) Assert.DoesNotContain(secret, decrypted.Out);
    }

    [AgeFact]
    public void An_empty_recordings_volume_is_recorded_as_verified_absence()
    {
        using var f = Create(recordings: 0, recordingsKey: false);
        var made = Pwsh(Manifest(f, enabled: false));
        Assert.True(made.Exit == 0, made.Out);
        var manifest = File.ReadAllText(Path.Combine(f.Staging, "manifest.json"));
        Assert.Contains("\"fileCount\": 0", manifest); Assert.Contains("\"verifiedAbsent\": true", manifest); Assert.Contains("\"present\": false", manifest);
    }

    [AgeFact]
    public void A_missing_recording_missing_key_or_changed_file_fails_verification()
    {
        using var f = Create(recordings: 2);
        Assert.Equal(0, Pwsh(Manifest(f)).Exit);
        string Failures() => Pwsh($"(Test-RecoverySet '{f.Staging}') -join '|'").Out;
        Assert.Equal("", Failures().Trim());

        var keys = Path.Combine(f.Staging, "keys.json"); var original = File.ReadAllText(keys);
        File.WriteAllText(keys, original.Replace($"\"k1\": \"{ProtectedKey1}\", ", ""));
        Assert.Contains("protected keys missing: k1", Failures());
        File.WriteAllText(keys, original.Replace($", \"Recordings\": {{ \"EncryptionKey\": \"{RecordingKey}\" }}", ""));
        Assert.Contains("the recordings key is missing", Failures());
        File.WriteAllText(keys, original);

        var one = Directory.CreateDirectory(Path.Combine(f.Root.FullName, "one")).FullName;
        File.WriteAllBytes(Path.Combine(one, "r0.enc"), [1, 2, 3]);
        var tar = Path.Combine(f.Staging, "recordings.tar"); var keep = File.ReadAllBytes(tar);
        Assert.Equal(0, Run(TarExe, "-cf", tar, "-C", one, ".").Exit);
        Assert.Contains("recordings: 1 files, manifest says 2", Failures());
        File.WriteAllBytes(tar, keep);

        File.AppendAllText(Path.Combine(f.Staging, "db.dump"), "x");
        Assert.Contains("db.dump hash differs", Failures());
    }

    [AgeFact]
    public void Encryption_takes_only_a_public_recipient()
    {
        using var f = Create(recordings: 1);
        Assert.Equal(0, Pwsh(Manifest(f)).Exit);
        var identityLine = File.ReadAllLines(f.Identity).First(l => l.StartsWith("AGE-SECRET-KEY-"));
        var refused = Pwsh($"Protect-RecoverySet -Staging '{f.Staging}' -Recipient '{identityLine}' -Target '{Path.Combine(f.Root.FullName, "x.age")}' -Age $age");
        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("public key", refused.Out);
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "x.age")));
    }

    [AgeFact]
    public void The_restore_script_has_no_identity_input_and_refuses_an_encrypted_archive_or_an_identity()
    {
        var restore = Path.Combine(Scripts(), "restore-recovery-set.ps1");
        var parameters = Run("pwsh", "-NoProfile", "-NonInteractive", "-Command", $"(Get-Command '{restore}').Parameters.Keys -join ','").Out;
        Assert.DoesNotContain("identity", parameters, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("key", parameters.Replace("KeysOutput", ""), StringComparison.OrdinalIgnoreCase);

        using var f = Create(recordings: 1);
        var set = Path.Combine(f.Root.FullName, "set.age");
        Assert.Equal(0, Pwsh(Manifest(f) + $"; Protect-RecoverySet -Staging '{f.Staging}' -Recipient '{f.Recipient}' -Target '{set}' -Age $age").Exit);
        var keysOut = Path.Combine(f.Root.FullName, "keys-out.json");

        var encrypted = Run("pwsh", "-NoProfile", "-NonInteractive", "-File", restore, "-ArchivePath", set, "-NewDatabaseName", "jarvis_restore_t1", "-KeysOutput", keysOut);
        Assert.NotEqual(0, encrypted.Exit); Assert.Contains("still encrypted", encrypted.Out);

        var identityLine = File.ReadAllLines(f.Identity).First(l => l.StartsWith("AGE-SECRET-KEY-"));
        var withIdentity = Run("pwsh", "-NoProfile", "-NonInteractive", "-File", restore, "-ArchivePath", set, "-NewDatabaseName", "jarvis_restore_t1", "-KeysOutput", identityLine);
        Assert.NotEqual(0, withIdentity.Exit); Assert.Contains("must never be given to this host", withIdentity.Out);

        var unknown = Run("pwsh", "-NoProfile", "-NonInteractive", "-File", restore, "-ArchivePath", set, "-NewDatabaseName", "jarvis_restore_t1", "-KeysOutput", keysOut, "-IdentityPath", f.Identity);
        Assert.NotEqual(0, unknown.Exit);
        Assert.False(File.Exists(keysOut));
    }
}
