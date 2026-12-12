using System.Diagnostics;

namespace Jarvis.Tests;

/// <summary>Runs only where a POSIX bash is the default (Linux CI); on Windows "bash" may resolve to WSL with another filesystem.</summary>
public sealed class PosixFactAttribute : FactAttribute
{
    public PosixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "POSIX shell scripts run on Linux CI."; }
}

/// <summary>Linux with passwordless sudo and setpriv (GitHub's Ubuntu runners): used for the real file-permission check.</summary>
public sealed class PosixSudoFactAttribute : FactAttribute
{
    public PosixSudoFactAttribute()
    {
        if (OperatingSystem.IsWindows()) { Skip = "POSIX only."; return; }
        try
        {
            using var p = Process.Start(new ProcessStartInfo("sudo", "-n true") { RedirectStandardError = true })!;
            p.WaitForExit(10_000);
            if (p.ExitCode != 0 || !File.Exists("/usr/bin/setpriv")) Skip = "Needs passwordless sudo and setpriv.";
        }
        catch { Skip = "Needs passwordless sudo and setpriv."; }
    }
}

/// <summary>Linux with OpenSSH server tools; otherwise reported as skipped, never as a silent pass.</summary>
public sealed class PosixSshdFactAttribute : FactAttribute
{
    public PosixSshdFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "POSIX only.";
        else if (!File.Exists("/usr/sbin/sshd") || !File.Exists("/usr/bin/ssh-keygen")) Skip = "Needs /usr/sbin/sshd and ssh-keygen.";
    }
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

    private static (int Exit, string Out, string Err) Bash(params string[] args) => BashWithPath(null, args);

    private static (int Exit, string Out, string Err) BashWithPath(string? prependPath, params string[] args)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Scripts() };
        if (prependPath is not null) start.Environment["PATH"] = prependPath + ":" + Environment.GetEnvironmentVariable("PATH");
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
        Assert.Contains("/etc/ssh/sshd_config.d/00-jarvis.conf", output);
        var dropIn = File.ReadAllText(Path.Combine(Scripts(), "sshd-00-jarvis.conf"));
        Assert.Contains("PasswordAuthentication no", dropIn); Assert.Contains("KbdInteractiveAuthentication no", dropIn);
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

    private static string TempJson(DirectoryInfo dir, string name, string json)
    {
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, json);
        return path;
    }

    [PosixFact]
    public void Serve_refuses_an_invalid_port_before_any_reset()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-port-");
        try
        {
            var cases = new[] { "0", "65536", "99999", "-1", "5185.5", "\"5185\"", "\"x\"", "null", "[]" };
            foreach (var (value, i) in cases.Select((v, i) => (v, i)))
            {
                var settings = TempJson(dir, $"p{i}.json", $$"""{ "Hosting": { "Role": "authoritative" }, "Server": { "HttpPort": {{value}} } }""");
                var result = Bash("configure-serve.sh", "--role", "authoritative", "--settings", settings, "--dry-run");
                Assert.Equal(6, result.Exit);
                Assert.DoesNotContain("reset", result.Out);
            }
            var missing = TempJson(dir, "missing.json", """{ "Hosting": { "Role": "authoritative" }, "Server": {} }""");
            Assert.Equal(6, Bash("configure-serve.sh", "--role", "authoritative", "--settings", missing, "--dry-run").Exit);
            foreach (var port in new[] { "1", "65535" })
            {
                var ok = Bash("configure-serve.sh", "--role", "authoritative", "--settings",
                    TempJson(dir, $"ok{port}.json", $$"""{ "Hosting": { "Role": "authoritative" }, "Server": { "HttpPort": {{port}} } }"""), "--dry-run");
                Assert.Equal(0, ok.Exit);
                Assert.Contains($"http://127.0.0.1:{port}", ok.Out);
            }
        }
        finally { dir.Delete(true); }
    }

    [PosixFact]
    public void Install_settings_refuses_a_bad_role_or_a_root_identity_before_installing()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-settings-");
        try
        {
            var target = Path.Combine(dir.FullName, "out", "appsettings.json");
            foreach (var role in new[] { "null", "\"\"", "\"Isolated\"", "{}", "\"true\"" })
            {
                var source = TempJson(dir, "bad.json", $$"""{ "Hosting": { "Role": {{role}} } }""");
                Assert.Equal(5, Bash("install-settings.sh", source, "--target", target, "--uid", "1654", "--gid", "1654", "--dry-run").Exit);
            }
            var good = TempJson(dir, "good.json", """{ "Hosting": { "Role": "isolated" } }""");
            Assert.Equal(6, Bash("install-settings.sh", good, "--target", target, "--uid", "0", "--gid", "0", "--dry-run").Exit);
            var dry = Bash("install-settings.sh", good, "--target", target, "--uid", "1654", "--gid", "1654", "--dry-run");
            Assert.Equal(0, dry.Exit);
            Assert.Contains("-o root -g 1654 -m 0640", dry.Out);
            Assert.False(File.Exists(target));
        }
        finally { dir.Delete(true); }
    }

    [PosixSudoFact]
    public void Installed_settings_are_readable_by_the_app_identity_and_not_by_others()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-perm-");
        try
        {
            var source = TempJson(dir, "settings.json", """{ "Hosting": { "Role": "isolated" }, "Synthetic": true }""");
            var target = "/tmp/jarvis-perm-" + Guid.NewGuid().ToString("N") + "/appsettings.json";
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);   // an ordinary existing directory: only the file decides access
            var start = new ProcessStartInfo("sudo") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Scripts() };
            foreach (var a in new[] { "-n", "bash", "install-settings.sh", source, "--target", target, "--uid", "1654", "--gid", "1654", "--verify", "setpriv" })
                start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(60_000);
            Assert.True(p.ExitCode == 0, output);
            Assert.Contains("Readable by 1654:1654; not by 65534", output);
            using var cleanup = Process.Start("sudo", ["-n", "rm", "-rf", Path.GetDirectoryName(target)!]); cleanup.WaitForExit(10_000);
        }
        finally { dir.Delete(true); }
    }

    // A fake docker that records every call and answers "id -u/-g" with 1654; a read check succeeds only for 1654.
    private static DirectoryInfo DockerSpy()
    {
        var dir = Directory.CreateTempSubdirectory("jarvis-docker-spy-");
        var spy = Path.Combine(dir.FullName, "docker");
        File.WriteAllText(spy, "#!/usr/bin/env bash\nprintf '%s\\n' \"$*\" >> \"$(dirname \"$0\")/calls.log\"\n" +
            "case \"$*\" in *'id '*'-u'*|*'-u') echo 1654 ;; *'-g') echo 1654 ;; *'--user 1654:1654'*) exit 0 ;; *) exit 1 ;; esac\n");
        File.SetUnixFileMode(spy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    [PosixFact]
    public void A_settings_preview_runs_no_docker_command_and_writes_nothing()
    {
        var spy = DockerSpy(); var dir = Directory.CreateTempSubdirectory("jarvis-preview-");
        try
        {
            var good = TempJson(dir, "good.json", """{ "Hosting": { "Role": "isolated" } }""");
            var target = Path.Combine(dir.FullName, "out", "appsettings.json");
            var result = BashWithPath(spy.FullName, "install-settings.sh", good, "--image", "jarvis-api:test", "--target", target, "--dry-run");
            Assert.Equal(0, result.Exit);
            Assert.False(File.Exists(Path.Combine(spy.FullName, "calls.log")));   // zero docker executions
            Assert.False(File.Exists(target));
            Assert.Contains("PREVIEW ONLY, nothing verified", result.Out);
            Assert.Contains("image-gid", result.Out); Assert.Contains("-m 0640", result.Out);   // the shell escapes the placeholder
        }
        finally { spy.Delete(true); dir.Delete(true); }
    }

    [PosixSudoFact]
    public void The_docker_read_check_discards_the_bytes_inside_the_container_with_logging_off()
    {
        var spy = DockerSpy(); var dir = Directory.CreateTempSubdirectory("jarvis-dockercheck-");
        try
        {
            var source = TempJson(dir, "settings.json", """{ "Hosting": { "Role": "isolated" }, "Marker": "SYNTHETIC-SECRET-7f3a" }""");
            var target = "/tmp/jarvis-dockercheck-" + Guid.NewGuid().ToString("N") + "/appsettings.json";
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var start = new ProcessStartInfo("sudo") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Scripts() };
            foreach (var a in new[] { "-n", "env", "PATH=" + spy.FullName + ":/usr/bin:/bin:/usr/sbin:/sbin", "bash", "install-settings.sh", source,
                         "--image", "jarvis-api:test", "--target", target })
                start.ArgumentList.Add(a);
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); p.WaitForExit(60_000);
            Assert.True(p.ExitCode == 0, output);
            Assert.DoesNotContain("SYNTHETIC-SECRET-7f3a", output);
            var calls = File.ReadAllLines(Path.Combine(spy.FullName, "calls.log"));
            Assert.All(calls, c => Assert.Contains("--log-driver none", c));
            var reads = calls.Where(c => c.Contains("/probe")).ToList();
            Assert.Equal(2, reads.Count);   // the app identity, then 65534
            Assert.All(reads, c => Assert.Contains("cat /probe >/dev/null 2>&1", c));
            using var cleanup = Process.Start("sudo", ["-n", "rm", "-rf", Path.GetDirectoryName(target)!]); cleanup.WaitForExit(10_000);
        }
        finally { spy.Delete(true); dir.Delete(true); }
    }

    [PosixSshdFact]
    public void Ssh_check_refuses_a_match_block_or_any_login_that_keeps_passwords()
    {
        const string sshd = "/usr/sbin/sshd";
        var dir = Directory.CreateTempSubdirectory("jarvis-sshcheck-");
        try
        {
            var conf = Directory.CreateDirectory(Path.Combine(dir.FullName, "conf.d"));
            var key = Path.Combine(dir.FullName, "host_ed25519");
            using (var keygen = Process.Start("/usr/bin/ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-f", key])) keygen!.WaitForExit(30_000);
            var main = Path.Combine(dir.FullName, "sshd_config");
            File.WriteAllText(main, $"Include {conf.FullName}/*.conf\nHostKey {key}\n");
            File.Copy(Path.Combine(Scripts(), "sshd-00-jarvis.conf"), Path.Combine(conf.FullName, "00-jarvis.conf"));
            File.WriteAllText(Path.Combine(conf.FullName, "50-cloud-init.conf"), "PasswordAuthentication yes\nKbdInteractiveAuthentication yes\n");
            (int Exit, string Out, string Err) Check() => Bash("check-sshd.sh", "--config", main, "--sshd", sshd, "--users", "root ubuntu");

            Assert.Equal(0, Check().Exit);   // the global 50-versus-00 case passes

            var userMatch = Path.Combine(conf.FullName, "70-user.conf");
            File.WriteAllText(userMatch, "Match User ubuntu\n    PasswordAuthentication yes\n");
            var refusedUser = Check(); Assert.Equal(4, refusedUser.Exit); Assert.Contains("Match block", refusedUser.Err);
            File.Delete(userMatch);

            var address = Path.Combine(conf.FullName, "70-address.conf");
            File.WriteAllText(address, "Match Address 198.51.100.0/24\n    KbdInteractiveAuthentication yes\n");   // not a sampled address
            var refusedAddress = Check(); Assert.Equal(4, refusedAddress.Exit); Assert.Contains("Match block", refusedAddress.Err);
            File.Delete(address);
            // Quoted values are valid sshd syntax; each auth directive, quoted, in an unsampled tailnet range, refuses.
            foreach (var directive in new[] { "PasswordAuthentication", "KbdInteractiveAuthentication", "ChallengeResponseAuthentication" })
            {
                File.WriteAllText(address, "Match Address 100.64.88.0/24\n    " + directive + " \"yes\"\n");
                var quoted = Check(); Assert.Equal(4, quoted.Exit); Assert.Contains("other than no", quoted.Err);
            }
            // E350-8: assignment and quoted keyword spellings that sshd accepts, for auth keywords and for Match itself.
            foreach (var fixture in new[]
            {
                "Match Address 100.64.88.0/24\n    PasswordAuthentication=yes\n    KbdInteractiveAuthentication=yes\n",
                "Match Address 100.64.88.0/24\n    \"PasswordAuthentication\" yes\n",
                "Match=Address 100.64.88.0/24\n    PasswordAuthentication yes\n    KbdInteractiveAuthentication yes\n",
                "Match Address 100.64.88.0/24\n    KbdInteractiveAuthentication = yes\n"
            })
            {
                File.WriteAllText(address, fixture);
                var spelled = Check(); Assert.Equal(4, spelled.Exit); Assert.Contains("other than no", spelled.Err);
            }
            File.WriteAllText(address, "Match Address 100.64.88.0/24\n    PasswordAuthentication=no\n    \"KbdInteractiveAuthentication\" \"no\"\n");
            Assert.Equal(0, Check().Exit);   // the same spellings with "no" pass
            File.Delete(address);
            Assert.Equal(0, Check().Exit);

            // A drop-in that includes a second file holding the Match: refused as a nested Include, before reload.
            var leaf = Path.Combine(dir.FullName, "leaf.conf");
            File.WriteAllText(leaf, "Match Address 198.51.100.0/24\n    PasswordAuthentication yes\n");
            var nested = Path.Combine(conf.FullName, "70-nested.conf");
            File.WriteAllText(nested, $"Include {leaf}\n");
            var refusedNested = Check(); Assert.Equal(4, refusedNested.Exit); Assert.Contains("nested Include", refusedNested.Err);
            File.Delete(nested);

            // A Match block in the main file that includes a file with the directive: refused as an Include inside a Match block.
            File.WriteAllText(main, $"Include {conf.FullName}/*.conf\nHostKey {key}\nMatch Address 198.51.100.0/24\n    Include {leaf}\n");
            var refusedInMatch = Check(); Assert.Equal(4, refusedInMatch.Exit); Assert.Contains("Include inside a Match", refusedInMatch.Err);

            // A relative Include path is refused rather than guessed.
            File.WriteAllText(main, $"Include conf.d/*.conf\nHostKey {key}\n");
            var refusedRelative = Check(); Assert.Equal(4, refusedRelative.Exit);
        }
        finally { dir.Delete(true); }
    }

    [PosixSshdFact]
    public void The_ssh_drop_in_wins_over_a_later_password_enabling_snippet()
    {
        const string sshd = "/usr/sbin/sshd";
        var dir = Directory.CreateTempSubdirectory("jarvis-sshd-");
        try
        {
            var conf = Directory.CreateDirectory(Path.Combine(dir.FullName, "conf.d"));
            var key = Path.Combine(dir.FullName, "host_ed25519");
            using (var keygen = Process.Start("/usr/bin/ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-f", key])) keygen!.WaitForExit(30_000);
            var main = Path.Combine(dir.FullName, "sshd_config");
            File.WriteAllText(main, $"Include {conf.FullName}/*.conf\nHostKey {key}\n");
            File.WriteAllText(Path.Combine(conf.FullName, "50-cloud-init.conf"), "PasswordAuthentication yes\nKbdInteractiveAuthentication yes\n");

            string Effective()
            {
                var start = new ProcessStartInfo(sshd) { RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "-T", "-f", main, "-C", "user=root,host=admin,addr=100.64.0.1" }) start.ArgumentList.Add(a);
                using var p = Process.Start(start)!; var text = p.StandardOutput.ReadToEnd(); p.WaitForExit(30_000); return text;
            }

            // The old name (60-...) loses to the earlier snippet; the shipped 00-jarvis.conf wins.
            File.Copy(Path.Combine(Scripts(), "sshd-00-jarvis.conf"), Path.Combine(conf.FullName, "60-jarvis.conf"));
            Assert.Contains("passwordauthentication yes", Effective());
            File.Delete(Path.Combine(conf.FullName, "60-jarvis.conf"));
            File.Copy(Path.Combine(Scripts(), "sshd-00-jarvis.conf"), Path.Combine(conf.FullName, "00-jarvis.conf"));
            var effective = Effective();
            Assert.Contains("passwordauthentication no", effective);
            Assert.Contains("kbdinteractiveauthentication no", effective);
        }
        finally { dir.Delete(true); }
    }

    // A minimal model of Tailscale ACL accept rules: users own their untagged devices; tags name tagged devices; "*" matches all.
    private sealed record Device(string? User, string? Tag, string? Host = null);
    // Host aliases (names in "hosts", no "@" and no "tag:") select a device by its IP; users select their untagged devices.
    private static bool Selects(string selector, Device d) => selector == "*" ||
        (selector.StartsWith("tag:") ? d.Tag == selector : selector.Contains('@') ? d.Tag is null && d.User == selector : d.Host == selector);
    private static bool Allows(System.Text.Json.JsonElement policy, Device src, Device dst, int port) =>
        policy.GetProperty("acls").EnumerateArray().Any(rule =>
            rule.GetProperty("action").GetString() == "accept" &&
            rule.GetProperty("src").EnumerateArray().Any(s => Selects(s.GetString()!, src)) &&
            rule.GetProperty("dst").EnumerateArray().Any(d =>
            {
                var text = d.GetString()!; var at = text.LastIndexOf(':');
                var ports = text[(at + 1)..]; var selector = text[..at];
                return Selects(selector, dst) && (ports == "*" || ports.Split(',').Contains(port.ToString()));
            }));

    private static Device Named(string selector) =>
        selector.StartsWith("tag:") ? new(null, selector) : selector.Contains('@') ? new(selector, null) : new(null, null, selector);

    private static List<string> FailedPolicyTests(System.Text.Json.JsonElement policy)
    {
        var failures = new List<string>();
        foreach (var test in policy.GetProperty("tests").EnumerateArray())
        {
            var src = Named(test.GetProperty("src").GetString()!);
            foreach (var (kind, expected) in new[] { ("accept", true), ("deny", false) })
                if (test.TryGetProperty(kind, out var list))
                    foreach (var target in list.EnumerateArray())
                    {
                        var text = target.GetString()!; var at = text.LastIndexOf(':');
                        if (Allows(policy, src, Named(text[..at]), int.Parse(text[(at + 1)..])) != expected) failures.Add($"{test.GetProperty("src")} {kind} {text}");
                    }
        }
        return failures;
    }

    [Fact]
    public void The_tailnet_template_isolates_the_clone_and_a_leftover_wildcard_fails_its_tests()
    {
        var json = File.ReadAllText(Path.Combine(Scripts(), "tailnet-policy.template.json"));
        using var template = System.Text.Json.JsonDocument.Parse(json);
        Assert.Empty(FailedPolicyTests(template.RootElement));
        // E350-7: the Dell stays an owner device and is the admin host by IP; it keeps Core HTTPS and gets SSH. A phone gets neither isolated port.
        var dell = new Device("owner@example.com", null, "jarvis-admin"); var phone = new Device("owner@example.com", null);
        Assert.True(Allows(template.RootElement, dell, Named("tag:jarvis-core"), 443));
        Assert.True(Allows(template.RootElement, dell, Named("tag:jarvis-isolated"), 22));
        Assert.True(Allows(template.RootElement, phone, dell, 443));          // phones still reach the Dell during the rehearsal
        Assert.False(Allows(template.RootElement, phone, Named("tag:jarvis-isolated"), 22));
        Assert.False(Allows(template.RootElement, phone, Named("tag:jarvis-isolated"), 443));
        Assert.False(json.Contains("tag:admin"));
        Assert.False(template.RootElement.TryGetProperty("grants", out _));
        Assert.DoesNotContain("\"*\"", json);
        Assert.DoesNotContain("*:*", json);

        // The common default rule kept beside the template: the phone could reach the isolated clone, so its tests fail.
        var withDefault = json.Replace("\"acls\": [", "\"acls\": [\n    { \"action\": \"accept\", \"src\": [\"*\"], \"dst\": [\"*:*\"] },");
        using var broad = System.Text.Json.JsonDocument.Parse(withDefault);
        var failures = FailedPolicyTests(broad.RootElement);
        Assert.Contains("owner@example.com deny tag:jarvis-isolated:22", failures);
        Assert.Contains("owner@example.com deny tag:jarvis-isolated:443", failures);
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
