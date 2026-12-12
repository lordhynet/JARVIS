using System.Diagnostics;
using System.Text;
using Jarvis.Api.Hosting;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Jarvis.Tests;

/// <summary>age, age-keygen, tar and pwsh are available (Linux CI installs age; on Windows winget's link folder is also searched).</summary>
public sealed class AgeFactAttribute : FactAttribute
{
    public AgeFactAttribute() { if (RecoverySetTests.Tool("age") is null || RecoverySetTests.Tool("age-keygen") is null) Skip = "Needs age and age-keygen."; }
}

/// <summary>Linux with Docker: real volumes and the postgres:17 image (the CI database image) for ownership and SQL checks.</summary>
public sealed class PosixDockerFactAttribute : FactAttribute
{
    public PosixDockerFactAttribute()
    {
        if (OperatingSystem.IsWindows()) { Skip = "Linux Docker only."; return; }
        try { using var p = Process.Start(new ProcessStartInfo("docker", "info") { RedirectStandardOutput = true, RedirectStandardError = true })!; p.WaitForExit(30_000); if (p.ExitCode != 0) Skip = "Needs Docker."; }
        catch { Skip = "Needs Docker."; }
    }
}

/// <summary>Linux with Docker and JARVIS_TEST_POSTGRES: the CI job, using the postgres:17 client image against the CI database.</summary>
public sealed class PosixPostgresFactAttribute : FactAttribute
{
    public PosixPostgresFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Linux only (postgres:17 client image with host networking).";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JARVIS_TEST_POSTGRES"))) Skip = "Set JARVIS_TEST_POSTGRES.";
    }
}

