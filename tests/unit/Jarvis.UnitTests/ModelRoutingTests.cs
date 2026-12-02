using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.ModelProviders.Catalog;
using Jarvis.Api.Endpoints;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jarvis.UnitTests;

public sealed class ModelRoutingTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ai-gateway-models.json");

    [Fact]
    public void Version_one_documents_route_every_slot_like_before()
    {
        var legacy = new ModelSettings(ModelSettings.OpenRouter, "anthropic/claude-sonnet-4.5", "google/gemini-2.5-flash",
            "high", "openai/text-embedding-3-small");

        Assert.Equal(new ModelAssignment("openrouter", "anthropic/claude-sonnet-4.5", "high"),
            legacy.Assignment(ModelSlots.Primary));
        Assert.Equal(new ModelAssignment("openrouter", "google/gemini-2.5-flash"), legacy.Effective(ModelSlots.Fast));
        Assert.Equal(new ModelAssignment("openrouter", "openai/text-embedding-3-small"),
            legacy.Assignment(ModelSlots.Embedding));
        Assert.Null(legacy.Assignment(ModelSlots.TextToSpeech));
        // The voice pipeline's model falls back to the fast model, then the primary one.
        Assert.Equal("google/gemini-2.5-flash", legacy.Effective(ModelSlots.Voice)?.Model);
    }

    [Fact]
    public void Normalize_upgrades_to_version_two_and_keeps_the_legacy_fields_in_sync()
    {
        var upgraded = new ModelSettings(ModelSettings.Codex, "gpt-5.4", EmbeddingModel: "openai/text-embedding-3-small")
            .Normalize();

        Assert.Equal(ModelSettings.CurrentVersion, upgraded.Version);
        Assert.Equal(new ModelAssignment("codex", "gpt-5.4"), upgraded.Assignments![ModelSlots.Primary]);
        Assert.Equal("openrouter", upgraded.Assignments[ModelSlots.Embedding].Provider);

        var mixed = upgraded
            .WithAssignment(ModelSlots.Primary, new ModelAssignment("vercel", "deepseek/deepseek-v4.1-flash"))
            .WithAssignment(ModelSlots.TextToSpeech, new ModelAssignment("vercel", "elevenlabs/eleven-flash-v2.5",
                Voice: "hpp4J3VqNfWAUOO0d1Us"))
            .Normalize();

        Assert.Equal("vercel", mixed.Provider);
        Assert.Equal("deepseek/deepseek-v4.1-flash", mixed.ChatModel);
        Assert.Equal("hpp4J3VqNfWAUOO0d1Us", mixed.Assignment(ModelSlots.TextToSpeech)?.Voice);
        // Clearing a slot in a version 2 document never resurrects the legacy value.
        var cleared = mixed.WithAssignment(ModelSlots.Embedding, null).Normalize();
        Assert.Null(cleared.Assignment(ModelSlots.Embedding));
        Assert.Null(cleared.EmbeddingModel);
    }

    [Fact]
    public void Version_two_documents_round_trip_through_json()
    {
        var settings = ModelSettings.Default
            .WithAssignment(ModelSlots.Primary, new ModelAssignment("vercel", "openai/gpt-5-mini", "low"))
            .WithAssignment(ModelSlots.SpeechToText, new ModelAssignment("vercel", "elevenlabs/scribe-v2-realtime"))
            with
            {
                Fallbacks = new Dictionary<string, IReadOnlyList<ModelAssignment>>
                {
                    [ModelSlots.Primary] = [new ModelAssignment("codex", null)]
                }
            };
        var json = JsonSerializer.Serialize(settings.Normalize(), JsonSerializerOptions.Web);
        var back = JsonSerializer.Deserialize<ModelSettings>(json, JsonSerializerOptions.Web)!;

        Assert.Equal(settings.Normalize(), back);
        Assert.Equal("codex", back.FallbacksFor(ModelSlots.Primary).Single().Provider);
    }

    [Theory]
    [InlineData("primary", "elevenlabs", "eleven_flash_v2_5")]
    [InlineData("tts", "codex", null)]
    [InlineData("realtime", "openrouter", "openai/gpt-audio")]
    [InlineData("tts", "vercel", null)]
    [InlineData("bogus", "vercel", "x/y")]
    public void Normalize_rejects_providers_that_cannot_serve_a_slot(string slot, string provider, string? model)
    {
        var settings = ModelSettings.Default with
        {
            Assignments = new Dictionary<string, ModelAssignment> { [slot] = new(provider, model) }
        };
        Assert.Throws<ArgumentException>(() => settings.Normalize());
    }

    [Fact]
    public void Profile_overrides_keep_each_slots_provider()
    {
        var settings = ModelSettings.Default
            .WithAssignment(ModelSlots.Primary, new ModelAssignment("vercel", "openai/gpt-5-mini"))
            .Normalize();

        var overlaid = settings.WithModelOverrides("anthropic/claude-sonnet-4.6", "openai/gpt-5-nano", "high");

        Assert.Equal(new ModelAssignment("vercel", "anthropic/claude-sonnet-4.6", "high"),
            overlaid.Assignment(ModelSlots.Primary));
        Assert.Equal(new ModelAssignment("vercel", "openai/gpt-5-nano"), overlaid.Assignment(ModelSlots.Fast));
    }

    [Fact]
    public void Gateway_catalog_maps_types_tags_and_pricing_to_slots()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        var models = VercelGatewayCatalogSource.Parse(document.RootElement).ToDictionary(model => model.Id);

        var deepseek = models["deepseek/deepseek-v4.1-flash"];
        Assert.Equal([ModelSlots.Primary, ModelSlots.Fast, ModelSlots.Voice], deepseek.Slots);
        Assert.True(deepseek.Capabilities.Tools);

        var flash = models["elevenlabs/eleven-flash-v2.5"];
        Assert.Equal([ModelSlots.TextToSpeech], flash.Slots);
        Assert.True(flash.Capabilities.Streaming);
        Assert.Equal(40m, flash.Price(CatalogPriceKinds.Characters)); // $0.00004 per character
        Assert.Null(flash.Price(CatalogPriceKinds.Input));

        Assert.False(models.ContainsKey("elevenlabs/music-v2")); // music is not speech
        Assert.True(models["elevenlabs/scribe-v2-realtime"].Capabilities.Streaming);
        Assert.False(models["elevenlabs/scribe-v2"].Capabilities.Streaming);
        Assert.Equal(0.003667m, models["elevenlabs/scribe-v2"].Price(CatalogPriceKinds.AudioDuration));
        Assert.Equal([ModelSlots.Embedding], models["openai/text-embedding-3-small"].Slots);
        Assert.True(models["openai/gpt-realtime-2"].Available);
        Assert.False(models["openai/gpt-live-1"].Available);
    }

    [Fact]
    public async Task Catalog_queries_filter_by_slot_capability_and_search_and_hide_toolless_chat_models()
    {
        var source = new FakeSource(ModelProviderIds.Vercel, GatewayModels());
        var catalog = new ModelCatalogService([source], new ProviderHealthMonitor(),
            NullLogger<ModelCatalogService>.Instance);

        var speech = await catalog.QueryAsync(new CatalogQuery(ModelSlots.TextToSpeech), NoKey, CancellationToken.None);
        Assert.Equal(["elevenlabs/eleven-flash-v2.5"], speech.Models.Select(model => model.Id));

        var chat = await catalog.QueryAsync(new CatalogQuery(ModelSlots.Primary), NoKey, CancellationToken.None);
        Assert.DoesNotContain(chat.Models, model => model.Id == "test/no-tools");
        var fast = await catalog.QueryAsync(new CatalogQuery(ModelSlots.Fast), NoKey, CancellationToken.None);
        Assert.Contains(fast.Models, model => model.Id == "test/no-tools");

        var streaming = await catalog.QueryAsync(new CatalogQuery(ModelSlots.SpeechToText,
            Capabilities: ["streaming"]), NoKey, CancellationToken.None);
        Assert.Equal(["elevenlabs/scribe-v2-realtime"], streaming.Models.Select(model => model.Id));

        var search = await catalog.QueryAsync(new CatalogQuery(ModelSlots.Primary, Search: "deepseek flash"), NoKey,
            CancellationToken.None);
        Assert.Equal(["deepseek/deepseek-v4.1-flash"], search.Models.Select(model => model.Id));

        var realtime = await catalog.QueryAsync(new CatalogQuery(ModelSlots.Realtime), NoKey, CancellationToken.None);
        Assert.Equal("openai/gpt-live-1", realtime.Models[^1].Id); // unavailable models sort last
        Assert.Equal(1, source.Fetches);
    }

    [Fact]
    public async Task Catalog_serves_stale_entries_while_one_refresh_runs()
    {
        var clock = new ManualClock();
        var source = new FakeSource(ModelProviderIds.Vercel, GatewayModels());
        var catalog = new ModelCatalogService([source], new ProviderHealthMonitor(clock),
            NullLogger<ModelCatalogService>.Instance, clock);

        await catalog.GetProviderAsync(ModelProviderIds.Vercel, null, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(11));
        source.Fail = true;
        var stale = await catalog.GetProviderAsync(ModelProviderIds.Vercel, null, CancellationToken.None);

        Assert.NotEmpty(stale);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(2, source.Fetches);
    }

    [Fact]
    public async Task Compatibility_rejects_wrong_kinds_and_toolless_primary_models()
    {
        var models = GatewayModels().ToDictionary(model => model.Id);

        Assert.Null(ModelCompatibility.Check(ModelSlots.Primary, models["deepseek/deepseek-v4.1-flash"]));
        Assert.NotNull(ModelCompatibility.Check(ModelSlots.Primary, models["test/no-tools"]));
        Assert.NotNull(ModelCompatibility.Check(ModelSlots.Embedding, models["deepseek/deepseek-v4.1-flash"]));
        Assert.NotNull(ModelCompatibility.Check(ModelSlots.Realtime, models["openai/gpt-live-1"]));
        Assert.Null(ModelCompatibility.Check(ModelSlots.SpeechToText, models["elevenlabs/scribe-v2-realtime"]));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Fallback_client_switches_provider_before_the_first_token_only()
    {
        var health = new ProviderHealthMonitor();
        var failing = new ScriptedClient(failFirst: true);
        var working = new ScriptedClient(failFirst: false, text: "from fallback");
        var client = new FallbackChatClient(
        [
            new FallbackChatClient.Candidate("vercel", "a", failing),
            new FallbackChatClient.Candidate("codex", null, working)
        ], health, NullLogger.Instance);

        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            text += update.Text;

        Assert.Equal("from fallback", text);
        Assert.Equal(1, health.Get("vercel").RecentFailures);

        // A failure after the first token is the caller's to see; a second half-answer must never be spliced in.
        var midway = new FallbackChatClient(
        [
            new FallbackChatClient.Candidate("vercel", "a", new ScriptedClient(failFirst: false, failAfterFirst: true)),
            new FallbackChatClient.Candidate("codex", null, working)
        ], health, NullLogger.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in midway.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });
    }

    [Fact]
    public void Health_monitor_opens_the_circuit_after_repeated_failures()
    {
        var clock = new ManualClock();
        var health = new ProviderHealthMonitor(clock);
        for (var i = 0; i < ProviderHealthMonitor.FailuresToOpen; i++) health.RecordFailure("vercel", "boom");

        Assert.True(health.IsOpen("vercel"));
        Assert.Equal(ProviderHealthStatus.Down, health.Get("vercel").Status);
        clock.Advance(ProviderHealthMonitor.OpenFor + TimeSpan.FromSeconds(1));
        Assert.False(health.IsOpen("vercel"));
        health.RecordSuccess("vercel", 120);
        Assert.Equal(ProviderHealthStatus.Healthy, health.Get("vercel").Status);
    }

    [Theory]
    [InlineData(503, true)]
    [InlineData(429, true)]
    [InlineData(403, true)]
    [InlineData(400, false)]
    public void Only_provider_side_failures_trigger_a_fallback(int status, bool recoverable)
    {
        var exception = new ClientResultException("failed", new FakeResponse(status));
        Assert.Equal(recoverable, FallbackChatClient.IsRecoverable(exception, CancellationToken.None));
    }

    [Fact]
    public void Embedding_status_names_the_provider_of_owner_models()
    {
        var status = new Jarvis.Application.Memory.MemoryIndexStatus(4, 2, 0, null);
        Assert.Equal("vercel", ModelSettingsEndpoints.ToEmbeddingStatus("vercel:openai/text-embedding-3-small", status).Source);
        Assert.Equal("openrouter", ModelSettingsEndpoints.ToEmbeddingStatus("openrouter:x/y", status).Source);
        Assert.Equal("local", ModelSettingsEndpoints.ToEmbeddingStatus("server:nomic", status).Source);
    }

    [Fact]
    public void Save_requests_with_assignments_change_only_the_named_slots()
    {
        var current = new ModelSettings(ModelSettings.Codex, "gpt-5.4", EmbeddingModel: "openai/text-embedding-3-small");
        var request = new SaveModelSettingsRequest(null, null, null, null, null,
            new Dictionary<string, ModelAssignment?>
            {
                ["tts"] = new("vercel", "elevenlabs/eleven-flash-v2.5", Voice: "hpp4J3VqNfWAUOO0d1Us"),
                ["embedding"] = null
            });

        var saved = ModelSettingsEndpoints.Build(request, current).Normalize();

        Assert.Equal("gpt-5.4", saved.Assignment(ModelSlots.Primary)?.Model);
        Assert.Null(saved.Assignment(ModelSlots.Embedding));
        Assert.Equal("elevenlabs/eleven-flash-v2.5", saved.Assignment(ModelSlots.TextToSpeech)?.Model);
    }

    private static Task<string?> NoKey(string _) => Task.FromResult<string?>(null);

    internal static IReadOnlyList<CatalogModel> GatewayModels()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(FixturePath));
        var models = VercelGatewayCatalogSource.Parse(document.RootElement).ToList();
        models.Add(new CatalogModel(ModelProviderIds.Vercel, "test/no-tools", "No tools", null,
            [ModelSlots.Primary, ModelSlots.Fast, ModelSlots.Voice], ["text"], ["text"], 8192, new CatalogCapabilities(), []));
        return models;
    }

    private sealed class FakeSource(string provider, IReadOnlyList<CatalogModel> models) : IModelCatalogSource
    {
        public int Fetches;
        public bool Fail;
        public string Provider => provider;
        public bool CatalogNeedsKey => false;

        public Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Fetches);
            return Fail ? throw new HttpRequestException("down") : Task.FromResult(models);
        }
    }

    internal sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class ScriptedClient(bool failFirst, string text = "ok", bool failAfterFirst = false) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            failFirst ? throw new HttpRequestException("down") : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (failFirst) throw new HttpRequestException("down");
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
            if (failAfterFirst) throw new HttpRequestException("lost");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeResponse(int status) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => ((HttpStatusCode)status).ToString();
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.FromString("");
        protected override PipelineResponseHeaders HeadersCore => throw new NotSupportedException();
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Content);
        public override void Dispose() { }
    }
}
