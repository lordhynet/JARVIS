using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Jarvis.Tests;

/// <summary>ADR 0073 slice 2: the two owner-run modes as real processes, the way restore-drill.ps1 runs them. Synthetic keys only.</summary>
public sealed partial class PostgresSessionTests
{
    private static async Task<(int Exit, string Output)> InvokeCore(string configuredDatabase, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing"; start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        start.Environment["Jarvis__StorageProvider"] = "Postgres";
        start.Environment["ConnectionStrings__Jarvis"] = configuredDatabase;
        start.Environment["Jarvis__ApiKey"] = JarvisApiFactory.TestKey;
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await process.WaitForExitAsync(timeout.Token);
            _ = await errors;
            return (process.ExitCode, await output);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static string KeysFile(string keyId, byte[] key)
    {
        var path = Path.Combine(Path.GetTempPath(), "jarvis-drill-keys-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { ProtectedRecords = new { ActiveKeyId = keyId, Keys = new Dictionary<string, string> { [keyId] = Convert.ToBase64String(key) } } }));
        return path;
    }

    [PostgresFact]
    public async Task RestoreDrill_commands_write_with_the_configured_keys_and_verify_only_the_named_restored_copy()
    {
        await using var live = await TestDatabase.CreateAsync();
        await using var copy = await TestDatabase.CreateAsync(prefix: "jarvis_restore_t");
        var copyName = new NpgsqlConnectionStringBuilder(copy.ConnectionString).Database!;
        var key = RandomNumberGenerator.GetBytes(32);
        var configuredKeys = new Dictionary<string, string> {
            ["ProtectedRecords__ActiveKeyId"] = "k1", ["ProtectedRecords__Keys__k1"] = Convert.ToBase64String(key) };

        // --write-protected-marker writes into the configured database with the configured key and prints no nonce.
        var written = await InvokeCore(copy.ConnectionString, configuredKeys, "--write-protected-marker");
        Assert.Equal(0, written.Exit);
        var line = Assert.Single(written.Output.Split('\n'), l => l.TrimStart().StartsWith("{\"Revision\"", StringComparison.Ordinal));
        Assert.Equal(new ProtectedMarkerWritten(1, "k1"), JsonSerializer.Deserialize<ProtectedMarkerWritten>(line.Trim()));
        Assert.Equal("{\"Revision\":1,\"KeyId\":\"k1\"}", line.Trim());   // the result line carries no payload or nonce

        var retained = KeysFile("k1", key); var wrong = KeysFile("k1", RandomNumberGenerator.GetBytes(32));
        try {
            // The configured database is "live" (no marker); verification must read only the named copy.
            var passed = await InvokeCore(live.ConnectionString, null, "--verify-protected-records", retained, copyName);
            Assert.Equal(0, passed.Exit);
            Assert.Contains("\"Passed\":true", passed.Output);
            Assert.Equal(2, (await InvokeCore(live.ConnectionString, null, "--verify-protected-records", wrong, copyName)).Exit);
            Assert.NotEqual(0, (await InvokeCore(live.ConnectionString, null, "--verify-protected-records", retained, "jarvis")).Exit);
            Assert.NotEqual(0, (await InvokeCore(live.ConnectionString, null, "--verify-protected-records", retained)).Exit);
            Assert.NotEqual(0, (await InvokeCore(live.ConnectionString, null, "--migrate-only", "--write-protected-marker")).Exit);
        }
        finally { File.Delete(retained); File.Delete(wrong); }

        await using var liveDb = new MarkerFactory(live.ConnectionString).CreateDbContext();
        Assert.Equal(0, await liveDb.ProtectedMarkers.CountAsync());   // nothing was written to the configured database

        // The drill's count query runs against a current schema and sees the marker, with counts only.
        string? scripts = null;
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null && scripts is null; root = root.Parent)
            if (File.Exists(Path.Combine(root.FullName, "scripts", "drill-counts.sql"))) scripts = Path.Combine(root.FullName, "scripts");
        Assert.NotNull(scripts);
        await using var connection = new NpgsqlConnection(copy.ConnectionString); await connection.OpenAsync();
        await using var count = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(scripts!, "drill-counts.sql")), connection);
        using var counts = JsonDocument.Parse((string)(await count.ExecuteScalarAsync())!);
        Assert.Equal(1, counts.RootElement.GetProperty("ProtectedMarkers").GetInt32());
        Assert.Equal(0, counts.RootElement.GetProperty("ForgeCheckIns").GetInt32());
        Assert.Equal(1, counts.RootElement.GetProperty("PrivacyControls").GetInt32());
        Assert.All(counts.RootElement.EnumerateObject(), p => Assert.Equal(JsonValueKind.Number, p.Value.ValueKind));
    }
}
