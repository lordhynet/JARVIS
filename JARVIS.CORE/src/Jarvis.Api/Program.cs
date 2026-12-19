using Jarvis.Contracts;
using System.Reflection;
using Jarvis.Api.Operations;
using Jarvis.Api.Notifications;
using System.Text.Json.Serialization;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Hubs;
using Jarvis.Api.Security;
using Jarvis.Orchestrator.Travel;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Jarvis.Api;
using Jarvis.Api.Integrations;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.RateLimiting;
using Jarvis.Orchestrator.Cqrs.Integrations;
using Jarvis.Orchestrator.Workflows;

// Operator/CI diagnostic only: canonical decoding without configuration, credentials or AI calls.
if (args.Length == 2 && args[0] == "--verify-audio-file")
{
    var prepared = await new AudioDurationProbe(new ConfigurationBuilder().Build()).PrepareAsync(args[1], CancellationToken.None);
    try { Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { prepared.Seconds, Bytes = new FileInfo(prepared.Path).Length })); }
    finally { File.Delete(prepared.Path); }
    return;
}
if (args.Contains("--health-probe", StringComparer.Ordinal))
{
    try
    {
        using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        var port = settings.RootElement.GetProperty("Server").GetProperty(OperatingSystem.IsWindows() ? "Windows" : "Container").GetProperty("HttpPort").GetInt32();
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var response = await probe.GetAsync($"http://127.0.0.1:{port}/health/ready");
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch { Environment.ExitCode = 1; }
    return;
}
// Explicit operator command; strip the valueless flag before configuration parsing.
var migrateOnly = args.Contains("--migrate-only", StringComparer.Ordinal);
if (migrateOnly) args = args.Where(x => x != "--migrate-only").ToArray();
// ADR 0073: owner-run D1 modes. --write-protected-marker uses the live settings; --verify-protected-records <keys.json> is read-only
// against a restored jarvis_restore_* copy, with the retained keys file's ProtectedRecords section. Both print content-free JSON.
// The restored database is named on the command line (--verify-protected-records <keys.json> <database>), so no settings copy is needed.
var writeMarker = args.Contains("--write-protected-marker", StringComparer.Ordinal);
if (writeMarker) args = args.Where(x => x != "--write-protected-marker").ToArray();
string? verifyKeys = null, verifyDatabase = null;
var verifyAt = Array.IndexOf(args, "--verify-protected-records");
if (verifyAt >= 0)
{
    Guard.Require(verifyAt + 2 < args.Length && ProtectedMarkers.IsRestoreDatabase(args[verifyAt + 2]), 400,
        "Use --verify-protected-records <retained keys file> <jarvis_restore_* database>.");
    verifyKeys = Path.GetFullPath(args[verifyAt + 1]); verifyDatabase = args[verifyAt + 2];
    args = args.Where((_, i) => i < verifyAt || i > verifyAt + 2).ToArray();
}
// ADR 0078: owner-run hosting modes. --hosting-mark-restored <set id> (the restore tooling), --hosting-clear-restored (cutover on the
// new host), --hosting-retire (cutover on the old host) and --hosting-unretire (the rollback runbook). Each prints content-free JSON.
string? hostingAction = null, hostingSetId = null;
foreach (var flag in new[] { "--hosting-clear-restored", "--hosting-retire", "--hosting-unretire" })
    if (args.Contains(flag, StringComparer.Ordinal)) { Guard.Require(hostingAction is null, 400, "Use one hosting mode at a time."); hostingAction = flag; args = args.Where(x => x != flag).ToArray(); }
var markAt = Array.IndexOf(args, "--hosting-mark-restored");
if (markAt >= 0)
{
    Guard.Require(hostingAction is null && markAt + 1 < args.Length && HostingStates.IsSetId(args[markAt + 1]), 400,
        "Use --hosting-mark-restored <recovery-set id> on its own.");
    hostingAction = "--hosting-mark-restored"; hostingSetId = args[markAt + 1];
    args = args.Where((_, i) => i < markAt || i > markAt + 1).ToArray();
}
Guard.Require(new[] { migrateOnly, writeMarker, verifyKeys is not null, hostingAction is not null }.Count(x => x) <= 1, 400, "Use one command-line mode at a time.");
var builder = WebApplication.CreateBuilder(args);
var testing = builder.Environment.IsEnvironment("Testing");
var fixtureOverrides = testing ? builder.Configuration.AsEnumerable().ToList() : null;
builder.Configuration.Sources.Clear();
if (testing)
{
    builder.Configuration.AddJsonStream(typeof(Program).Assembly.GetManifestResourceStream("Jarvis.DefaultSettings")!);
    builder.Configuration.AddInMemoryCollection(fixtureOverrides!);
}
else
{
    // Exactly one production source; environment variables, user-secrets, command-line
    // and environment-specific JSON cannot silently override the canonical file.
    builder.Configuration.SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
    var host = builder.Configuration.GetSection(OperatingSystem.IsWindows() ? "Server:Windows" : "Server:Container");
    builder.WebHost.ConfigureKestrel(o =>
    {
        var address = System.Net.IPAddress.Parse(host["BindAddress"] ?? "127.0.0.1");
        o.Listen(address, host.GetValue<int>("HttpPort"));
        if (builder.Configuration.GetValue<bool>("Server:Tls:Enabled"))
            o.Listen(address, host.GetValue<int>("HttpsPort"), listen => listen.UseHttps(host["CertificatePath"]!, builder.Configuration["Server:Tls:Password"]));
    });
}
_ = BrowserOwnerAccess.RequiresEnrollment(builder.Configuration); // Reject an invalid security migration flag before accepting traffic.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = builder.Configuration.GetValue("Server:MaxRequestBodyBytes", 11_000_000L));
builder.Services.AddHttpClient("providers", client =>
{
    client.Timeout = TimeSpan.FromSeconds(45);
    client.MaxResponseContentBufferSize = 8_000_000;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<CoreRequestLimits>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    foreach (var policy in new[] { CoreRequestLimits.Cloud, CoreRequestLimits.Voice })
        o.AddPolicy(policy, context => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            context.Items[ApiKeyMiddleware.ActorItem] is CoreActor actor ? actor.SubjectId : "unauthenticated",
            _ => CoreRequestLimits.Window(context.Items[ApiKeyMiddleware.ActorItem] is not CoreActor ? CoreRequestLimits.AnonymousPermits :
                policy == CoreRequestLimits.Voice ? CoreRequestLimits.VoicePermits : CoreRequestLimits.CloudPermits)));
});

