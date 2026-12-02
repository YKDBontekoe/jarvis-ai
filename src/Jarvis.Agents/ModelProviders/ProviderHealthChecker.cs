using System.Diagnostics;
using System.Net.Http.Headers;
using Jarvis.Application.Models;

namespace Jarvis.Agents.ModelProviders;

/// <summary>
/// Active provider checks for Settings: each call proves both reachability and that the owner's key is accepted,
/// using an endpoint that costs nothing (gateway credits, OpenRouter key info, ElevenLabs user).
/// </summary>
public sealed class ProviderHealthChecker(IHttpClientFactory httpFactory, ModelProviderEndpoints endpoints,
    ProviderHealthMonitor health)
{
    public async Task<ProviderHealth> CheckAsync(string provider, string? apiKey, CancellationToken cancellationToken)
    {
        if (ModelProviderIds.NeedsKey(provider) && apiKey is null)
            return new ProviderHealth(provider, ProviderHealthStatus.Unknown, DateTimeOffset.UtcNow, null, 0,
                "No API key saved.");
        var request = provider switch
        {
            ModelProviderIds.Vercel => Bearer(new Uri(endpoints.VercelOpenAi, "credits"), apiKey!),
            ModelProviderIds.OpenRouter => Bearer(new Uri(endpoints.OpenRouter, "key"), apiKey!),
            ModelProviderIds.ElevenLabs => ElevenLabs(new Uri(endpoints.ElevenLabs, "v1/user"), apiKey!),
            _ => null
        };
        if (request is null) return health.Get(provider);
        var started = Stopwatch.GetTimestamp();
        using (request)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await httpFactory.CreateClient(Catalog.CatalogHttp.Name)
                    .SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode)
                    health.RecordSuccess(provider, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                else
                    health.RecordFailure(provider, (int)response.StatusCode is 401 or 403
                        ? "The provider rejected the API key."
                        : $"The provider answered {(int)response.StatusCode}.");
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException &&
                                              !cancellationToken.IsCancellationRequested)
            {
                health.RecordFailure(provider, exception is OperationCanceledException
                    ? "The provider did not answer within 10 seconds."
                    : "The provider could not be reached.");
            }
        }
        return health.Get(provider);
    }

    private static HttpRequestMessage Bearer(Uri uri, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private static HttpRequestMessage ElevenLabs(Uri uri, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("xi-api-key", key);
        return request;
    }
}
