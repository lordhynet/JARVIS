using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Jarvis.Api;
using Jarvis.Api.Integrations;
using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Mail;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0094 slice 1 on PostgreSQL: the same sign-in round trip, the stored row, erasure and the rollback rule.
public sealed partial class PostgresSessionTests
{
    private const string BeforeMail = "20261218050531_WorkoutEntries";

    [PostgresFact]
    public async Task Mail_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        var google = new FakeGoogle();
        using (var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        using (var host = root.WithWebHostBuilder(b => MailAccountTests.Configure(b, google)))
        {
            await MailAccountTests.Exercise(host, google);
            // The stored row holds the protected token only: no refresh token, access token or verifier in any column.
            await using (var db = SchemaContext(database.ConnectionString))
            {
                var rows = await db.MailAccounts.AsNoTracking().ToListAsync();
                Assert.Single(rows);
                var text = string.Join("|", rows.Select(r => string.Join("|", r.Address, r.Label, r.Scopes, Convert.ToBase64String(r.TokenCiphertext ?? []))));
                Assert.DoesNotContain("refresh-", text); Assert.DoesNotContain("access-", text);
            }
            await MailAccountTests.Erase(host, google);
            await using (var db = SchemaContext(database.ConnectionString)) Assert.Equal(0, await db.MailAccounts.CountAsync());
            // The database refuses a connected row without a token.
            await using (var db = SchemaContext(database.ConnectionString))
            {
                db.MailAccounts.Add(new MailAccountRow { OwnerScope = "owner", Id = Guid.NewGuid(), Provider = "google", Address = "a@example.com", Label = "x",
                    Scopes = MailAccounts.ReadScope, State = MailAccounts.Connected, Revision = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            }
        }
        // Going down refuses while an account is stored and works on an empty table.
        await using (var db = SchemaContext(database.ConnectionString))
        {
            db.MailAccounts.Add(new MailAccountRow { OwnerScope = "owner", Id = Guid.NewGuid(), Provider = "google", Address = "a@example.com", Label = "x",
                Scopes = MailAccounts.ReadScope, State = MailAccounts.NeedsSignIn, Revision = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            Assert.Contains("MailAccounts", (await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeMail))).MessageText);
            await db.MailAccounts.ExecuteDeleteAsync();
            await db.Database.GetService<IMigrator>().MigrateAsync(BeforeMail); Assert.Equal(BeforeMail, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.MailAccounts.CountAsync());
        }
    }
}

/// <summary>A stand-in for Google's token, profile and revoke endpoints. Nothing here reaches the network.</summary>
public sealed class MailRevocationTests
{
    private sealed class SlowGoogle(TimeSpan delay) : IGoogleMailClient
    {
        public async Task<bool> RevokeAsync(string token, CancellationToken ct) { await Task.Delay(delay, CancellationToken.None); return true; }
        public Task<GoogleTokens> ExchangeCodeAsync(string code, string verifier, CancellationToken ct) => throw new NotSupportedException();
        public Task<GoogleTokens?> RefreshAsync(string refreshToken, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> ProfileAddressAsync(string accessToken, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_erasure_whose_revocations_outlast_the_wait_reports_every_one_unconfirmed()
    {
        var revocations = new MailRevocations(new SlowGoogle(TimeSpan.FromSeconds(5))) { EraseWait = TimeSpan.FromMilliseconds(200) };
        var request = Guid.NewGuid();
        revocations.StartErasure(request, new MailErasureHandoff(["one", "two"], 1));
        Assert.Equal(3, await revocations.UnconfirmedAfterErasureAsync(request, CancellationToken.None));
        Assert.Null(await revocations.UnconfirmedAfterErasureAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Kept_erasure_results_drop_the_oldest_first()
    {
        var revocations = new MailRevocations(new SlowGoogle(TimeSpan.Zero));
        var requests = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var request in requests) revocations.StartErasure(request, new MailErasureHandoff(["token"], 0));
        foreach (var request in requests[..4]) Assert.Null(await revocations.UnconfirmedAfterErasureAsync(request, CancellationToken.None));
        foreach (var request in requests[4..]) Assert.Equal(0, await revocations.UnconfirmedAfterErasureAsync(request, CancellationToken.None));
    }
}

public sealed class FakeGoogle
{
    public sealed record Call(string Method, string Url, string? Bearer, IReadOnlyDictionary<string, string> Form);
    public readonly ConcurrentQueue<Call> Calls = new();
    /// <summary>Authorization code → what the token endpoint returns for it.</summary>
    public readonly ConcurrentDictionary<string, (string Access, string? Refresh, string Scope)> Codes = new();
    /// <summary>Access token → the profile address.</summary>
    public readonly ConcurrentDictionary<string, string> Profiles = new();
    /// <summary>Refresh token → a refreshed access token (and optionally a rotated refresh token). A missing entry is invalid_grant.</summary>
    public readonly ConcurrentDictionary<string, (string Access, string? Refresh)> Refreshes = new();
    public volatile bool RevokeWorks = true;

    public IEnumerable<string> Revoked => Calls.Where(c => c.Url == GoogleMailClient.RevokeEndpoint.ToString()).Select(c => c.Form["token"]);

    public void Grant(string code, string address, string scope)
    {
        Codes[code] = ("access-" + code, "refresh-" + code, scope); Profiles["access-" + code] = address;
    }

    public async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
    {
        var form = new Dictionary<string, string>();
        if (request.Content is not null)
        {
            var parsed = HttpUtility.ParseQueryString(await request.Content.ReadAsStringAsync());
            foreach (var key in parsed.AllKeys) form[key!] = parsed[key]!;
        }
        var url = request.RequestUri!.ToString();
        Calls.Enqueue(new(request.Method.Method, url, request.Headers.Authorization?.Parameter, form));
        if (url == GoogleMailClient.RevokeEndpoint.ToString()) return new(RevokeWorks ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        if (url == GoogleMailClient.ProfileEndpoint.ToString())
            return request.Headers.Authorization?.Parameter is { } bearer && Profiles.TryGetValue(bearer, out var address)
                ? Json(HttpStatusCode.OK, new { emailAddress = address, messagesTotal = 1 }) : Json(HttpStatusCode.Unauthorized, new { error = "invalid" });
        if (url == GoogleMailClient.TokenEndpoint.ToString())
        {
            if (form["grant_type"] == "authorization_code")
                return Codes.TryGetValue(form["code"], out var t)
                    ? Json(HttpStatusCode.OK, t.Refresh is null
                        ? new Dictionary<string, object> { ["access_token"] = t.Access, ["token_type"] = "Bearer", ["expires_in"] = 3599, ["scope"] = t.Scope }
                        : new Dictionary<string, object> { ["access_token"] = t.Access, ["refresh_token"] = t.Refresh, ["token_type"] = "Bearer", ["expires_in"] = 3599, ["scope"] = t.Scope })
                    : Json(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
            if (form["grant_type"] == "refresh_token")
                return Refreshes.TryGetValue(form["refresh_token"], out var r)
                    ? Json(HttpStatusCode.OK, r.Refresh is null
                        ? new Dictionary<string, object> { ["access_token"] = r.Access, ["token_type"] = "Bearer", ["expires_in"] = 3599 }
                        : new Dictionary<string, object> { ["access_token"] = r.Access, ["refresh_token"] = r.Refresh, ["token_type"] = "Bearer", ["expires_in"] = 3599 })
                    : Json(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        }
        return new(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
}

/// <summary>ADR 0094 slice 1: Gmail sign-in, connected accounts, the protected refresh token, disconnecting, export and erasure.</summary>
public sealed class MailAccountTests
{
    internal const string ClientId = "client-123.apps.googleusercontent.com", ClientSecret = "fixture-client-secret", Redirect = "https://jarvis.example/mail-callback.html";
    private const string Both = MailAccounts.ReadScope + " " + MailAccounts.SendScope;
    private static readonly string MailKey = Convert.ToBase64String(Enumerable.Repeat((byte)57, 32).ToArray());

    internal static void Configure(IWebHostBuilder builder, FakeGoogle google, bool configured = true, bool keys = true)
    {
        if (configured)
        {
            builder.UseSetting(MailGoogleSettings.ClientIdKey, ClientId); builder.UseSetting(MailGoogleSettings.ClientSecretKey, ClientSecret);
            builder.UseSetting(MailGoogleSettings.RedirectUriKey, Redirect);
        }
        if (keys) { builder.UseSetting(ConfigKeys.ProtectedRecords + ":ActiveKeyId", "mail"); builder.UseSetting(ConfigKeys.ProtectedRecords + ":Keys:mail", MailKey); }
        builder.ConfigureTestServices(s => s.AddHttpClient(GoogleMailClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => new StubHttpHandler(google.Handle)));
    }

    private static WebApplicationFactory<Program> Host(JarvisApiFactory root, FakeGoogle google, bool configured = true, bool keys = true) =>
        root.WithWebHostBuilder(b => Configure(b, google, configured, keys));

    private static HttpClient OwnerKeyClient(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(); client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(client); return client;
    }

    private static async Task<long> Epoch(HttpClient client) => (await client.GetFromJsonAsync<PrivacyStatus>("/api/privacy/status"))!.Epoch;

    /// <summary>An enrolled owner browser with a fresh mail.manage elevation and the data epoch.</summary>
    internal static async Task<HttpClient> Owner(WebApplicationFactory<Program> host, bool elevate = true)
    {
        var browser = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host));
        if (elevate) browser.DefaultRequestHeaders.Add(BrowserOwnerAccess.ElevationHeader, (await BrowserEnrollmentTests.Elevate(browser, MailAccountService.ManageScope)).Token);
        browser.DefaultRequestHeaders.Add(CompanionHeaders.DataEpoch, (await Epoch(browser)).ToString());
        return browser;
    }

    private static async Task<(string State, string Challenge, Dictionary<string, string> Query)> Start(HttpClient browser, string label)
    {
        using var response = await browser.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest(label));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var start = (await response.Content.ReadFromJsonAsync<MailSignInStart>())!;
        var url = new Uri(start.AuthorizationUrl);
        Assert.Equal(MailAccountService.AuthorizationEndpoint, url.GetLeftPart(UriPartial.Path));
        var parsed = HttpUtility.ParseQueryString(url.Query); var query = parsed.AllKeys.ToDictionary(k => k!, k => parsed[k]!);
        return (query["state"], query["code_challenge"], query);
    }

    private static Task<HttpResponseMessage> Complete(HttpClient browser, string code, string state) =>
        browser.PostAsJsonAsync("/api/mail/google/complete", new CompleteMailSignInRequest(code, state));

    private static async Task<MailAccountView> Connect(HttpClient browser, FakeGoogle google, string label, string code, string address, string scope = Both)
    {
        google.Grant(code, address, scope);
        var (state, _, _) = await Start(browser, label);
        using var response = await Complete(browser, code, state);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("refresh-", text); Assert.DoesNotContain("access-", text);
        return (await response.Content.ReadFromJsonAsync<MailAccountView>())!;
    }

    private static Task<HttpResponseMessage> Disconnect(HttpClient browser, Guid id, int revision) =>
        browser.PostAsJsonAsync($"/api/mail/accounts/{id}/disconnect", new DisconnectMailAccountRequest(revision));

    /// <summary>
    /// The round trip both stores run: sign-in with PKCE, read-only grants, refusals, the account limit, signing in again, disconnecting
    /// with and without Google's confirmation, checking, "sign in again" and export. Fewer than 20 mail changes, the owner's rate limit.
    /// </summary>
    internal static async Task Exercise(WebApplicationFactory<Program> host, FakeGoogle google)
    {
        using var browser = await Owner(host);

        // Start: Google's consent address with the configured client, offline access, PKCE S256 and both Gmail scopes.
        google.Grant("code-a", "Gideon.Example@Gmail.com", Both);
        var (state, challenge, query) = await Start(browser, "  Personal  ");
        Assert.Equal(ClientId, query["client_id"]); Assert.Equal(Redirect, query["redirect_uri"]); Assert.Equal("code", query["response_type"]);
        Assert.Equal(Both, query["scope"]); Assert.Equal("offline", query["access_type"]); Assert.Equal("consent", query["prompt"]);
        Assert.Equal("false", query["include_granted_scopes"]); Assert.Equal("S256", query["code_challenge_method"]); Assert.Equal(43, state.Length);
        Assert.DoesNotContain(ClientSecret, string.Join("&", query.Values));

        MailAccountView personal;
        using (var response = await Complete(browser, "code-a", state))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); personal = (await response.Content.ReadFromJsonAsync<MailAccountView>())!;
        }
        var exchange = google.Calls.Single(c => c.Form.GetValueOrDefault("grant_type") == "authorization_code");
        Assert.Equal("code-a", exchange.Form["code"]); Assert.Equal(ClientId, exchange.Form["client_id"]); Assert.Equal(ClientSecret, exchange.Form["client_secret"]);
        Assert.Equal(Redirect, exchange.Form["redirect_uri"]);
        Assert.Equal(challenge, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Form["code_verifier"]))));
        Assert.Equal("access-code-a", google.Calls.Single(c => c.Url == GoogleMailClient.ProfileEndpoint.ToString()).Bearer);
        Assert.Equal(("gideon.example@gmail.com", "Personal", MailAccounts.Connected, 1, true), (personal.Address, personal.Label, personal.State, personal.Revision, personal.CanSend));
        Assert.Equal(MailAccounts.RequestedScopes, personal.Scopes);

        // A state works once.
        using (var replay = await Complete(browser, "code-a", state)) Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        // Reading only: connected read-only. Without reading: nothing is connected, and nothing is revoked.
        var jobs = await Connect(browser, google, "Jobs", "code-b", "jobs@example.com", MailAccounts.ReadScope);
        Assert.False(jobs.CanSend); Assert.Equal([MailAccounts.ReadScope], jobs.Scopes);
        google.Grant("code-c", "send-only@example.com", MailAccounts.SendScope);
        var sendOnly = await Start(browser, "Send only");
        using (var refused = await Complete(browser, "code-c", sendOnly.State)) Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.DoesNotContain("refresh-code-c", google.Revoked);

        // Three accounts at most: a fourth is refused and its new grant revoked at Google.
        var spare = await Connect(browser, google, "Spare", "code-d", "spare@example.com");
        google.Grant("code-e", "extra@example.com", Both);
        var extra = await Start(browser, "Extra");
        using (var refused = await Complete(browser, "code-e", extra.State)) Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("refresh-code-e", google.Revoked);

        // Signing in again to a connected address keeps the account and takes the new label and token.
        var again = await Connect(browser, google, "Main", "code-f", "GIDEON.example@gmail.com");
        Assert.Equal((personal.Id, 2, "Main"), (again.Id, again.Revision, again.Label));

        // Status: three accounts, and no token anywhere in what the browser sees.
        var statusText = await browser.GetStringAsync("/api/mail/status");
        Assert.DoesNotContain("refresh-", statusText); Assert.DoesNotContain("access-", statusText); Assert.DoesNotContain(ClientSecret, statusText);
        var status = (await browser.GetFromJsonAsync<MailStatusView>("/api/mail/status"))!;
        Assert.True(status.Configured); Assert.Equal(3, status.Accounts.Count); Assert.Equal(MailLimits.Accounts, status.MaxAccounts);

        // Disconnect: a stale revision is refused; then the account goes first and Google is asked to revoke its token.
        using (var stale = await Disconnect(browser, jobs.Id, 7)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var removed = await Disconnect(browser, jobs.Id, jobs.Revision))
        {
            var receipt = (await removed.Content.ReadFromJsonAsync<MailDisconnectResult>())!;
            Assert.Equal(("confirmed", (string?)null, "Jobs"), (receipt.Revocation, receipt.Advice, receipt.Label));
        }
        Assert.Contains("refresh-code-b", google.Revoked);
        Assert.Equal(2, (await browser.GetFromJsonAsync<MailStatusView>("/api/mail/status"))!.Accounts.Count);

        // Check: the access token in memory is used for the profile; once it's gone, the refresh token is used, and a rotated one kept.
        using (var checkedNow = await browser.PostAsync($"/api/mail/accounts/{again.Id}/check", null)) Assert.Equal(HttpStatusCode.OK, checkedNow.StatusCode);
        Assert.DoesNotContain(google.Calls, c => c.Form.GetValueOrDefault("grant_type") == "refresh_token");
        host.Services.GetRequiredService<MailAccessTokens>().Clear();
        google.Refreshes["refresh-code-f"] = ("access-rotated", "refresh-rotated"); google.Profiles["access-rotated"] = "gideon.example@gmail.com";
        MailAccountView rotated;
        using (var checkedNow = await browser.PostAsync($"/api/mail/accounts/{again.Id}/check", null)) rotated = (await checkedNow.Content.ReadFromJsonAsync<MailAccountView>())!;
        Assert.Equal((MailAccounts.Connected, 3), (rotated.State, rotated.Revision));

        // E421-1: Google refuses the access token held in memory (401). Check drops it, refreshes once and keeps the new one.
        var held = host.Services.GetRequiredService<MailAccessTokens>();
        Assert.Equal("access-rotated", held.Get(again.Id, 3));
        google.Profiles.TryRemove("access-rotated", out _);
        google.Refreshes["refresh-rotated"] = ("access-fresh", null); google.Profiles["access-fresh"] = "gideon.example@gmail.com";
        MailAccountView recovered;
        using (var checkedNow = await browser.PostAsync($"/api/mail/accounts/{again.Id}/check", null)) recovered = (await checkedNow.Content.ReadFromJsonAsync<MailAccountView>())!;
        Assert.Equal((MailAccounts.Connected, 3), (recovered.State, recovered.Revision));
        Assert.Equal("access-fresh", held.Get(again.Id, 3));

        // E421-1: the owner removed JARVIS at Google, so the held access token is refused (401) and the refresh is refused
        // (invalid_grant). Without clearing anything by hand, the account says "sign in again" at once and holds no token.
        google.Profiles.TryRemove("access-fresh", out _); google.Refreshes.TryRemove("refresh-rotated", out _);
        MailAccountView refusedCheck;
        using (var checkedNow = await browser.PostAsync($"/api/mail/accounts/{again.Id}/check", null)) refusedCheck = (await checkedNow.Content.ReadFromJsonAsync<MailAccountView>())!;
        Assert.Equal((MailAccounts.NeedsSignIn, 4, false), (refusedCheck.State, refusedCheck.Revision, refusedCheck.CanSend));
        Assert.Null(held.Get(again.Id, 3)); Assert.Null(held.Get(again.Id, 4));
        Assert.Equal("refresh-rotated", google.Calls.Last(c => c.Form.GetValueOrDefault("grant_type") == "refresh_token").Form["refresh_token"]);

        // Export: account details, never a token.
        using var owner = host.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(owner);
        var exportText = await owner.GetStringAsync("/api/privacy/export");
        Assert.DoesNotContain("refresh-", exportText); Assert.DoesNotContain("access-", exportText); Assert.DoesNotContain("ciphertext", exportText, StringComparison.OrdinalIgnoreCase);
        using var exported = System.Text.Json.JsonDocument.Parse(exportText);
        var mail = exported.RootElement.GetProperty("mailAccounts").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetGuid());
        Assert.Equal(2, mail.Count);
        Assert.Equal(MailAccounts.NeedsSignIn, mail[again.Id].GetProperty("state").GetString());
        Assert.Equal(("spare@example.com", "Spare", MailAccounts.Connected), (mail[spare.Id].GetProperty("address").GetString(), mail[spare.Id].GetProperty("label").GetString(), mail[spare.Id].GetProperty("state").GetString()));
        Assert.Equal(["id", "provider", "label", "address", "scopes", "state", "connectedAt", "updatedAt"], mail[spare.Id].EnumerateObject().Select(p => p.Name));

        // Disconnecting an account that holds no token needs no revocation.
        using (var removed = await Disconnect(browser, again.Id, refusedCheck.Revision))
            Assert.Equal("not-needed", (await removed.Content.ReadFromJsonAsync<MailDisconnectResult>())!.Revocation);
    }

    /// <summary>Erasure deletes every account and token, then asks Google to revoke; the reply counts what Google didn't confirm.</summary>
    internal static async Task Erase(WebApplicationFactory<Program> host, FakeGoogle google)
    {
        using var owner = host.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(owner);
        var before = (await owner.GetFromJsonAsync<PrivacyStatus>("/api/privacy/status"))!;
        owner.DefaultRequestHeaders.Add(CompanionHeaders.DataEpoch, before.Epoch.ToString());
        google.RevokeWorks = false;
        using var erased = await owner.PostAsJsonAsync("/api/privacy/erase", new EraseCoreRequest(Guid.NewGuid(), before.Revision, PrivacyData.ErasePhrase));
        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        Assert.Equal(1, (await erased.Content.ReadFromJsonAsync<PrivacyStatus>())!.UnconfirmedMailRevocations);
        Assert.Contains("refresh-code-d", google.Revoked);
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).MailAccounts);
        Assert.Equal(0, host.Services.GetRequiredService<MailAccessTokens>().Count);
        google.RevokeWorks = true;
    }