// Enums as readable strings ("MockInterview") in JSON, for both REST and SignalR.
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSignalR().AddJsonProtocol(o =>
    o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AudioFenceChanges>();
builder.Services.AddProtectedRecords();
builder.Services.AddCoreAuthorization();
var storageProvider = builder.Configuration["Jarvis:StorageProvider"] ?? "InMemory";
if (storageProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
{
    var connection = testing ? builder.Configuration.GetConnectionString("Jarvis") : new Npgsql.NpgsqlConnectionStringBuilder
    {
        Host = OperatingSystem.IsWindows() ? "127.0.0.1" : builder.Configuration["Database:Host"],
        Port = builder.Configuration.GetValue<int>(OperatingSystem.IsWindows() ? "Database:ExposedPort" : "Database:Port"),
        Database = builder.Configuration["Database:Name"], Username = builder.Configuration["Database:Username"], Password = builder.Configuration["Database:Password"]
    }.ConnectionString;
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("Postgres storage requires ConnectionStrings:Jarvis.");
    // ADR 0073: verification connects only to the named restored copy, never to the configured live database.
    if (verifyDatabase is not null) connection = new Npgsql.NpgsqlConnectionStringBuilder(connection) { Database = verifyDatabase }.ConnectionString;
    builder.Services.AddDbContextFactory<SessionDbContext>(o => o.UseNpgsql(connection));
    builder.Services.AddSingleton<ISessionStore, PostgresSessionStore>();
    builder.Services.AddSingleton<IDeviceGrantStore, PostgresDeviceGrantStore>();
    builder.Services.AddSingleton<IDeviceCommandReader, PostgresDeviceCommandStore>();
    builder.Services.AddSingleton<IDeviceReceiptReader, PostgresDeviceReceiptStore>();
    builder.Services.AddSingleton<IRuntimeStore, PostgresRuntimeStore>();
    builder.Services.AddSingleton<ITravelStore, PostgresTravelStore>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Forge.IForgeProgrammeReader, PostgresForgeProgrammeReader>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Training.IGeneratedPracticeQuestionReader, PostgresGeneratedPracticeQuestionReader>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Recordings.IRecordingStore, PostgresRecordingStore>();
    builder.Services.AddSingleton<ICoreTransaction, PostgresCoreTransaction>();
    builder.Services.AddSingleton<IWorkflowStore, PostgresWorkflowStore>();
    builder.Services.AddSingleton<IPrivacyStore, PostgresPrivacyStore>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IDomainRegistryStore, PostgresDomainRegistryStore>();
    builder.Services.AddSingleton<IStorageReadiness, PostgresReadiness>();
}
else if (storageProvider.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<InMemorySessionStore>(); builder.Services.AddSingleton<InMemoryRuntimeStore>(); builder.Services.AddSingleton<InMemoryWorkflowStore>();
    builder.Services.AddSingleton<MemoryPrivacyBoundary>();
    builder.Services.AddSingleton<ISessionStore, GuardedMemorySessions>();
    builder.Services.AddSingleton<InMemoryDeviceGrantStore>(); builder.Services.AddSingleton<IDeviceGrantStore>(s => s.GetRequiredService<InMemoryDeviceGrantStore>());
    builder.Services.AddSingleton<IDeviceCommandReader, InMemoryDeviceCommandStore>();
    builder.Services.AddSingleton<IDeviceReceiptReader, InMemoryDeviceReceiptStore>();
    builder.Services.AddSingleton<IRuntimeStore, GuardedMemoryRuntime>();
    builder.Services.AddSingleton<ITravelStore, MemoryTravelStore>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Forge.IForgeProgrammeReader, Jarvis.Orchestrator.Forge.MemoryForgeProgrammeReader>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Training.IGeneratedPracticeQuestionReader, Jarvis.Orchestrator.Training.EmptyGeneratedPracticeQuestionReader>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Recordings.IRecordingStore, Jarvis.Orchestrator.Recordings.MemoryRecordingStore>();
    builder.Services.AddSingleton<ICoreTransaction, MemoryCoreTransaction>();
    builder.Services.AddSingleton<IWorkflowStore, GuardedMemoryWorkflows>();
    builder.Services.AddSingleton<IPrivacyStore, InMemoryPrivacyStore>();
    builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IDomainRegistryStore, Jarvis.Orchestrator.Domains.MemoryDomainRegistryStore>();
    builder.Services.AddSingleton<IStorageReadiness, InMemoryReadiness>();
}
else
{
    throw new InvalidOperationException("Jarvis:StorageProvider must be InMemory or Postgres.");
}
builder.Services.AddSingleton<ISessionNotifier, SignalRSessionNotifier>();
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<VoiceTranscriptService>();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<SessionLifecycleService>();
builder.Services.AddSingleton<LearningService>();
builder.Services.AddSingleton<ToolService>();
builder.Services.AddSingleton<ProviderGateway>();
builder.Services.AddSingleton<ITravelSource, TflTravelSource>();
builder.Services.AddSingleton<ITravelDeliveryPolicy, TravelDeliverySettings>();
builder.Services.AddSingleton<TravelService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Recordings.IRecordingAudioFiles>(_ => new EncryptedRecordingFiles(() => new(
    builder.Configuration.GetValue("Recordings:Enabled", false), builder.Configuration["Recordings:Directory"] ?? "recordings", builder.Configuration["Recordings:EncryptionKey"])));
if (!testing) builder.Services.AddHostedService<Jarvis.Api.Privacy.RecordingRetentionWorker>();
builder.Services.AddSingleton<TravelMonitor>();
if (!testing) builder.Services.AddHostedService<TravelMonitorWorker>();
if (!testing) builder.Services.AddHostedService<Jarvis.Api.Notifications.CareerFollowUpWorker>();
if (!testing) builder.Services.AddHostedService<Jarvis.Api.Notifications.HouseholdReminderWorker>();
if (!testing) builder.Services.AddHostedService<Jarvis.Api.Notifications.WorkoutReminderWorker>();
builder.Services.AddHttpClient(TflTravelSource.ClientName, client => { client.Timeout = TimeSpan.FromSeconds(8); client.MaxResponseContentBufferSize = 2_000_000; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
if (testing) builder.Services.AddHttpClient(TflTravelSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => new UnconfiguredTflTestHandler());
// ADR 0094 slice 1: Google sign-in and revocation. Short timeout, capped responses, no redirects, no request logging; tests never reach Google.
builder.Services.AddSingleton<Jarvis.Orchestrator.Mail.IMailGoogleSettings, MailGoogleSettings>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Mail.IGoogleMailClient, GoogleMailClient>();
builder.Services.AddHttpClient(GoogleMailClient.ClientName, client => { client.Timeout = GoogleMailClient.Timeout; client.MaxResponseContentBufferSize = GoogleMailClient.MaxResponseBytes; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
if (testing) builder.Services.AddHttpClient(GoogleMailClient.ClientName).ConfigurePrimaryHttpMessageHandler(() => new UnconfiguredGoogleTestHandler());
builder.Services.AddSingleton<HomeAssistantCommandAdapter>();
builder.Services.AddSingleton<IHomeControl>(s => s.GetRequiredService<HomeAssistantCommandAdapter>());
if (!testing) builder.Services.AddHostedService<HomeAssistantCommandWorker>();
builder.Services.AddSingleton<IIntegrationReader>(s => s.GetRequiredService<ProviderGateway>());
builder.Services.AddSingleton<OpenAiProvider>();
builder.Services.AddSingleton<IConversationProvider>(s => s.GetRequiredService<OpenAiProvider>());
builder.Services.AddSingleton<ITranscriptionProvider>(s => s.GetRequiredService<OpenAiProvider>());
builder.Services.AddSingleton<Jarvis.Orchestrator.Recordings.IRecordingTranscriber, RecordingTranscriber>();
builder.Services.AddSingleton<ConversationService>();
builder.Services.AddJarvisCqrs();
builder.Services.AddHostedService<RuntimeWorker>();
builder.Services.AddSingleton<WorkflowService>();
builder.Services.AddSingleton<PracticePlanProcessor>();
builder.Services.AddSingleton<IWorkflowStepExecutor, LegacyPracticePlanExecutor>();
builder.Services.AddSingleton<IWorkflowStepExecutor, LegacyInterviewBriefExecutor>();
builder.Services.AddSingleton<UsageBudget>();
builder.Services.AddSingleton<IBudgetPolicySource, BudgetSettings>();
builder.Services.AddSingleton<FxQuoteCache>();
builder.Services.AddHttpClient(FxAutoSettings.ClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<FxQuoteRefresher>();
builder.Services.AddSingleton<BudgetApprovalService>();
builder.Services.AddSingleton<BudgetManagementAuthorization>();
builder.Services.AddSingleton<ManagedAi>();
builder.Services.AddSingleton<RateCard>();
builder.Services.AddSingleton<TextReasoningService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Intelligence.IIntelligenceEvaluator, IntelligenceEvaluator>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Intelligence.ITextReasoningProvider>(s => s.GetRequiredService<TextReasoningService>());
builder.Services.AddSingleton<ITextReasoningAdapter, OpenAiResponsesAdapter>();
builder.Services.AddSingleton<ITextReasoningAdapter, AnthropicMessagesAdapter>();
builder.Services.AddSingleton<ITextReasoningAdapter, GeminiGenerateContentAdapter>();
builder.Services.AddSingleton<AiCoach>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Cqrs.Coaching.IAiAssessmentService>(s => s.GetRequiredService<AiCoach>());
builder.Services.AddSingleton<AgentRuntime>();
builder.Services.AddSingleton<TimerService>();
builder.Services.AddSingleton<UsageReconciler>();
builder.Services.AddSingleton<IPushSender, WebPushSender>();
builder.Services.AddSingleton<PushNotifications>();
builder.Services.AddHostedService<PushWorker>();
builder.Services.AddHttpClient("push", c => c.Timeout = TimeSpan.FromSeconds(10)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<CalendarTriggerSync>();
builder.Services.AddHostedService<CalendarTriggerWorker>();
builder.Services.AddSingleton<IAgentExecutor, AgentExecutor>();
builder.Services.AddHostedService<AgentWorker>();
builder.Services.AddSingleton<IAudioDurationProbe, AudioDurationProbe>();
builder.Services.AddSingleton<AudioOwnership>();
builder.Services.AddSingleton<CompanionVoiceService>();
builder.Services.AddSingleton<WakeCandidateArbiter>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Training.VoicePracticeService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Training.PracticeQuestionResolver>();
// Off unless explicitly enabled; never enabled by default or by any code path.
builder.Services.AddSingleton(new Jarvis.Orchestrator.Training.PracticeGenerationOptions(builder.Configuration.GetValue(Jarvis.Orchestrator.Training.PracticeGenerationOptions.ConfigKey, false)));
builder.Services.AddSingleton<Jarvis.Orchestrator.Training.GeneratedPracticeService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Training.LanguagePracticeHistory>();
builder.Services.AddSingleton<VoiceRecallService>();
builder.Services.AddSingleton<DeviceCredentials>();
builder.Services.AddSingleton<DeviceGrantService>();
builder.Services.AddSingleton<DeviceCommandService>();
builder.Services.AddSingleton<DeviceReceiptService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Runtime.IDeviceCapabilityCatalog>(
    _ => new Jarvis.Orchestrator.Runtime.DeviceCapabilityCatalog(Jarvis.Orchestrator.Runtime.BuiltInDeviceCapabilities.All.Concat(WindowsDeviceCapabilities.All)
        .Concat(Jarvis.Orchestrator.Runtime.LabAccess.All)));
builder.Services.AddSingleton<OwnerAuthorization>();
builder.Services.AddSingleton<BrowserOwnerAccess>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IWorkflowCatalog, Jarvis.Orchestrator.Domains.WorkflowCatalog>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.ICapabilityCatalog>(s => new Jarvis.Orchestrator.Domains.CapabilityCatalog(
    Jarvis.Api.Voice.CoreVoiceTools.CapabilitiesFor(s.GetRequiredService<Jarvis.Orchestrator.Training.PracticeGenerationOptions>().Enabled).Concat(AgentCapabilityIds.BuiltIns).Concat(
        // Access capabilities (the Lab) are not actions: they never become agent or domain capabilities.
        s.GetRequiredService<IDeviceCapabilityCatalog>().Installed.Where(d => !Jarvis.Orchestrator.Runtime.LabAccess.Is(d.Id, d.Version)).Select(d => new Jarvis.Orchestrator.Domains.CapabilityDescriptor(d.Id, d.Description,
            Jarvis.Orchestrator.Domains.CapabilityRisk.ExternalAction, d.Version, d.ArgumentSchemaJson, [ReasoningDataClass.Personal],
            d.Risk is DeviceCapabilityRisk.Sensitive or DeviceCapabilityRisk.Irreversible, d.Risk == DeviceCapabilityRisk.Irreversible, ActionRisk: d.Risk)))));
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.ICapabilityRegistry>(s => s.GetRequiredService<Jarvis.Orchestrator.Domains.ICapabilityCatalog>());
builder.Services.AddSingleton<AgentSpecialistCatalog>(_ => new AgentSpecialistCatalog());
builder.Services.AddSingleton<IAgentToolHandler, AgentTemplateTool>();
builder.Services.AddSingleton<IAgentToolHandler>(s => new AgentReasoningTool(s.GetRequiredService<TextReasoningService>(), false));
builder.Services.AddSingleton<IAgentToolHandler>(s => new AgentReasoningTool(s.GetRequiredService<TextReasoningService>(), true));
builder.Services.AddSingleton<AgentToolGateway>();
builder.Services.AddSingleton<AgentActionService>();
builder.Services.AddSingleton<GoalVoiceService>();
foreach (var capability in BuiltInDeviceCapabilities.All.Concat(WindowsDeviceCapabilities.All)) {
    var id = capability.Id;
    builder.Services.AddSingleton<IAgentToolHandler>(s => new AgentDeviceTool(id, s.GetRequiredService<IRuntimeStore>(),
        s.GetRequiredService<IDeviceGrantStore>(), s.GetRequiredService<IDeviceCapabilityCatalog>(), s.GetRequiredService<DeviceCommandService>(), s.GetRequiredService<TimeProvider>()));
}
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IDomainFactory, Jarvis.Orchestrator.Domains.DomainFactory>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Intelligence.ContextMemoryService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IDomainRegistry, Jarvis.Orchestrator.Domains.DomainRegistryService>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Domains.IDomainCatalog, Jarvis.Orchestrator.Domains.DomainCatalog>();
builder.Services.AddSingleton<HubTickets>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Coaching.VoiceCoachingService>();
builder.Services.AddSingleton<Jarvis.Api.Voice.CoreHandoffVoiceTool>();
builder.Services.AddSingleton<Jarvis.Api.Voice.VoiceBriefingService>();
builder.Services.AddSingleton<Jarvis.Api.Voice.CoreVoiceTools>();
builder.Services.AddSingleton<Jarvis.Api.Voice.CoreWindowsVoiceTool>();
builder.Services.AddSingleton<Jarvis.Api.Voice.CoreHomeVoiceTool>();
builder.Services.AddSingleton<Jarvis.Orchestrator.Intelligence.IRealtimeConnectionFactory, Jarvis.Api.Voice.RealtimeConnectionFactory>();
builder.Services.AddSingleton<Jarvis.Api.Voice.RealtimeGateway>();
builder.Services.AddSingleton<PaidAiProvider>();
builder.Services.AddHostedService<WorkflowWorker>();
builder.Services.AddSingleton<Jarvis.Api.Privacy.RetentionSettings>();
builder.Services.AddHostedService<Jarvis.Api.Privacy.RetentionWorker>();

builder.Services.AddCoreObservability(builder.Configuration);
// ADR 0078 §5: every Core hosted service waits for the startup hosting decision and never starts on an isolated instance.
builder.Services.AddSingleton<Jarvis.Api.Hosting.HostingMode>();
builder.Services.AddTransient<Jarvis.Api.Hosting.IsolatedOutboundHandler>();
builder.Services.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler<Jarvis.Api.Hosting.IsolatedOutboundHandler>());
Jarvis.Api.Hosting.GatedHostedService.GateAll(builder.Services);
var app = builder.Build();

var hostingState = HostingStateSnapshot.Legacy;
if (storageProvider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
{
    await using var db = await app.Services.GetRequiredService<IDbContextFactory<SessionDbContext>>()
        .CreateDbContextAsync();
    if (verifyKeys is not null)
    {
        // Read-only: no migration or schema lock. The database name and the retained keys are checked inside.
        var exit = await ProtectedMarkersCli.VerifyAsync(db, verifyKeys);
        await app.DisposeAsync(); Environment.ExitCode = exit; return;
    }
    if (migrateOnly) await PostgresSchemaCompatibility.MigrateAsync(db);
    else await PostgresSchemaCompatibility.RequireCurrentAsync(db);
    if (writeMarker)
    {
        Environment.ExitCode = await ProtectedMarkersCli.WriteAsync(app.Services);
        await app.DisposeAsync(); return;
    }
    if (hostingAction is not null)
    {
        var change = hostingAction switch
        {
            "--hosting-mark-restored" => await HostingStates.MarkRestoredAsync(db, hostingSetId!, TimeProvider.System),
            "--hosting-clear-restored" => await HostingStates.ClearRestoredAsync(db),
            "--hosting-retire" => await HostingStates.RetireAsync(db, TimeProvider.System),
            _ => await HostingStates.UnretireAsync(db)
        };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(change));
        await app.DisposeAsync(); return;
    }
    if (!migrateOnly) hostingState = await HostingStates.ReadAsync(db);
}
else
{
    Guard.Require(!migrateOnly && !writeMarker && verifyKeys is null && hostingAction is null, 503,
        "The designated migrator, the protected-record modes and the hosting modes require PostgreSQL storage.");
    app.Logger.LogWarning("InMemory storage selected. Sessions will be lost when the API stops.");
}
if (migrateOnly) { await app.DisposeAsync(); return; }
// ADR 0078 §5: decide the hosting authority once, before any request or hosted service runs. A refusal stops startup.
var hostingDecision = Jarvis.Api.Hosting.HostingRoles.Decide(Jarvis.Api.Hosting.HostingRoleSetting.Read(app.Configuration), hostingState);
if (hostingDecision.Authority is not { } hostingAuthority)
{
    app.Logger.LogCritical("Hosting refused to start: {Reason}", hostingDecision.Refusal);
    Console.Error.WriteLine(hostingDecision.Refusal);
    await app.DisposeAsync(); Environment.ExitCode = 3; return;
}
app.Services.GetRequiredService<Jarvis.Api.Hosting.HostingMode>().Set(hostingAuthority);
if (hostingAuthority == Jarvis.Api.Hosting.HostingAuthority.Isolated)
    app.Logger.LogWarning("Isolated hosting: no owner entry, devices, voice, background work or provider dispatch. Health reads only.");

var startedAt = DateTimeOffset.UtcNow;
var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";

if (string.IsNullOrWhiteSpace(app.Configuration[ConfigKeys.CoreApiKey]))
    app.Logger.LogWarning("No API key set. Protected endpoints will return 503. Configure {Key} in the private root appsettings.json.",
        ConfigKeys.CoreApiKey);

app.UseMiddleware<Jarvis.Api.Hosting.IsolatedHostingMiddleware>();
app.UseWebSockets();
app.UseMiddleware<OperationsMiddleware>();
var requestFailures = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Jarvis.Api.Hosting.RequestFailureLog.Category);
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; media-src 'self' blob:; object-src 'none'; frame-ancestors 'none'; base-uri 'self'";
    if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
    try
    {
        await next(context);
        // A refusal written without an exception (the key check's 401, a limiter's 429, routing's 405) is logged here; thrown ones below.
        if (Jarvis.Api.Hosting.RequestFailureLog.IsDirectRefusal(context))
            Jarvis.Api.Hosting.RequestFailureLog.Write(requestFailures, context, context.Response.StatusCode, null, Jarvis.Api.Hosting.RequestFailureLog.StatusKind);
    }
    catch (DomainException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.StatusCode;
        Jarvis.Api.Hosting.RequestFailureLog.Write(requestFailures, context, ex.StatusCode, ex.Code, nameof(DomainException));
        if (ex.RetryAfter is { } retry) context.Response.Headers.RetryAfter = Math.Clamp((int)Math.Ceiling(retry.TotalSeconds), 1, 86400).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Exception ex) when (!context.Response.HasStarted && (ex is HttpRequestException || ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
    {
        context.Response.StatusCode = 502;
        Jarvis.Api.Hosting.RequestFailureLog.Write(requestFailures, context, 502, null, ex is HttpRequestException ? nameof(HttpRequestException) : nameof(OperationCanceledException));
        await context.Response.WriteAsJsonAsync(new { error = "External service unavailable. Please try again later." });
    }
    catch (System.Text.Json.JsonException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 502;
        Jarvis.Api.Hosting.RequestFailureLog.Write(requestFailures, context, 502, null, "JsonException");
        await context.Response.WriteAsJsonAsync(new { error = "External service returned an invalid response." });
    }
});
app.UseRouting();
app.UseMiddleware<ApiKeyMiddleware>();
app.UseAuthentication();
// Static browser assets are public and must short-circuit before the deny-by-default
// endpoint authorization fallback, which applies to every routed endpoint.
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthorization();
app.UseMiddleware<Jarvis.Api.Privacy.PrivacyMiddleware>();
app.UseRateLimiter();
app.MapVoiceEndpoints();
app.MapAgentEndpoints();
app.MapDomainEndpoints();
app.MapBudgetEndpoints();
app.MapPrivacyEndpoints();
app.MapBrowserAccessEndpoints();
app.MapTravelEndpoints();
app.MapForgeEndpoints();
app.MapRecordingEndpoints();
app.MapPost("/api/hubs/ticket", (HubTickets tickets, CancellationToken ct) => tickets.IssueAsync(ct)).RequireAuthorization(CorePolicies.Owner);
app.MapImportEndpoints();
app.MapGet("/api/push/status", (PushNotifications push, IConfiguration config) => new { ready = push.Ready, publicKey = push.Ready ? config["Push:PublicKey"] : "" }).RequireAuthorization(CorePolicies.Owner);
app.MapPost("/api/push/subscriptions", (Jarvis.Contracts.SavePushSubscriptionRequest request, HttpContext context, PushNotifications push, CancellationToken ct) => push.SubscribeAsync(request, (string)context.Items[ApiKeyMiddleware.FingerprintItem]!, ct)).RequireAuthorization(CorePolicies.Owner);
app.MapDelete("/api/push/subscriptions/{id:guid}", (Guid id, PushNotifications push, CancellationToken ct) => push.UnsubscribeAsync(id, ct)).RequireAuthorization(CorePolicies.Owner);
app.MapGet("/api/operations", (IRuntimeReader reader, TimeProvider clock, CancellationToken ct) => reader.ReadAsync(s => new
{
    queuedTasks = s.AgentTasks.Values.Count(x => x.Status is Jarvis.Contracts.AgentTaskStatus.Queued or Jarvis.Contracts.AgentTaskStatus.RetryScheduled),
    runningTasks = s.AgentTasks.Values.Count(x => x.Status == Jarvis.Contracts.AgentTaskStatus.Running),
    expiredLeases = s.AgentTasks.Values.Count(x => x.Status == Jarvis.Contracts.AgentTaskStatus.Running && x.LeaseExpiresAt <= clock.GetUtcNow()),
    activeGoals = s.Goals.Values.Count(x => x.Status == GoalStatus.Active), pendingTriggers = s.AgentTriggers.Values.Count(x => x.Status == AgentTriggerStatus.Pending),
    uncertainCharges = s.UsageReservations.Values.Count(x => x.ActualUsd is null || x.ReconciliationRequired),
    monthCommittedUsd = s.UsageReservations.Values.Where(x => x.At.Year == clock.GetUtcNow().Year && x.At.Month == clock.GetUtcNow().Month).Sum(x => x.ActualUsd ?? x.ReservedUsd),
    agentsPaused = s.AgentControls.EffectiveAgentsPaused,
    paidAiPaused = s.AgentControls.EffectivePaidAiPaused
}, ct)).RequireAuthorization(CorePolicies.Owner);
// Public: lets the watchdog and you check JARVIS is alive without a key.
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "jarvis-core",
    version,
    uptimeSeconds = (long)(DateTimeOffset.UtcNow - startedAt).TotalSeconds
})).AllowAnonymous();

app.MapSessionEndpoints();
app.MapRuntimeEndpoints();
app.MapHub<StatusHub>("/hubs/status").RequireAuthorization(CorePolicies.Owner);
app.MapDeviceCapabilityEndpoints();
app.MapLabEndpoints();
app.MapDeviceGrantEndpoints();
app.MapDeviceCommandEndpoints();

app.Run();

// Exposes Program to WebApplicationFactory in Jarvis.Tests.
public partial class Program;
