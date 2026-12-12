using System.Diagnostics;

namespace Jarvis.Tests;

/// <summary>Runs only where a POSIX bash is the default (Linux CI); on Windows "bash" may resolve to WSL with another filesystem.</summary>
public sealed class PosixFactAttribute : FactAttribute
{
    public PosixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "POSIX shell scripts run on Linux CI."; }
}

/// <summary>ADR 0078 slice 3: the cloud host scripts are dry-run checked and fail closed. No command is executed for real.</summary>
public sealed class CloudHostScriptTests
{
    private static string Scripts()
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            var candidate = Path.Combine(root.FullName, "scripts", "cloud-host");
            if (File.Exists(Path.Combine(candidate, "setup-host.sh"))) return candidate;
        }
        throw new InvalidOperationException("scripts/cloud-host was not found.");
    }

    private static (int Exit, string Out, string Err) Bash(params string[] args)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Scripts() };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60_000), "script timed out");
        return (process.ExitCode, output.Result, error.Result);
    }

    [Fact]
    public void The_scripts_are_stored_with_unix_line_endings()
    {
        foreach (var file in Directory.GetFiles(Scripts(), "*.sh"))
            Assert.DoesNotContain('\r', File.ReadAllText(file));
    }

    [PosixFact]
    public void The_scripts_parse() { foreach (var f in new[] { "setup-host.sh", "configure-serve.sh" }) Assert.Equal(0, Bash("-n", f).Exit); }

    [PosixFact]
    public void Setup_dry_run_closes_inbound_ports_bounds_logs_and_keeps_ssh_to_keys()
    {
        var (exit, output, _) = Bash("setup-host.sh", "--dry-run");
        Assert.Equal(0, exit);
        Assert.Contains("ufw default deny incoming", output);
        Assert.Contains("ufw allow in on tailscale0", output);
        Assert.Contains("\"max-size\": \"10m\"", output);
        Assert.Contains("PasswordAuthentication no", output);
        Assert.Contains("systemctl enable --now containerd docker", output);
        Assert.Contains("install -d -m 0700 -o root -g root /opt/jarvis", output);
        Assert.DoesNotContain("funnel", output, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(0, Bash("setup-host.sh", "--yes").Exit);
    }

    [PosixFact]
    public void Serve_refuses_any_role_but_the_two_exact_values()
    {
        foreach (var role in new[] { "", "Isolated", "authoritative ", "true", "isoltaed" })
            Assert.Equal(2, Bash("configure-serve.sh", "--role", role, "--dry-run").Exit);
        var isolated = Bash("configure-serve.sh", "--role", "isolated", "--dry-run");
        Assert.Equal(0, isolated.Exit);
        Assert.Contains("tailscale funnel reset", isolated.Out); Assert.Contains("tailscale serve reset", isolated.Out);
        Assert.DoesNotContain("--https", isolated.Out);
    }

    [PosixFact]
    public void Serve_as_authoritative_requires_the_settings_to_say_authoritative()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-serve-");
        try
        {
            string Settings(string role, string port = "5185")
            {
                var path = Path.Combine(dir.FullName, role + port + ".json");
                File.WriteAllText(path, $$"""{ "Hosting": { "Role": "{{role}}" }, "Server": { "HttpPort": {{port}} } }""");
                return path;
            }
            Assert.Equal(4, Bash("configure-serve.sh", "--role", "authoritative", "--settings", Path.Combine(dir.FullName, "missing.json"), "--dry-run").Exit);
            Assert.Equal(5, Bash("configure-serve.sh", "--role", "authoritative", "--settings", Settings("isolated"), "--dry-run").Exit);
            Assert.Equal(6, Bash("configure-serve.sh", "--role", "authoritative", "--settings", Settings("authoritative", "\"x\""), "--dry-run").Exit);
            var ok = Bash("configure-serve.sh", "--role", "authoritative", "--settings", Settings("authoritative"), "--dry-run");
            Assert.Equal(0, ok.Exit);
            Assert.Contains("tailscale serve --bg --https=443 http://127.0.0.1:5185", ok.Out);
            Assert.DoesNotContain("funnel --bg", ok.Out);
        }
        finally { dir.Delete(true); }
    }
}