    [Fact]
    public async Task Mail_in_memory()
    {
        var google = new FakeGoogle();
        using var root = new JarvisApiFactory(); using var host = Host(root, google);
        await Exercise(host, google);
        await Erase(host, google);
    }

    [Fact]
    public async Task Unconfirmed_disconnect_and_erasure_with_confirmed_revocation()
    {
        var google = new FakeGoogle();
        using var root = new JarvisApiFactory(); using var host = Host(root, google);
        using var browser = await Owner(host);
        await Connect(browser, google, "Personal", "code-a", "a@example.com");
        // Google doesn't confirm: the account is gone anyway, and the receipt says how to remove access by hand.
        var work = await Connect(browser, google, "Work", "code-c", "c@example.com");
        google.RevokeWorks = false;
        using (var removed = await Disconnect(browser, work.Id, work.Revision))
        {
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            var receipt = (await removed.Content.ReadFromJsonAsync<MailDisconnectResult>())!;
            Assert.Equal("unconfirmed", receipt.Revocation); Assert.Equal(MailAccounts.AccessAdvice, receipt.Advice);
        }
        google.RevokeWorks = true;
        Assert.Contains("refresh-code-c", google.Revoked);
        Assert.Single((await browser.GetFromJsonAsync<MailStatusView>("/api/mail/status"))!.Accounts);
        // A sign-in started before the erasure is forgotten by it.
        var signIns = host.Services.GetRequiredService<MailSignIns>();
        signIns.Add(new(PrivacyData.Hash("pending"), "verifier", "device", "credential", 1, "Later", DateTimeOffset.UtcNow.AddMinutes(5)));
        using var owner = OwnerKeyClient(host);
        var before = (await owner.GetFromJsonAsync<PrivacyStatus>("/api/privacy/status"))!;
        owner.DefaultRequestHeaders.Add(CompanionHeaders.DataEpoch, before.Epoch.ToString());
        using var erased = await owner.PostAsJsonAsync("/api/privacy/erase", new EraseCoreRequest(Guid.NewGuid(), before.Revision, PrivacyData.ErasePhrase));
        var text = await erased.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, erased.StatusCode); Assert.DoesNotContain("unconfirmedMailRevocations", text);
        Assert.Contains("refresh-code-a", google.Revoked);
        Assert.Equal(400, Assert.Throws<DomainException>(() => signIns.Take("pending", "device", "credential", 1)).StatusCode);
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).MailAccounts);
    }

    [Fact]
    public async Task Routes_require_the_owner_browser_step_up_and_the_epoch()
    {
        var google = new FakeGoogle();
        using var root = new JarvisApiFactory(); using var host = Host(root, google);
        using (var anonymous = host.CreateClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/mail/status")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
        }
        // A browser without a mail.manage elevation is refused, also with another scope.
        using (var plain = await Owner(host, elevate: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
            plain.DefaultRequestHeaders.Add(BrowserOwnerAccess.ElevationHeader, (await BrowserEnrollmentTests.Elevate(plain, "privacy.manage")).Token);
            Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await plain.GetAsync("/api/mail/status")).StatusCode);
        }
        // The owner key alone, without an enrolled browser, can't sign in: the sign-in must belong to a browser.
        using (var key = OwnerKeyClient(host))
        {
            key.DefaultRequestHeaders.Add(CompanionHeaders.DataEpoch, (await Epoch(key)).ToString());
            using var refused = await key.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("enrolled owner browser", await refused.Content.ReadAsStringAsync());
        }
        using var browser = await Owner(host);
        browser.DefaultRequestHeaders.Remove(CompanionHeaders.DataEpoch);
        Assert.Equal((HttpStatusCode)428, (await browser.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
        browser.DefaultRequestHeaders.Add(CompanionHeaders.DataEpoch, (await Epoch(browser)).ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("<script>"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Complete(browser, "code", "short")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Complete(browser, "code", new string('a', 43))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Disconnect(browser, Guid.NewGuid(), 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync($"/api/mail/accounts/{Guid.NewGuid()}/check", null)).StatusCode);
        Assert.Empty(google.Calls);

        // Another browser can't finish this browser's sign-in, and doesn't use it up.
        using var other = await Owner(host);
        google.Grant("code-x", "x@example.com", Both);
        var (state, _, _) = await Start(browser, "Mine");
        Assert.Equal(HttpStatusCode.Forbidden, (await Complete(other, "code-x", state)).StatusCode);
        Assert.Empty(google.Calls);
        Assert.Equal(HttpStatusCode.OK, (await Complete(browser, "code-x", state)).StatusCode);
    }

    [Fact]
    public async Task Without_settings_or_a_protected_key_nothing_starts()
    {
        var google = new FakeGoogle();
        using (var root = new JarvisApiFactory())
        using (var host = Host(root, google, configured: false))
        {
            using var browser = await Owner(host);
            var status = (await browser.GetFromJsonAsync<MailStatusView>("/api/mail/status"))!;
            Assert.False(status.Configured); Assert.Equal(MailGoogleConfig.NotSetUp, status.Problem); Assert.Empty(status.Accounts);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Complete(browser, "code", new string('a', 43))).StatusCode);
        }
        using (var root = new JarvisApiFactory())
        using (var host = Host(root, google, keys: false))
        {
            using var browser = await Owner(host);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.PostAsJsonAsync("/api/mail/google/sign-in", new StartMailSignInRequest("x"))).StatusCode);
        }
        Assert.Empty(google.Calls);
    }

    [Theory]
    [InlineData(null, null, null, false, true)]
    [InlineData("id", "secret", Redirect, true, false)]
    [InlineData("id", "secret", "http://localhost:5000/mail-callback.html", true, false)]
    [InlineData("id", "secret", "http://jarvis.example/mail-callback.html", false, false)]
    [InlineData("id", "secret", "https://jarvis.example/other.html", false, false)]
    [InlineData("id", "secret", "https://jarvis.example/mail-callback.html?x=1", false, false)]
    [InlineData("id", "secret", "https://user@jarvis.example/mail-callback.html", false, false)]
    [InlineData("id", "", Redirect, false, false)]
    [InlineData("", "secret", Redirect, false, false)]
    public void Settings_are_checked(string? id, string? secret, string? redirect, bool configured, bool notSetUp)
    {
        var config = MailGoogleConfig.From(id, secret, redirect);
        Assert.Equal(configured, config.Configured);
        Assert.Equal(notSetUp, config.Problem == MailGoogleConfig.NotSetUp);
        if (!configured) Assert.Equal(503, Assert.Throws<DomainException>(() => config.Require()).StatusCode);
        Assert.DoesNotContain("secret", config.ToString());
    }

    [Fact]
    public void Account_rules()
    {
        Assert.Equal("my jobs", MailAccounts.Label("  my   jobs "));
        foreach (var bad in new[] { null, "", "   ", new string('a', 41), "<b>", "-lead" })
            Assert.Equal(400, Assert.Throws<DomainException>(() => MailAccounts.Label(bad)).StatusCode);
        Assert.Equal("a.b@example.com", MailAccounts.Address(" A.B@Example.COM "));
        foreach (var bad in new[] { null, "", "nobody", "a@b", "a b@example.com", "<a@example.com>" })
            Assert.Equal(502, Assert.Throws<DomainException>(() => MailAccounts.Address(bad)).StatusCode);
        Assert.Equal([MailAccounts.ReadScope], MailAccounts.GrantedScopes("openid " + MailAccounts.ReadScope + " https://mail.google.com/"));
        Assert.Equal(MailAccounts.RequestedScopes, MailAccounts.GrantedScopes(MailAccounts.SendScope + " " + MailAccounts.ReadScope));
        Assert.Empty(MailAccounts.GrantedScopes(null));

        var tokens = new MailRefreshTokens(ForgeExportFixture.Protector());
        MailAccountRecord Account(string address, string label, int revision = 1, Guid? id = null)
        {
            var key = id ?? Guid.NewGuid(); var at = DateTimeOffset.Parse("2026-12-19T10:00:00Z");
            return new(MailAccounts.OwnerScope, key, MailAccounts.Google, address, label, [MailAccounts.ReadScope], MailAccounts.Connected, at, at, revision,
                tokens.Protect(MailAccounts.OwnerScope, key, 1, revision, "refresh"));
        }
        var a = Account("a@example.com", "A"); var b = Account("b@example.com", "B"); var c = Account("c@example.com", "C");
        MailAccountStorage.RequireSavable(c, [a, b]);
        int Refused(MailAccountRecord record, MailAccountRecord[] existing) => Assert.Throws<DomainException>(() => MailAccountStorage.RequireSavable(record, existing)).StatusCode;
        Assert.Equal(409, Refused(Account("d@example.com", "D"), [a, b, c]));
        Assert.Equal(409, Refused(Account("a@example.com", "Other"), [a]));
        Assert.Equal(409, Refused(Account("z@example.com", "a"), [a]));
        Assert.Equal(409, Refused(a with { Revision = 3 }, [a]));
        Assert.Equal(409, Refused(a with { Revision = 2, Address = "moved@example.com" }, [a]));
        Assert.Equal(400, Refused(a with { Token = null }, []));
        Assert.Equal(400, Refused(a with { State = MailAccounts.NeedsSignIn }, []));
        Assert.Equal(400, Refused(a with { Scopes = [MailAccounts.SendScope] }, []));
        Assert.Equal(400, Refused(a with { Address = "A@example.com" }, []));
        MailAccountStorage.RequireSavable(MailAccounts.SignInAgain(a, a.UpdatedAt.AddMinutes(1)), [a]);
        Assert.Equal(404, Assert.Throws<DomainException>(() => MailAccountStorage.RequireDeletable(null, 1)).StatusCode);
        Assert.Equal(409, Assert.Throws<DomainException>(() => MailAccountStorage.RequireDeletable(a, 2)).StatusCode);
        Assert.False(MailAccounts.CanSend(a)); Assert.True(MailAccounts.CanSend(a with { Scopes = MailAccounts.RequestedScopes }));
        Assert.False(MailAccounts.CanSend(MailAccounts.SignInAgain(a with { Scopes = MailAccounts.RequestedScopes }, a.UpdatedAt)));
        Assert.DoesNotContain(typeof(MailAccountExport).GetProperties(), p => p.Name.Contains("Token"));
    }

    [Fact]
    public void Refresh_tokens_open_only_for_their_account_epoch_and_revision()
    {
        var tokens = new MailRefreshTokens(ForgeExportFixture.Protector());
        var id = Guid.NewGuid(); var at = DateTimeOffset.UtcNow;
        var account = new MailAccountRecord(MailAccounts.OwnerScope, id, MailAccounts.Google, "a@example.com", "A", [MailAccounts.ReadScope], MailAccounts.Connected, at, at, 2,
            tokens.Protect(MailAccounts.OwnerScope, id, 5, 2, "refresh-secret"));
        Assert.Equal("refresh-secret", tokens.Unprotect(account, 5));
        Assert.DoesNotContain("refresh-secret", Encoding.ASCII.GetString(account.Token!.Envelope.Ciphertext));
        Assert.Equal(409, Assert.Throws<DomainException>(() => tokens.Unprotect(account, 6)).StatusCode);
        Assert.Equal(409, Assert.Throws<DomainException>(() => tokens.Unprotect(account with { Revision = 3 }, 5)).StatusCode);
        Assert.Equal(409, Assert.Throws<DomainException>(() => tokens.Unprotect(account with { Id = Guid.NewGuid() }, 5)).StatusCode);
        Assert.Equal(409, Assert.Throws<DomainException>(() => tokens.Unprotect(account with { Token = account.Token with { Epoch = 6 } }, 6)).StatusCode);
        Assert.Null(tokens.TryUnprotect(account, 6));
        Assert.Equal(404, Assert.Throws<DomainException>(() => tokens.Unprotect(account with { Token = null }, 5)).StatusCode);
        Assert.Equal(502, Assert.Throws<DomainException>(() => tokens.Protect(MailAccounts.OwnerScope, id, 5, 1, "has space")).StatusCode);
        Assert.Equal(502, Assert.Throws<DomainException>(() => tokens.Protect(MailAccounts.OwnerScope, id, 5, 1, new string('a', 4097))).StatusCode);
        // A different key can't open it.
        var otherKey = new ProtectedRecordProtector(() => new() { ActiveKeyId = "new", Keys = new Dictionary<string, string> { ["new"] = Convert.ToBase64String(Enumerable.Repeat((byte)99, 32).ToArray()) } });
        Assert.Equal(409, Assert.Throws<DomainException>(() => new MailRefreshTokens(otherKey).Unprotect(account, 5)).StatusCode);
        Assert.DoesNotContain("refresh", new GoogleTokens("access-x", "refresh-y", "", 1).ToString());
        Assert.DoesNotContain("refresh", new MailErasureHandoff(["refresh-y"], 0).ToString());
        Assert.DoesNotContain("verifier", new MailSignIn("h", "verifier-x", "d", "c", 1, "l", at).ToString());
    }

    [Fact]
    public void Sign_ins_are_single_use_browser_bound_and_expire()
    {
        var clock = new ForgeClock(); var signIns = new MailSignIns(clock);
        MailSignIn New(string state, long epoch = 1) => new(PrivacyData.Hash(state), "v-" + state, "device", "credential", epoch, "L", clock.Now + MailAccounts.SignInLifetime);
        int Refused(string state, string device = "device", long epoch = 1) => Assert.Throws<DomainException>(() => signIns.Take(state, device, "credential", epoch)).StatusCode;
        signIns.Add(New("one"));
        Assert.Equal(403, Refused("one", "other"));
        Assert.Equal("v-one", signIns.Take("one", "device", "credential", 1).CodeVerifier);
        Assert.Equal(400, Refused("one"));
        signIns.Add(New("old"));
        clock.Now += TimeSpan.FromMinutes(10);
        Assert.Equal(400, Refused("old"));
        signIns.Add(New("erased", epoch: 1));
        Assert.Equal(409, Refused("erased", epoch: 2)); Assert.Equal(400, Refused("erased"));
        for (var i = 0; i < MailSignIns.MaxPending + 1; i++) { signIns.Add(New("s" + i)); clock.Now += TimeSpan.FromSeconds(1); }
        Assert.Equal(400, Refused("s0"));
        Assert.Equal("v-s8", signIns.Take("s8", "device", "credential", 1).CodeVerifier);
        signIns.Clear(); Assert.Equal(400, Refused("s7"));

        var access = new MailAccessTokens(clock); var id = Guid.NewGuid();
        access.Set(id, 1, "access", 120);
        Assert.Equal("access", access.Get(id, 1)); Assert.Null(access.Get(id, 2));
        clock.Now += TimeSpan.FromSeconds(61); Assert.Null(access.Get(id, 1));
    }

    [Fact]
    public async Task Google_client_refuses_what_it_cannot_use()
    {
        HttpResponseMessage reply = new(HttpStatusCode.OK);
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting(MailGoogleSettings.ClientIdKey, ClientId); b.UseSetting(MailGoogleSettings.ClientSecretKey, ClientSecret); b.UseSetting(MailGoogleSettings.RedirectUriKey, Redirect);
            b.ConfigureTestServices(s => s.AddHttpClient(GoogleMailClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => new StubHttpHandler(_ => Task.FromResult(reply))));
        });
        var client = host.Services.GetRequiredService<IGoogleMailClient>();
        HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        reply = Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");
        Assert.Equal(400, (await Assert.ThrowsAsync<DomainException>(() => client.ExchangeCodeAsync("c", "v", default))).StatusCode);
        reply = Json(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");
        Assert.Null(await client.RefreshAsync("r", default));
        reply = Json(HttpStatusCode.InternalServerError, "{}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.RefreshAsync("r", default))).StatusCode);
        reply = new(HttpStatusCode.OK) { Content = new StringContent("<html>", Encoding.UTF8, "text/html") };
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ExchangeCodeAsync("c", "v", default))).StatusCode);
        reply = Json(HttpStatusCode.OK, "{\"access_token\":\"a\",\"token_type\":\"mac\",\"expires_in\":10}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ExchangeCodeAsync("c", "v", default))).StatusCode);
        reply = Json(HttpStatusCode.OK, "{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"refresh_token\":5}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ExchangeCodeAsync("c", "v", default))).StatusCode);
        reply = Json(HttpStatusCode.OK, "{\"emailAddress\":\"" + new string('a', GoogleMailClient.MaxResponseBytes) + "\"}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ProfileAddressAsync("a", default))).StatusCode);
        reply = Json(HttpStatusCode.OK, "{\"messagesTotal\":1}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ProfileAddressAsync("a", default))).StatusCode);
        // E421-1: a refused access token (401) is told apart from an outage; anything else that is not OK stays a 502.
        reply = Json(HttpStatusCode.Unauthorized, "{\"error\":\"invalid\"}");
        Assert.Null(await client.ProfileAddressAsync("a", default));
        reply = Json(HttpStatusCode.Forbidden, "{}");
        Assert.Equal(502, (await Assert.ThrowsAsync<DomainException>(() => client.ProfileAddressAsync("a", default))).StatusCode);
        reply = Json(HttpStatusCode.OK, "{\"access_token\":\"a\",\"token_type\":\"Bearer\",\"expires_in\":60,\"scope\":\"x\"}");
        Assert.Equal(("a", null, "x", 60), await client.RefreshAsync("r", default) is { } t ? (t.AccessToken, t.RefreshToken, t.Scope, t.ExpiresInSeconds) : default);
        reply = new(HttpStatusCode.BadRequest);
        Assert.False(await client.RevokeAsync("r", default));
        reply = new(HttpStatusCode.OK);
        Assert.True(await client.RevokeAsync("r", default));
    }
}
