using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Jarvis.Application.Conversations;
using Jarvis.Application.Memory;
using Jarvis.Application.Workflows;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.Telemetry;

namespace Jarvis.Agents;

public static class DependencyInjection
{
    public static IServiceCollection AddJarvisAgent(this IServiceCollection services, IConfiguration configuration)
    {
        var model = configuration["Codex:Model"];
        var visionModel = configuration["Codex:VisionModel"];
        var enableWebSearch = configuration.GetValue("Codex:EnableWebSearch", true);
        if (string.IsNullOrWhiteSpace(model)) model = null;
        if (string.IsNullOrWhiteSpace(visionModel)) visionModel = null;
        var modelClasses = configuration.GetSection("Codex:ModelClasses").Get<Dictionary<string, string>>() ?? [];
        var turnTimeoutSeconds = configuration.GetValue("Codex:TurnTimeoutSeconds", 300);
        if (turnTimeoutSeconds is < 30 or > 1_800)
            throw new InvalidOperationException("Codex:TurnTimeoutSeconds must be between 30 and 1800.");
        services.AddSingleton(CodexExecutable.From(configuration));
        var maxCodexProcesses = configuration.GetValue("Codex:MaxConcurrentProcesses",
            CodexProcessLimiter.MaxConcurrentProcesses);
        if (maxCodexProcesses is < 1 or > 16)
            throw new InvalidOperationException("Codex:MaxConcurrentProcesses must be between 1 and 16.");
        services.AddSingleton(_ => new CodexProcessLimiter(maxCodexProcesses));
        var codexAccess = CodexAccess.From(configuration);
        // Codex "Fast" mode (OpenAI priority processing) for interactive chat; "default" or empty turns it off.
        var chatServiceTier = configuration["Codex:ChatServiceTier"] ?? CodexCliChatClient.PriorityServiceTier;
        if (chatServiceTier.Trim() is "" or "default") chatServiceTier = null;
        var conversationThreads = configuration.GetValue("Codex:ConversationThreads", true);
        var recordAiContent = configuration.GetValue("Sentry:RecordAiContent", false);
        services.AddSingleton<IChatClient>(serviceProvider => SentryChatInstrumentation.Instrument(
                new CodexCliChatClient(
                    serviceProvider.GetRequiredService<CodexExecutable>(), model, visionModel,
                    modelClasses, enableWebSearch, turnTimeoutSeconds,
                    serviceProvider.GetRequiredService<CodexProcessLimiter>(), codexAccess, chatServiceTier, conversationThreads),
                recordAiContent)
            .AsBuilder()
            .UseOpenTelemetry(
                serviceProvider.GetRequiredService<ILoggerFactory>(),
                sourceName: "Jarvis.CodexChatClient",
                configure: telemetry => telemetry.EnableSensitiveData = false)
            .Build());
        services.AddSingleton<OpenAiCompatibleClientFactory>();
        services.AddSingleton<ModelProviderEndpoints>();
        services.AddSingleton<ProviderHealthMonitor>();
        services.AddSingleton<ProviderHealthChecker>();
        services.AddScoped<ModelProviderKeys>();
        services.AddHttpClient(ModelProviders.Catalog.CatalogHttp.Name, client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<ModelProviders.Catalog.IModelCatalogSource>(provider =>
            new ModelProviders.Catalog.VercelGatewayCatalogSource(ModelProviders.Catalog.CatalogHttp.Create(provider),
                provider.GetRequiredService<ModelProviderEndpoints>()));
        services.AddSingleton<ModelProviders.Catalog.IModelCatalogSource>(provider =>
            new ModelProviders.Catalog.OpenRouterCatalogSource(ModelProviders.Catalog.CatalogHttp.Create(provider),
                provider.GetRequiredService<ModelProviderEndpoints>()));
        services.AddSingleton<ModelProviders.Catalog.IModelCatalogSource>(provider =>
            new ModelProviders.Catalog.ElevenLabsCatalogSource(ModelProviders.Catalog.CatalogHttp.Create(provider),
                provider.GetRequiredService<ModelProviderEndpoints>()));
        services.AddSingleton<ModelProviders.Catalog.ModelCatalogService>();
        Speech.SpeechServiceCollectionExtensions.AddJarvisSpeech(services);
        services.AddSingleton<Jarvis.Application.Usage.IModelPriceLookup>(provider =>
            provider.GetRequiredService<ModelProviders.Catalog.ModelCatalogService>());
        services.AddScoped<IChatClientResolver, ChatClientResolver>();
        services.AddScoped<IConversationMemoryExtractor, ConversationMemoryExtractor>();
        services.AddSingleton<IRollingSummaryCache, RollingSummaryCache>();
        services.AddScoped<MemoryReranker>();
        services.AddScoped<FileReranker>();
        services.AddScoped<IAgentToolContributor, CoreAgentTools>();
        services.AddScoped<IAgentContextContributor, CoreAgentContext>();
        // Cross-feature: the situation every turn sees, and tools that search, relate and arrange across features.
        services.AddScoped<IAgentContextContributor, Situation.SituationContextContributor>();
        services.AddScoped<IAgentToolContributor, Situation.ConnectedToolContributor>();
        services.AddScoped<IAgentToolContributor, McpSetupToolContributor>();
        services.AddScoped<IAgentContextContributor, McpContextContributor>();
        services.AddScoped<Jarvis.Application.Integrations.IMcpOAuthService, Jarvis.Mcp.McpOAuthService>();
        services.AddScoped<IAgentContextContributor, Profiles.ProfileContextContributor>();
        services.AddScoped<IAgentContextContributor, Projects.ProjectContextContributor>();
        services.AddScoped<IAgentContextContributor, Knowing.ChatModeContextContributor>();
        services.AddScoped<IAgentToolContributor, Skills.SkillToolContributor>();
        services.AddScoped<IAgentContextContributor, Skills.SkillContextContributor>();
        services.AddScoped<IAgentToolContributor, Journal.JournalToolContributor>();
        services.AddScoped<IAgentContextContributor, Journal.JournalContextContributor>();
        services.AddScoped<IAgentToolContributor, Planner.PlannerToolContributor>();
        services.AddScoped<IAgentContextContributor, Planner.PlannerContextContributor>();
        services.AddScoped<IAgentToolContributor, Expenses.ExpenseToolContributor>();
        services.AddScoped<IAgentContextContributor, Expenses.ExpenseContextContributor>();
        services.AddScoped<Jarvis.Application.Expenses.IReceiptReader, Expenses.ReceiptReader>();
        services.AddScoped<IAgentToolContributor, WhatsApp.WhatsAppToolContributor>();
        services.AddScoped<IAgentContextContributor, WhatsApp.WhatsAppContextContributor>();
        services.AddScoped<Jarvis.Application.WhatsApp.IWhatsAppAssistant, WhatsApp.WhatsAppAssistant>();
        services.AddSingleton<Jarvis.Application.WhatsApp.IWhatsAppSender, Jarvis.Application.WhatsApp.NoOpWhatsAppSender>();
        services.AddScoped<IAgentToolContributor, Habits.HabitToolContributor>();
        services.AddScoped<IAgentContextContributor, Habits.HabitContextContributor>();
        services.AddScoped<IAgentToolContributor, Timeline.TimelineToolContributor>();
        services.AddScoped<IAgentContextContributor, Timeline.TimelineContextContributor>();
        services.AddScoped<IAgentToolContributor, Inbox.InboxToolContributor>();
        services.AddScoped<IAgentContextContributor, Inbox.InboxContextContributor>();
        services.AddScoped<Jarvis.Application.Inbox.IInboxTriager, Inbox.ModelInboxTriager>();
        services.AddScoped<IAgentToolContributor, Finance.FinanceToolContributor>();
        services.AddScoped<IAgentToolContributor, Finance.WealthToolContributor>();
        services.AddScoped<IAgentContextContributor, Finance.FinanceContextContributor>();
        services.AddScoped<IAgentToolContributor, Routines.RoutineToolContributor>();
        services.AddScoped<IAgentToolContributor, Improvements.ImprovementToolContributor>();
        services.AddScoped<Jarvis.Application.Improvements.ISkillDrafter, Improvements.ModelSkillDrafter>();
        services.AddScoped<Jarvis.Application.Improvements.ICapabilityBuilder, Improvements.ModelCapabilityBuilder>();
        services.AddScoped<Jarvis.Application.Improvements.ILessonDrafter, Improvements.ModelLessonDrafter>();
        services.AddScoped<Jarvis.Application.Improvements.ISkillRefiner, Improvements.ModelSkillRefiner>();
        services.AddScoped<IAgentContextContributor, Improvements.LessonContextContributor>();
        services.AddScoped<IAgentToolContributor, Decisions.DecisionToolContributor>();
        services.AddScoped<IAgentToolContributor, Game.GameToolContributor>();
        services.AddScoped<IAgentToolContributor, Projects.ProjectToolContributor>();
        services.AddScoped<IAgentToolContributor, Comparisons.ComparisonToolContributor>();
        services.AddScoped<IAgentToolContributor, Goals.GoalToolContributor>();
        services.AddScoped<IAgentToolContributor, Lists.ListToolContributor>();
        services.AddScoped<IAgentToolContributor, Home.HomeLayoutToolContributor>();
        services.AddScoped<IAgentToolContributor, FileDeletionToolContributor>();
        services.AddScoped<IAgentToolContributor, Calendar.CalendarToolContributor>();
        services.AddScoped<IAgentToolContributor, Conversations.ConversationToolContributor>();
        services.AddScoped<IAgentToolContributor, Preferences.PreferenceToolContributor>();
        services.AddScoped<IAgentToolContributor, Scenarios.ScenarioToolContributor>();
        services.AddScoped<IAgentToolContributor, Apps.AppGoalToolContributor>();
        services.AddScoped<IAgentToolContributor, Documents.DocumentToolContributor>();
        services.AddScoped<IAgentToolContributor, Opportunities.OpportunityToolContributor>();
        services.AddScoped<IAgentToolContributor, Proactivity.ProactiveToolContributor>();
        services.AddScoped<IAgentContextContributor, Proactivity.ProactiveContextContributor>();
        services.AddScoped<Jarvis.Application.Proactivity.IProactiveClaimReviewer, Proactivity.ProactiveClaimReviewer>();
        services.AddScoped<IAgentToolContributor, Stories.StoryToolContributor>();
        services.AddScoped<IAgentToolContributor, Setup.SetupToolContributor>();
        services.AddScoped<IAgentToolContributor, Trips.TripToolContributor>();
        services.AddScoped<IAgentToolContributor, HomeRoutines.HomeRoutineToolContributor>();
        services.AddScoped<IAgentToolContributor, Profiles.ProfileGuidanceToolContributor>();
        services.AddScoped<IAgentToolContributor, Voice.VoiceCompanionToolContributor>();
        services.AddScoped<IAgentToolContributor, Missions.MissionResultToolContributor>();
        services.AddScoped<IAgentToolContributor, Notifications.NotificationToolContributor>();
        services.AddScoped<IAgentToolContributor, Meetings.MeetingToolContributor>();
        services.AddScoped<IAgentToolContributor, Reviews.WeekFollowThroughToolContributor>();
        services.AddScoped<IAgentToolContributor, Library.LibraryToolContributor>();
        services.AddScoped<IAgentContextContributor, Library.LibraryContextContributor>();
        services.AddScoped<Jarvis.Application.Library.ILibraryDigester, Library.ModelLibraryDigester>();
        services.AddScoped<IAgentToolContributor, Modes.ModeToolContributor>();
        services.AddScoped<IAgentContextContributor, Modes.ModeContextContributor>();
        services.AddScoped<IAgentContextContributor, Outcomes.OutcomeStyleContributor>();
        services.AddScoped<IAgentContextContributor, Preferences.LocaleContextContributor>();
        services.AddScoped<IAgentToolContributor, Missions.MissionToolContributor>();
        services.AddScoped<IAgentContextContributor, Missions.MissionContextContributor>();
        services.AddScoped<Jarvis.Application.Missions.IMissionPlanner, Missions.ModelMissionPlanner>();
        services.AddScoped<IAgentToolContributor, People.PeopleToolContributor>();
        services.AddScoped<IAgentToolContributor, People.RadarToolContributor>();
        services.AddScoped<IAgentToolContributor, People.PersonFollowThroughToolContributor>();
        services.AddScoped<Jarvis.Application.People.Radar.IRadarToneAnalyzer, People.ModelRadarToneAnalyzer>();
        services.AddScoped<IAgentContextContributor, People.PeopleContextContributor>();
        services.AddScoped<IAgentToolContributor, Persona.PersonaToolContributor>();
        services.AddScoped<IAgentContextContributor, Persona.PersonaContextContributor>();
        services.AddScoped<IAgentContextContributor, Learning.UserSummaryContextContributor>();
        services.AddSingleton<Memory.QueryEmbeddingCache>();
        services.AddScoped<IMemoryEmbedder, Memory.ResolverMemoryEmbedder>();
        services.AddScoped<Memory.KnowledgeGraphExtractor>();
        services.AddScoped<Jarvis.Application.Memory.IGraphAnswerModel, Memory.ModelGraphAnswerModel>();
        services.AddScoped<Memory.SearchHintGenerator>();
        services.AddScoped<Memory.MemoryIndexer>();
        services.AddScoped<IAgentToolContributor, Memory.KnowledgeGraphToolContributor>();
        services.AddScoped<IAgentContextContributor, Memory.KnowledgeGraphContextContributor>();
        services.AddSingleton<Jarvis.Application.Realtime.IRealtimePublisher, Jarvis.Application.Realtime.NoOpRealtimePublisher>();
        services.AddSingleton<Jarvis.Application.Devices.IDeviceInvoker, Jarvis.Application.Devices.NoOpDeviceInvoker>();
        services.AddScoped<IAgentToolContributor, Surfaces.SurfaceToolContributor>();
        services.AddScoped<IAgentContextContributor, Surfaces.SurfaceContextContributor>();
        services.AddScoped<IAgentToolContributor, Networking.RemoteAgentToolContributor>();
        services.AddScoped<IAgentContextContributor, Networking.RemoteAgentContextContributor>();
        services.AddScoped<IAgentToolContributor, Devices.DeviceToolContributor>();
        services.AddScoped<IAgentContextContributor, Devices.DeviceContextContributor>();
        services.AddScoped<IAgentToolContributor, Browser.BrowserToolContributor>();
        services.AddScoped<IAgentContextContributor, Browser.BrowserContextContributor>();
        services.AddScoped<IAgentContextContributor, FileContextContributor>();
        services.AddSingleton<Jarvis.Application.Learning.IMemoryRecallTracker, Learning.MemoryRecallTracker>();
        services.AddScoped<Learning.ReflectionService>();
        services.AddScoped<Learning.HeartbeatService>();
        services.Configure<Learning.MemoryReviewOptions>(configuration.GetSection("Memory:Review"));
        services.AddSingleton(provider => new Learning.MemoryReviewClient(new CodexCliChatClient(
            provider.GetRequiredService<CodexExecutable>(), enableWebSearch: false,
            turnTimeoutSeconds: turnTimeoutSeconds,
            processLimiter: provider.GetRequiredService<CodexProcessLimiter>(), access: CodexAccess.Strict)));
        services.AddScoped<Learning.MemoryQualityReviewService>();
        services.AddScoped<Learning.DreamingService>();
        services.AddScoped<IDailyBriefingNarrator, DailyBriefingNarrator>();
        services.AddScoped<IConversationSummarizer, ConversationSummarizer>();
        services.AddScoped<Jarvis.Application.Reviews.IWeeklyReviewNarrator, WeeklyReviewNarrator>();
        services.AddScoped<AgentToolCatalog>();
        services.AddScoped<JarvisAgentFactory>();
        services.AddScoped<VoiceSessionContext>();
        services.AddScoped<IJarvisAgent, JarvisAgent>();
        return services;
    }
}