/// <summary>ADR 0078 slice 1: the encrypted recovery set. Synthetic data and keys only; no real secret or live database is used.</summary>
public sealed class RecoverySetTests
{
    internal static string? Tool(string name)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).ToList();
        if (OperatingSystem.IsWindows()) dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
        return dirs.Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);
    }

    internal static string TarExe => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetEnvironmentVariable("SystemRoot")!, "System32", "tar.exe") : "tar";

    internal static string Scripts()
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
            if (File.Exists(Path.Combine(root.FullName, "scripts", "recovery-set-lib.ps1"))) return Path.Combine(root.FullName, "scripts");
        throw new InvalidOperationException("scripts/recovery-set-lib.ps1 was not found.");
    }

    internal static (int Exit, string Out) Run(string file, IDictionary<string, string>? env, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) start.Environment[k] = v;
        using var p = Process.Start(start)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(180_000), file + " timed out");
        return (p.ExitCode, o.Result + e.Result);
    }

    internal static (int Exit, string Out) Run(string file, params string[] args) => Run(file, null, args);

    // PowerShell with the library loaded; $age points at the age binary.
    private static (int Exit, string Out) Pwsh(string body, IDictionary<string, string>? env = null) =>
        Run("pwsh", env, "-NoProfile", "-NonInteractive", "-Command",
            $"$ErrorActionPreference='Stop'; . '{Path.Combine(Scripts(), "recovery-set-lib.ps1")}'; $age='{Tool("age")}'; {body}");

    // An isolated temporary parent, so a test can prove nothing plaintext is left behind.
    private static Dictionary<string, string> TempEnv(string dir) => new() { ["TMPDIR"] = dir, ["TMP"] = dir, ["TEMP"] = dir };

    private const string ProtectedKey1 = "U1lOVEhFVElDLXByb3RlY3RlZC1rZXktb25lLTMyYnl0ZXM=";
    private const string ProtectedKey2 = "U1lOVEhFVElDLXByb3RlY3RlZC1rZXktdHdvLTMyYnl0ZXM=";
    private const string RecordingKey = "SYNTHETIC-recordings-key-value-7c41";

    private sealed record Fixture(DirectoryInfo Root, string Staging, string Work, string Identity, string Recipient) : IDisposable
    {
        public void Dispose() => Root.Delete(true);
    }

    private static Fixture Create(int recordings, bool recordingsKey = true)
    {
        var root = Directory.CreateTempSubdirectory("jarvis-set-test-");
        var staging = Directory.CreateDirectory(Path.Combine(root.FullName, "staging")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root.FullName, "work")).FullName;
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
        return new(root, staging, work, identity, recipient);
    }

    private static string Manifest(Fixture f, bool enabled = true) =>
        $"New-RecoveryManifest -Staging '{f.Staging}' -SetId 'dell-20261212T160000Z-abc123' -SourceHost 'dell' -CapturedAt ([datetimeoffset]::UtcNow) " +
        $"-SchemaMigration '20261212024348_HostingState' -RecordingsEnabled ${enabled.ToString().ToLowerInvariant()} | Out-Null";

    private static string Protect(Fixture f, string target) =>
        $"Protect-RecoverySet -Staging '{f.Staging}' -Recipient '{f.Recipient}' -Target '{target}' -WorkDirectory '{f.Work}' -Age $age";

    private static (int Exit, string Out) Decrypt(Fixture f, string set, string output, string tempDir) =>
        Run("pwsh", TempEnv(tempDir), "-NoProfile", "-NonInteractive", "-File", Path.Combine(Scripts(), "decrypt-recovery-set.ps1"),
            "-SetPath", set, "-IdentityPath", f.Identity, "-OutputPath", output, "-Age", Tool("age")!);

    [AgeFact]
    public void A_set_round_trips_through_age_and_verifies_with_no_key_value_outside_the_encryption()
    {
        using var f = Create(recordings: 2);
        var set = Path.Combine(f.Root.FullName, "set.age");
        var made = Pwsh(Manifest(f) + "; " + Protect(f, set));
        Assert.True(made.Exit == 0, made.Out);

        Assert.StartsWith("age-encryption.org/v1", Encoding.ASCII.GetString(File.ReadAllBytes(set), 0, 21));
        var manifest = File.ReadAllText(Path.Combine(f.Staging, "manifest.json"));
        foreach (var secret in new[] { ProtectedKey1, ProtectedKey2, RecordingKey }) Assert.DoesNotContain(secret, manifest);
        Assert.Contains("\"k1\"", manifest); Assert.Contains("\"fileCount\": 2", manifest); Assert.Contains("\"verifiedAbsent\": false", manifest);
        Assert.Empty(Directory.GetFiles(f.Work));                         // the plaintext archive was made in the work directory and removed
        Assert.Empty(Directory.GetFiles(f.Root.FullName, "*.tar"));        // and never beside the encrypted output

        var temp = Directory.CreateDirectory(Path.Combine(f.Root.FullName, "tmp")).FullName;
        var plain = Path.Combine(f.Root.FullName, "set.tar");
        var decrypted = Decrypt(f, set, plain, temp);
        Assert.True(decrypted.Exit == 0, decrypted.Out);
        Assert.Contains("Verified dell-20261212T160000Z-abc123", decrypted.Out);
        foreach (var secret in new[] { ProtectedKey1, ProtectedKey2, RecordingKey }) Assert.DoesNotContain(secret, decrypted.Out);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));       // the private work directory is gone
        AssertOwnerOnlyFile(plain);
    }

    private static void AssertOwnerOnlyFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
            Assert.Equal(1, rules.Count);
            Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User, rules[0].IdentityReference);
        }
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [AgeFact]
    public void Decryption_failures_leave_no_plaintext_behind()
    {
        using var f = Create(recordings: 1);
        var set = Path.Combine(f.Root.FullName, "set.age");
        Assert.Equal(0, Pwsh(Manifest(f) + "; " + Protect(f, set)).Exit);
        var temp = Directory.CreateDirectory(Path.Combine(f.Root.FullName, "tmp")).FullName;

        // A different identity: authentication fails.
        var other = Path.Combine(f.Root.FullName, "other.txt");
        Assert.Equal(0, Run(Tool("age-keygen")!, "-o", other).Exit);
        var wrong = Run("pwsh", TempEnv(temp), "-NoProfile", "-NonInteractive", "-File", Path.Combine(Scripts(), "decrypt-recovery-set.ps1"),
            "-SetPath", set, "-IdentityPath", other, "-OutputPath", Path.Combine(f.Root.FullName, "a.tar"), "-Age", Tool("age")!);
        Assert.NotEqual(0, wrong.Exit);
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "a.tar")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));

        // A truncated set: age has written plaintext before the late authentication failure.
        var bytes = File.ReadAllBytes(set);
        var truncated = Path.Combine(f.Root.FullName, "truncated.age");
        File.WriteAllBytes(truncated, bytes[..^16]);
        var late = Decrypt(f, truncated, Path.Combine(f.Root.FullName, "b.tar"), temp);
        Assert.NotEqual(0, late.Exit);
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "b.tar")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));

        // A malformed manifest inside an authentic set: parsing fails during verification.
        File.WriteAllText(Path.Combine(f.Staging, "manifest.json"), "{ not json");
        var bad = Path.Combine(f.Root.FullName, "bad.age");
        Assert.Equal(0, Pwsh(Protect(f, bad)).Exit);
        var parse = Decrypt(f, bad, Path.Combine(f.Root.FullName, "c.tar"), temp);
        Assert.NotEqual(0, parse.Exit);
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "c.tar")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
    }

    [Fact]
    public void A_private_directory_is_owner_only_from_creation_and_a_failure_writes_nothing()
    {
        var root = Directory.CreateTempSubdirectory("jarvis-private-test-");
        try
        {
            var made = Run("pwsh", "-NoProfile", "-NonInteractive", "-Command",
                $". '{Path.Combine(Scripts(), "recovery-set-lib.ps1")}'; New-PrivateDirectory '{root.FullName}'");
            Assert.True(made.Exit == 0, made.Out);
            var dir = made.Out.Trim().Split('\n').Last().Trim();
            if (OperatingSystem.IsWindows())
            {
                var rules = new DirectoryInfo(dir).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
                Assert.Equal(1, rules.Count);
                Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User, rules[0].IdentityReference);
            }
            else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));

            var missingParent = Path.Combine(root.FullName, "does-not-exist");
            var refused = Run("pwsh", "-NoProfile", "-NonInteractive", "-Command",
                $"$ErrorActionPreference='Stop'; . '{Path.Combine(Scripts(), "recovery-set-lib.ps1")}'; $d = New-PrivateDirectory '{missingParent}'; 'KEY-BYTES' | Set-Content (Join-Path $d k)");
            Assert.NotEqual(0, refused.Exit);
            Assert.False(Directory.Exists(missingParent));
        }
        finally { root.Delete(true); }
    }

    [PosixSudoFact]
    public void Under_umask_022_a_file_in_the_private_directory_is_unreadable_by_another_user()
    {
        // The PowerShell goes in its own file so the shell running it under umask 022 never expands its variables.
        var ps1 = Path.Combine(Path.GetTempPath(), "jarvis-umask-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(ps1, $". '{Path.Combine(Scripts(), "recovery-set-lib.ps1")}'\n$d = New-PrivateDirectory /tmp\n'SYNTHETIC-KEY' | Set-Content (Join-Path $d 'keys.json')\n$d\n");
        var made = Run("bash", "-c", $"umask 022; pwsh -NoProfile -NonInteractive -File '{ps1}'");
        File.Delete(ps1);
        Assert.True(made.Exit == 0, made.Out);
        var dir = made.Out.Trim().Split('\n').Last().Trim();
        try
        {
            Assert.NotEqual(0, Run("sudo", "-n", "setpriv", "--reuid=65534", "--regid=65534", "--clear-groups", "cat", Path.Combine(dir, "keys.json")).Exit);
            Assert.Equal(0, Run("cat", Path.Combine(dir, "keys.json")).Exit);
        }
        finally { Directory.Delete(dir, true); }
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
        var refused = Pwsh($"Protect-RecoverySet -Staging '{f.Staging}' -Recipient '{identityLine}' -Target '{Path.Combine(f.Root.FullName, "x.age")}' -WorkDirectory '{f.Work}' -Age $age");
        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("public key", refused.Out);
        Assert.False(File.Exists(Path.Combine(f.Root.FullName, "x.age")));
    }

    // A docker stand-in for the restore script: records every call and answers for a primary project "jarvis" and an isolated
    // project "iso". STUB_* variables choose the failure being exercised.
    private const string DockerStub = """
        function global:docker {
            $line = ($args -join ' ')
            Add-Content -LiteralPath $env:STUB_LOG -Value $line
            $global:LASTEXITCODE = 0
            switch -Regex ($line) {
                '^ps -a .*project=iso '                 { 'iso-api-1'; return }
                '^ps -a .*project=jarvis '              { 'jarvis-api-1'; return }
                '^inspect -f \{\{\.State\.Running\}\}'  { if ($env:STUB_STATE -eq 'fail') { $global:LASTEXITCODE = 1; return }; if ($env:STUB_STATE) { $env:STUB_STATE; return }; if ($env:STUB_RUNNING) { 'true' } else { 'false' }; return }
                '^inspect -f \{\{\.Config\.Image\}\}'   { 'jarvis-api:test'; return }
                '^inspect -f \{\{range \.Mounts'        { ($args[-1] -replace '-api-1$', '') + '_jarvis-recordings'; return }
                '^volume inspect'                       { if ($env:STUB_VOLUME_OWNER) { $env:STUB_VOLUME_OWNER } else { ($args[-1] -replace '_jarvis-recordings$', '') }; return }
                'ls -A /r'                              { if ($env:STUB_LS -eq 'fail') { $global:LASTEXITCODE = 125; return }; if ($null -ne $env:STUB_LS) { $env:STUB_LS } else { 'EMPTY' }; return }
                '--entrypoint id .* -u$'                { '1654'; return }
                '--entrypoint id .* -g$'                { '1654'; return }
                'restore-sql-atomic'                    { if ($env:STUB_SQL_FAIL) { $global:LASTEXITCODE = 3 }; return }
                'APP_UID='                              { $env:STUB_COUNT; return }
            }
        }
        """;

    private static (int Exit, string Out, string[] Calls) RestoreWithStub(Fixture f, string archive, string settingsRole, Dictionary<string, string> stub, string keysOut)
    {
        var settings = Path.Combine(f.Root.FullName, "settings-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(settings, $$"""{ "Hosting": { "Role": "{{settingsRole}}" }, "Database": { "Name": "jarvis", "Username": "jarvis", "Password": "synthetic" }, "Server": { "Container": {}, "Windows": {} } }""");
        var log = Path.Combine(f.Root.FullName, "calls-" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(log, "");
        var env = new Dictionary<string, string>(stub) { ["STUB_LOG"] = log };
        var result = Run("pwsh", env, "-NoProfile", "-NonInteractive", "-Command",
            DockerStub + $"; & '{Path.Combine(Scripts(), "restore-recovery-set.ps1")}' -ArchivePath '{archive}' -ProjectName iso -NewDatabaseName jarvis_restore_t1 -KeysOutput '{keysOut}' -ConfigurationPath '{settings}'");
        return (result.Exit, result.Out, File.ReadAllLines(log));
    }

    private static string PlainArchive(Fixture f)
    {
        var archive = Path.Combine(f.Root.FullName, "set.tar");
        Assert.Equal(0, Run(TarExe, "-cf", archive, "-C", f.Staging, "manifest.json", "db.dump", "recordings.tar", "keys.json").Exit);
        return archive;
    }

    [AgeFact]
    public void Restore_proves_the_isolated_target_before_any_mutation_and_never_touches_the_primary_project()
    {
        using var f = Create(recordings: 2);
        Assert.Equal(0, Pwsh(Manifest(f)).Exit);
        var archive = PlainArchive(f);
        var keysOut = Path.Combine(f.Root.FullName, "retained-keys.json");

        foreach (var (role, stub, expected) in new (string, Dictionary<string, string>, string)[]
        {
            ("authoritative", new(), "Hosting:Role"),
            ("isolated", new() { ["STUB_RUNNING"] = "1" }, "is running"),
            ("isolated", new() { ["STUB_VOLUME_OWNER"] = "jarvis" }, "belongs to project 'jarvis'"),
            ("isolated", new() { ["STUB_LS"] = "NONEMPTY" }, "it is not empty"),
            ("isolated", new() { ["STUB_LS"] = "UNREADABLE" }, "it could not be listed"),
            ("isolated", new() { ["STUB_LS"] = "fail" }, "the check failed"),
            ("isolated", new() { ["STUB_LS"] = "maybe" }, "its state is unknown"),
            ("isolated", new() { ["STUB_STATE"] = "fail" }, "could not read the running state"),
            ("isolated", new() { ["STUB_STATE"] = "maybe" }, "running state of iso-api-1 is unknown"),
        })
        {
            var refused = RestoreWithStub(f, archive, role, stub, keysOut);
            Assert.NotEqual(0, refused.Exit); Assert.Contains(expected, refused.Out);
            Assert.DoesNotContain(refused.Calls, c => c.Contains("createdb") || c.Contains("cp -a") || c.Contains("restore-sql-atomic"));
            Assert.DoesNotContain(refused.Calls, c => c.Contains("jarvis-api-1") || c.Contains("jarvis_jarvis-recordings"));
            Assert.False(File.Exists(keysOut));
        }

        var ok = RestoreWithStub(f, archive, "isolated", new() { ["STUB_COUNT"] = "2" }, keysOut);
        Assert.True(ok.Exit == 0, ok.Out);
        Assert.Contains(ok.Calls, c => c.Contains("-p iso") && c.Contains("createdb"));
        Assert.Contains(ok.Calls, c => c.Contains("restore-sql-atomic") && c.Contains("dell-20261212T160000Z-abc123"));
        Assert.Contains(ok.Calls, c => c.Contains("iso_jarvis-recordings:/dst") && c.Contains("chown -R 1654:1654"));
        Assert.DoesNotContain(ok.Calls, c => c.Contains("jarvis-api-1") || c.Contains("jarvis_jarvis-recordings") || c.Contains("-p jarvis "));
        AssertOwnerOnlyFile(keysOut);
        File.Delete(keysOut);

        var unusable = RestoreWithStub(f, archive, "isolated", new() { ["STUB_COUNT"] = "-1" }, keysOut);
        Assert.NotEqual(0, unusable.Exit); Assert.Contains("not usable by the application user", unusable.Out);
        Assert.False(File.Exists(keysOut));

        var sqlFails = RestoreWithStub(f, archive, "isolated", new() { ["STUB_SQL_FAIL"] = "1", ["STUB_COUNT"] = "2" }, keysOut);
        Assert.NotEqual(0, sqlFails.Exit);
        Assert.Contains(sqlFails.Calls, c => c.Contains("dropdb") && c.Contains("jarvis_restore_t1"));
        Assert.DoesNotContain(sqlFails.Calls, c => c.Contains("cp -a"));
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
        Assert.Equal(0, Pwsh(Manifest(f) + "; " + Protect(f, set)).Exit);
        var keysOut = Path.Combine(f.Root.FullName, "keys-out.json");
        string[] Base(string keys) => ["-NoProfile", "-NonInteractive", "-File", restore, "-ArchivePath", set, "-ProjectName", "iso", "-NewDatabaseName", "jarvis_restore_t1", "-KeysOutput", keys];

        var encrypted = Run("pwsh", Base(keysOut));
        Assert.NotEqual(0, encrypted.Exit); Assert.Contains("still encrypted", encrypted.Out);

        var identityLine = File.ReadAllLines(f.Identity).First(l => l.StartsWith("AGE-SECRET-KEY-"));
        var withIdentity = Run("pwsh", Base(identityLine));
        Assert.NotEqual(0, withIdentity.Exit); Assert.Contains("must never be given to this host", withIdentity.Out);

        var unknown = Run("pwsh", [.. Base(keysOut), "-IdentityPath", f.Identity]);
        Assert.NotEqual(0, unknown.Exit);
        Assert.False(File.Exists(keysOut));
    }

    [PosixFact]
    public void A_producer_that_fails_after_valid_sql_never_reaches_the_database()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-producer-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(dir.FullName, "bin")).FullName;
            var log = Path.Combine(dir.FullName, "psql.log");
            void Exe(string name, string body) { var p = Path.Combine(bin, name); File.WriteAllText(p, "#!/bin/sh\n" + body); File.SetUnixFileMode(p, (UnixFileMode)0b111_101_101); }
            // psql stand-in: records every SQL stream it receives and answers the marker read-back with the set id.
            Exe("psql", $"case \"$*\" in *-c*) echo set-x ;; *) while [ $# -gt 0 ]; do if [ \"$1\" = -f ]; then cat \"$2\" >> '{log}'; fi; shift; done ;; esac\n");
            var dump = Path.Combine(dir.FullName, "db.dump"); File.WriteAllText(dump, "synthetic");
            var script = Path.Combine(Scripts(), "restore-sql-atomic.sh");
            var env = new Dictionary<string, string> { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") };

            foreach (var producer in new[] {
                "echo 'CREATE TABLE public.\"HostingState\" (\"Id\" int);' > \"$4\"; exit 17\n",   // valid schema prefix, then failure
                "exit 17\n" })                                                                        // failure before any output
            {
                Exe("fake-pg-restore", producer);
                env["PG_RESTORE"] = Path.Combine(bin, "fake-pg-restore");
                var r = Run("sh", env, script, dump, "set-x");
                Assert.Equal(4, r.Exit);
                Assert.Contains("pg_restore did not complete", r.Out);
                Assert.False(File.Exists(log));                                                     // nothing was sent to the database
            }

            // E351-6: pg_restore completes, but reading its SQL fails after a valid prefix: no marker, no COMMIT, psql never starts.
            Exe("fake-pg-restore", "printf 'CREATE TABLE public.\"HostingState\" (\"Id\" int PRIMARY KEY);\\nCREATE TABLE later (x int);\\n' > \"$4\"\n");
            Exe("fake-cat", "head -n 1 \"$1\"; echo 'synthetic read error' >&2; exit 18\n");
            env["PG_RESTORE"] = Path.Combine(bin, "fake-pg-restore");
            env["JARVIS_TEST_CAT"] = Path.Combine(bin, "fake-cat");
            var readFail = Run("sh", env, script, dump, "set-x");
            Assert.Equal(5, readFail.Exit);
            Assert.Contains("could not be read completely", readFail.Out);
            Assert.DoesNotContain("Restored with marker", readFail.Out);
            Assert.False(File.Exists(log));
            env.Remove("JARVIS_TEST_CAT");

            Exe("fake-pg-restore", "echo 'SELECT 1;' > \"$4\"\n");                                  // control: a complete producer
            var ok = Run("sh", env, script, dump, "set-x");
            Assert.True(ok.Exit == 0, ok.Out);
            var sent = File.ReadAllText(log);
            Assert.StartsWith("BEGIN;", sent); Assert.Contains("set-x", sent); Assert.EndsWith("COMMIT;\n", sent);
        }
        finally { dir.Delete(true); }
    }

    [PosixDockerFact]
    public void A_root_owned_non_empty_volume_is_refused_and_left_byte_for_byte_unchanged()
    {
        var volume = "jarvis-test-busy-" + Guid.NewGuid().ToString("N")[..8];
        var empty = "jarvis-test-empty-" + Guid.NewGuid().ToString("N")[..8];
        var lib = Path.Combine(Scripts(), "recovery-set-lib.ps1");
        try
        {
            Assert.Equal(0, Run("docker", "volume", "create", volume).Exit);
            Assert.Equal(0, Run("docker", "volume", "create", empty).Exit);
            Assert.Equal(0, Run("docker", "run", "--rm", "--user", "0", "--entrypoint", "sh", "-v", volume + ":/r", "postgres:17", "-c",
                "mkdir -m 0700 /r/private && printf existing-bytes > /r/private/audio.enc && chmod 0600 /r/private/audio.enc && chmod 0700 /r").Exit);
            string Digest() => Run("docker", "run", "--rm", "--user", "0", "--entrypoint", "sh", "-v", volume + ":/r:ro", "postgres:17", "-c", "find /r -type f -exec sha256sum {} +").Out;
            var before = Digest();

            var refused = Run("pwsh", "-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference='Stop'; . '{lib}'; Assert-VolumeEmpty -Volume {volume} -Image postgres:17");
            Assert.NotEqual(0, refused.Exit); Assert.Contains("it is not empty", refused.Out);
            Assert.Equal(before, Digest());

            var accepted = Run("pwsh", "-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference='Stop'; . '{lib}'; Assert-VolumeEmpty -Volume {empty} -Image postgres:17");
            Assert.True(accepted.Exit == 0, accepted.Out);
        }
        finally { Run("docker", "volume", "rm", "-f", volume); Run("docker", "volume", "rm", "-f", empty); }
    }

    [PosixDockerFact]
    public void Recordings_are_restored_owned_by_the_app_user_who_can_read_and_delete_them_and_nobody_else_can()
    {
        // postgres:17 (already pulled for CI) stands in for the app image: its non-root user is 999.
        var volume = "jarvis-test-rec-" + Guid.NewGuid().ToString("N")[..8];
        var src = Directory.CreateTempSubdirectory("jarvis-rec-src-");
        try
        {
            Assert.Equal(0, Run("docker", "volume", "create", volume).Exit);
            var nested = Directory.CreateDirectory(Path.Combine(src.FullName, "epoch-1", "rec-a")).FullName;
            File.WriteAllBytes(Path.Combine(nested, "audio.enc"), [1, 2, 3]);
            File.SetUnixFileMode(Path.Combine(nested, "audio.enc"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllBytes(Path.Combine(src.FullName, "epoch-1", "index.enc"), [4, 5]);
            var lib = Path.Combine(Scripts(), "recovery-set-lib.ps1");

            // Control: a plain root copy (what docker cp does) is detected as unusable.
            Assert.Equal(0, Run("docker", "run", "--rm", "--user", "0", "--entrypoint", "sh", "-v", volume + ":/dst", "-v", src.FullName + ":/src:ro", "postgres:17", "-c", "cp -a /src/. /dst/ && chown -R 0:0 /dst").Exit);
            var control = Run("pwsh", "-NoProfile", "-Command", $". '{lib}'; Get-UsableRecordingCount -Volume {volume} -Image postgres:17 -Uid 999 -Gid 999");
            Assert.Equal("-1", control.Out.Trim());
            Assert.Equal(0, Run("docker", "run", "--rm", "--user", "0", "--entrypoint", "sh", "-v", volume + ":/r", "postgres:17", "-c", "rm -rf /r/*").Exit);

            var copied = Run("pwsh", "-NoProfile", "-Command", $"$ErrorActionPreference='Stop'; . '{lib}'; Copy-RecordingsToVolume -Volume {volume} -Image postgres:17 -Source '{src.FullName}' -Uid 999 -Gid 999; Get-UsableRecordingCount -Volume {volume} -Image postgres:17 -Uid 999 -Gid 999");
            Assert.True(copied.Exit == 0, copied.Out);
            Assert.Equal("2", copied.Out.Trim().Split('\n').Last().Trim());
            Assert.NotEqual(0, Run("docker", "run", "--rm", "--user", "65534:65534", "--entrypoint", "cat", "-v", volume + ":/r", "postgres:17", "/r/epoch-1/index.enc").Exit);
            Assert.Equal(0, Run("docker", "run", "--rm", "--user", "999:999", "--entrypoint", "sh", "-v", volume + ":/r", "postgres:17", "-c", "rm /r/epoch-1/rec-a/audio.enc && rmdir /r/epoch-1/rec-a").Exit);
        }
        finally { Run("docker", "volume", "rm", "-f", volume); src.Delete(true); }
    }
}

public sealed partial class PostgresSessionTests
{
    private static (int Exit, string Out) InPostgresImage(NpgsqlConnectionStringBuilder c, string dir, Dictionary<string, string>? extraEnv, params string[] command)
    {
        var args = new List<string> { "run", "--rm", "--network", "host", "-v", dir + ":/d", "-v", RecoverySetTests.Scripts() + ":/s:ro",
            "-e", "PGHOST=" + c.Host, "-e", "PGPORT=" + c.Port, "-e", "PGUSER=" + c.Username, "-e", "PGDATABASE=" + c.Database };
        if (!string.IsNullOrEmpty(c.Password)) args.AddRange(["-e", "PGPASSWORD=" + c.Password]);
        foreach (var (k, v) in extraEnv ?? []) args.AddRange(["-e", k + "=" + v]);
        args.Add("postgres:17"); args.AddRange(command);
        return RecoverySetTests.Run("docker", [.. args]);
    }

    [PosixPostgresFact]
    public async Task A_restore_commits_its_data_and_restored_marker_together_or_nothing()
    {
        await using var source = await TestDatabase.CreateAsync();
        var dir = Directory.CreateTempSubdirectory("jarvis-sql-");
        try
        {
            var src = new NpgsqlConnectionStringBuilder(source.ConnectionString);
            var dumped = InPostgresImage(src, dir.FullName, null, "pg_dump", "-Fc", "-f", "/d/db.dump");
            Assert.True(dumped.Exit == 0, dumped.Out);

            // Injected failure after the data and before the marker: nothing is kept, so no restored copy can pass as legacy.
            await using (var failed = await TestDatabase.CreateAsync(initializeSchema: false))
            {
                var r = InPostgresImage(new NpgsqlConnectionStringBuilder(failed.ConnectionString), dir.FullName,
                    new() { ["JARVIS_TEST_FAIL_AFTER_DATA"] = "1" }, "sh", "/s/restore-sql-atomic.sh", "/d/db.dump", "set-fail");
                Assert.Equal(3, r.Exit);
                await using var conn = new NpgsqlConnection(failed.ConnectionString); await conn.OpenAsync();
                await using var probe = new NpgsqlCommand("SELECT to_regclass('public.\"HostingState\"') IS NULL AND to_regclass('public.\"__EFMigrationsHistory\"') IS NULL", conn);
                Assert.True((bool)(await probe.ExecuteScalarAsync())!);
                await using var schema = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(failed.ConnectionString).Options);
                await Assert.ThrowsAnyAsync<Exception>(() => PostgresSchemaCompatibility.RequireCurrentAsync(schema));
            }

            // Producer failures (a complete valid script, or a truncated prefix, followed by a nonzero exit): nothing is sent.
            File.WriteAllText(Path.Combine(dir.FullName, "fake-full.sh"), "#!/bin/sh\npg_restore \"$@\"\nexit 17\n");
            File.WriteAllText(Path.Combine(dir.FullName, "fake-prefix.sh"), "#!/bin/sh\npg_restore \"$@\" && head -n 60 \"$4\" > \"$4.p\" && mv \"$4.p\" \"$4\"\nexit 17\n");
            foreach (var name in new[] { "fake-full.sh", "fake-prefix.sh" })
                File.SetUnixFileMode(Path.Combine(dir.FullName, name), (UnixFileMode)0b111_101_101);
            foreach (var fake in new[] { "/d/fake-full.sh", "/d/fake-prefix.sh" })
            {
                await using var target = await TestDatabase.CreateAsync(initializeSchema: false);
                var r = InPostgresImage(new NpgsqlConnectionStringBuilder(target.ConnectionString), dir.FullName,
                    new() { ["PG_RESTORE"] = fake }, "sh", "/s/restore-sql-atomic.sh", "/d/db.dump", "set-producer");
                Assert.True(r.Exit == 4, r.Out);
                Assert.Contains("pg_restore did not complete", r.Out);
                await using var conn = new NpgsqlConnection(target.ConnectionString); await conn.OpenAsync();
                await using var tables = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", conn);
                Assert.Equal(0L, (long)(await tables.ExecuteScalarAsync())!);
            }

            // E351-6: the complete SQL exists but reading it fails after a valid prefix (60 lines, then exit 18): nothing is kept.
            File.WriteAllText(Path.Combine(dir.FullName, "fake-cat.sh"), "#!/bin/sh\nhead -n 60 \"$1\"\nexit 18\n");
            File.SetUnixFileMode(Path.Combine(dir.FullName, "fake-cat.sh"), (UnixFileMode)0b111_101_101);
            await using (var target = await TestDatabase.CreateAsync(initializeSchema: false))
            {
                var r = InPostgresImage(new NpgsqlConnectionStringBuilder(target.ConnectionString), dir.FullName,
                    new() { ["JARVIS_TEST_CAT"] = "/d/fake-cat.sh" }, "sh", "/s/restore-sql-atomic.sh", "/d/db.dump", "set-read");
                Assert.True(r.Exit == 5, r.Out);
                await using var conn = new NpgsqlConnection(target.ConnectionString); await conn.OpenAsync();
                await using var tables = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'", conn);
                Assert.Equal(0L, (long)(await tables.ExecuteScalarAsync())!);
            }

            // Success: the data and the marker arrive together; the copy refuses authority after a restart until promoted.
            await using (var restored = await TestDatabase.CreateAsync(initializeSchema: false))
            {
                var r = InPostgresImage(new NpgsqlConnectionStringBuilder(restored.ConnectionString), dir.FullName, null, "sh", "/s/restore-sql-atomic.sh", "/d/db.dump", "set-ok");
                Assert.True(r.Exit == 0, r.Out);
                await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(restored.ConnectionString).Options);
                var state = await HostingStates.ReadAsync(db);
                Assert.Equal("set-ok", state.RestoredSetId);
                Assert.Null(HostingRoles.DecideRole(null, state).Authority);
                Assert.Null(HostingRoles.DecideRole(HostingRoles.Authoritative, state).Authority);
                Assert.Equal(HostingAuthority.Isolated, HostingRoles.DecideRole(HostingRoles.Isolated, state).Authority);
            }
        }
        finally { dir.Delete(true); }
    }
}
