using System.Net.Http.Headers;
using Jarvis.Agents;
using Jarvis.Api.Conversations;
using Jarvis.Api.Errors;
using Jarvis.Api.Notifications;
using Jarvis.Api.Realtime;
using Jarvis.Api.Security;
using Jarvis.Application.Conversations;
using Jarvis.Application.Files;
using Jarvis.Application.Integrations;
using Jarvis.Application.Automations;
using Jarvis.Application.Workflows;
using Jarvis.Infrastructure;
using Jarvis.Infrastructure.Identity;
using Jarvis.Infrastructure.Persistence;
using Jarvis.Mcp;
using Jarvis.Memory;
using Jarvis.Workflows;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jarvis.Api.Hosting;

internal static class ApiServiceRegistration
{
    public static IServiceCollection AddJarvisChannels(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(Channels.ChannelOptions.From(configuration));
        services.AddHttpClient<Channels.WhatsAppCloudTransport>(client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient<Channels.SignalRestTransport>(client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient<Channels.WhatsAppBridgeClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient("signal", client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<Channels.IChannelTransport>(provider => provider.GetRequiredService<Channels.WhatsAppCloudTransport>());
        services.AddScoped<Channels.IChannelTransport>(provider => provider.GetRequiredService<Channels.SignalRestTransport>());
        services.AddScoped<Channels.WhatsAppLinkedTransport>();
        services.AddScoped<Channels.IChannelTransport>(provider => provider.GetRequiredService<Channels.WhatsAppLinkedTransport>());
        services.AddSingleton<Channels.ChannelLinkService>();
        services.AddScoped<Channels.ChannelMessenger>();
        services.AddScoped<Channels.ChannelCommandHandler>();
        services.AddScoped<Channels.ChannelMessageRouter>();
        services.AddHostedService<Channels.ChannelInboundProcessor>();
        services.AddHostedService<Channels.SignalReceiver>();
        services.AddHostedService<Channels.WhatsAppLinkedReceiver>();
        services.AddHostedService<Channels.ChannelNotificationForwarder>();
        services.AddScoped<Jarvis.Application.WhatsApp.IWhatsAppSender, Channels.BridgeWhatsAppSender>();
        services.AddSingleton<Channels.WhatsAppReadAlongReceiver>();
        services.AddSingleton<Jarvis.Application.WhatsApp.WhatsAppQuickReplyCache>();
        services.AddHostedService(provider => provider.GetRequiredService<Channels.WhatsAppReadAlongReceiver>());
        services.AddHostedService<Channels.WhatsAppReminderScanner>();
        services.AddHostedService<Channels.WhatsAppCatchUpScanner>();
        return services;
    }

    public static void ValidateProductionConfiguration(this WebApplicationBuilder builder)
    {
        if (builder.Environment.IsDevelopment()) return;
        if (builder.Configuration.GetValue<bool>("Database:ApplyMigrationsAtStartup"))
            throw new InvalidOperationException("Database:ApplyMigrationsAtStartup is supported only in Development. Run the 'migrate' command before deploying production services.");
        if (string.IsNullOrWhiteSpace(builder.Configuration["Antivirus:Host"]))
            throw new InvalidOperationException("Configure Antivirus:Host with a private ClamAV daemon before running Jarvis outside Development.");
        if (string.IsNullOrWhiteSpace(builder.Configuration["DataProtection:KeysDirectory"]))
            throw new InvalidOperationException("Configure DataProtection:KeysDirectory as a persistent, private writable directory before running Jarvis outside Development.");
        if (new[] { "LiveKit:ApiKey", "LiveKit:ApiSecret", "LiveKit:InternalUrl", "LiveKit:PublicUrl", "Voice:WorkerSecret" }
            .Any(key => string.IsNullOrWhiteSpace(builder.Configuration[key])))
            throw new InvalidOperationException("Configure LiveKit and Voice:WorkerSecret before running Jarvis outside Development.");
    }

    public static IServiceCollection AddJarvisAuthentication(this IServiceCollection services,
        AccountTokenOptions accountTokens, bool isDevelopment)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.RequireHttpsMetadata = !isDevelopment;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = accountTokens.ValidationParameters();
                options.Events = ApiErrorServiceCollectionExtensions.CreateJarvisJwtBearerEvents(new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out _))
                            context.Fail("The access token must identify an account.");
                        return Task.CompletedTask;
                    },
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(accessToken) && context.Request.Path.StartsWithSegments("/hubs/events"))
                            context.Token = accessToken;
                        return Task.CompletedTask;
                    }
                });
            });
        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddScoped<OwnerExecutionContext>();
        services.AddScoped<ICurrentUser, CurrentUser>();
        return services;
    }

    public static IServiceCollection AddJarvisApi(this IServiceCollection services, IConfiguration configuration,
        AccountTokenOptions accountTokens)
    {
        services.AddJarvisApiErrors();
        services.AddJarvisInfrastructure(configuration);
        services.AddJarvisIdentity(accountTokens);
        services.AddJarvisMemory();
        services.AddSingleton<Jarvis.Application.Diagnostics.RecentFaultLog>();
        services.AddSingleton<Jarvis.Application.Diagnostics.IRecentFaultLog>(provider =>
            provider.GetRequiredService<Jarvis.Application.Diagnostics.RecentFaultLog>());
        services.AddSingleton<ILoggerProvider>(provider =>
            new RecentFaultLoggerProvider(provider.GetRequiredService<Jarvis.Application.Diagnostics.IRecentFaultLog>()));
        services.AddSingleton<TemporalReminderScheduler>();
        services.AddSingleton<IFileProcessingScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<IConditionWatchScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<IDailyBriefingScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<Jarvis.Application.Learning.IHeartbeatScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<Jarvis.Application.Learning.IDreamingScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<Jarvis.Application.Habits.IHabitCheckInScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddSingleton<Jarvis.Application.People.IPeopleCheckInScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddScoped<IReminderService, ReminderService>();
        services.AddScoped<INotificationQuickActionService, NotificationQuickActionService>();
        services.AddScoped<IPlaceReminderService, PlaceReminderService>();
        services.AddScoped<IConditionWatchService, ConditionWatchService>();
        services.AddScoped<IDailyBriefingService, DailyBriefingService>();
        services.AddSingleton<Jarvis.Application.Reviews.IWeeklyReviewScheduler>(provider =>
            provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddScoped<Jarvis.Application.Reviews.IWeeklyReviewService, WeeklyReviewService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddNulCharacterGuard();
        services.AddScoped<IAutomationRuleService, AutomationRuleService>();
        services.AddScoped<IAutomationApprovalResolver, AutomationApprovalResolver>();
        services.AddScoped<IAutomationTriggerPublisher, AutomationTriggerPublisher>();
        // Jarvis reacts to events on its own (watch fired, task failed, new commitment, a reply needed).
        services.AddSingleton<Jarvis.Application.Events.IAgentReactionScheduler>(sp =>
            sp.GetRequiredService<TemporalReminderScheduler>());
        services.AddScoped<Jarvis.Application.Events.IJarvisEventHandler, Jarvis.Application.Events.AgentReactionHandler>();
        services.AddScoped<Jarvis.Application.Events.AgentReactionRunner>();
        services.AddScoped<AutomationEventBus>();
        // Automation events also feed the event spine (activity feed, links, Jarvis's reactions).
        services.AddScoped<IAutomationEventBus>(sp => new Jarvis.Application.Events.AutomationEventBridge(
            sp.GetRequiredService<AutomationEventBus>(),
            sp.GetRequiredService<Jarvis.Application.Events.IJarvisEventBus>()));
        services.AddSingleton<IAutomationScheduler>(provider => provider.GetRequiredService<TemporalReminderScheduler>());
        services.AddScoped<IJarvisTaskRepository, WorkflowRepository>();
        services.AddScoped<IJarvisTaskService, JarvisTaskService>();
        services.AddSingleton<PublicJsonMetricReader>();
        services.AddSingleton<CalendarFeedCache>();
        services.AddScoped<ICalendarFeed, CalendarFeed>();
        services.AddScoped<Jarvis.Application.Planner.IDayPlannerService, Jarvis.Application.Planner.DayPlannerService>();
        services.AddScoped<WatchMetricReader>();
        services.AddScoped<Jarvis.Application.Integrations.IMcpOAuthService, Jarvis.Mcp.McpOAuthService>();
        services.AddSingleton<ITaskRunAbort, TaskRunAbort>();
        services.AddJarvisAgent(configuration);
        services.AddSingleton<Jarvis.Application.Realtime.IRealtimePublisher, Devices.SignalRRealtimePublisher>();
        services.AddSingleton<Jarvis.Application.Devices.IDeviceInvoker, Devices.SignalRDeviceInvoker>();
        services.AddHttpClient("a2a", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<Jarvis.Application.Discover.IDuelPeerClient, Jarvis.Api.Discover.DuelPeerClient>();
        // Server connections outlive the request so chat turns do not restart every MCP server.
        services.AddSingleton<McpConnectionPool>();
        services.AddScoped<McpToolHost>();
        services.AddScoped<AgentRunCoordinator>();
        services.AddScoped<Jarvis.Api.Endpoints.ModelAssignmentValidator>();
        services.AddScoped<ConversationTurnService>();
        services.AddScoped<ApprovalDecisionService>();
        services.AddSingleton<RemoteQueryHost>();
        services.AddSingleton<RemoteQueryExecutor>();
        services.AddSingleton<TurnPrewarmer>();
        services.AddSingleton<VoiceBackendSession>();
        services.AddSingleton(provider => Jarvis.Api.Realtime.Engines.VoiceLatencyTargets.From(
            provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton<Jarvis.Api.Realtime.Engines.VoiceMetricsStore>();
        services.AddSingleton<Jarvis.Api.Realtime.Engines.VoiceToolInvoker>();
        services.AddSingleton<Jarvis.Api.Realtime.Engines.VoiceEngineFactory>();
        services.AddSingleton<VoiceRuntime>();
        services.AddHostedService(provider => provider.GetRequiredService<VoiceRuntime>());
        services.AddSingleton<CodexInstallation>();
        // The Codex model list comes from the installed CLI, which only the API host runs.
        services.AddSingleton<Jarvis.Agents.ModelProviders.Catalog.IModelCatalogSource,
            Jarvis.Agents.ModelProviders.Catalog.CodexCatalogSource>();
        services.AddHostedService<CodexVersionGuard>();
        services.AddSingleton<CodexSignIn>();
        services.AddHttpClient("firebase-messaging", client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddHostedService<NotificationPushWorker>();
        services.AddHostedService<PushDigestWorker>();
        services.AddHostedService<Security.RefreshTokenCleanupWorker>();
        services.AddHostedService<NotificationRealtimeWorker>();
        services.AddJarvisChannels(configuration);
        services.AddSignalR();
        services.AddOpenApi();
        services.AddCors(options => options.AddDefaultPolicy(policy => policy
            .WithOrigins(configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ??
                         ["http://localhost:5137", "http://localhost:3000"])
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));
        return services;
    }
}
