using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Vocabula.Core.AI;

public sealed class MistralClient : IMistralClient
{
    // Bounds so one call can never pin an HTTP request past the load
    // balancer's idle timeout: 3 attempts x 30 s per-attempt HttpClient
    // timeout (set in Program.cs) + at most ~7 s of backoff per gap.
    private const int MaxAttempts = 3;
    private const double MaxBackoffSeconds = 5;
    private const double MaxRetryAfterSeconds = 10;

    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;

    public MistralClient(HttpClient httpClient, string apiKey, ILogger<MistralClient>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
        _logger = logger ?? NullLogger<MistralClient>.Instance;
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<T> SendAsync<T>(
        object request,
        JsonSerializerOptions jsonOptions,
        string endpointPath = "v1/chat/completions",
        CancellationToken cancellationToken = default)
    {
        var random = new Random();
        HttpResponseMessage? response = null;
        string responseBody = string.Empty;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            response?.Dispose();
            response = null;

            cancellationToken.ThrowIfCancellationRequested();

            var stopwatch = Stopwatch.StartNew();
            try
            {
                response = await _httpClient.PostAsJsonAsync(
                    endpointPath,
                    request,
                    jsonOptions,
                    cancellationToken);
                responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                stopwatch.Stop();

                _logger.LogInformation(
                    "Mistral {Endpoint} attempt {Attempt}/{MaxAttempts} -> {StatusCode} in {ElapsedMs} ms",
                    endpointPath, attempt + 1, MaxAttempts, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

                if (response.IsSuccessStatusCode)
                {
                    break;
                }

                if (!IsTransientError(response.StatusCode))
                {
                    break;
                }

                if (attempt < MaxAttempts - 1)
                {
                    await DelayWithBackoffAsync(attempt, response, random, cancellationToken);
                }
            }
            catch
            {
                stopwatch.Stop();
                _logger.LogWarning(
                    "Mistral {Endpoint} attempt {Attempt}/{MaxAttempts} threw after {ElapsedMs} ms",
                    endpointPath, attempt + 1, MaxAttempts, stopwatch.ElapsedMilliseconds);

                if (attempt < MaxAttempts - 1)
                {
                    await DelayWithBackoffAsync(attempt, response, random, cancellationToken);
                }
                else
                {
                    throw;
                }
            }
        }

        if (response == null)
        {
            throw new InvalidOperationException("No response received from Mistral.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Mistral returned {(int)response.StatusCode} ({response.ReasonPhrase}): {responseBody}");
        }

        var completion = JsonSerializer.Deserialize<ChatCompletion>(responseBody, jsonOptions)
                         ?? throw new InvalidOperationException("Mistral returned an empty response.");
        var content = completion.Choices.FirstOrDefault()?.Message.Content;
        if (content == null)
        {
            throw new InvalidOperationException("Mistral returned no completion content.");
        }

        return JsonSerializer.Deserialize<T>(ContentToText(content.Value), jsonOptions)
               ?? throw new InvalidOperationException("Mistral returned empty structured JSON.");

        // message.content is normally a string, but some models/answers
        // return an array of content parts - concatenate their text.
        static string ContentToText(JsonElement content) => content.ValueKind switch
        {
            JsonValueKind.String => content.GetString()
                ?? throw new InvalidOperationException("Mistral returned empty message content."),
            JsonValueKind.Array => string.Concat(content.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.Object
                               && part.TryGetProperty("text", out var text)
                               && text.ValueKind == JsonValueKind.String)
                .Select(part => part.GetProperty("text").GetString())),
            _ => throw new InvalidOperationException(
                $"Mistral returned unsupported message content kind: {content.ValueKind}.")
        };

        static bool IsTransientError(HttpStatusCode statusCode)
        {
            return statusCode switch
            {
                HttpStatusCode.RequestTimeout        => true,
                HttpStatusCode.TooManyRequests      => true,
                HttpStatusCode.InternalServerError   => true,
                HttpStatusCode.BadGateway            => true,
                HttpStatusCode.ServiceUnavailable    => true,
                HttpStatusCode.GatewayTimeout        => true,
                _                                   => false
            };
        }

        async Task DelayWithBackoffAsync(
            int attempt,
            HttpResponseMessage? lastResponse,
            Random random,
            CancellationToken ct)
        {
            // Capped exponential backoff: the ALB gives up on the request
            // long before an uncapped 2^n schedule would finish, so waiting
            // longer only burns server capacity on orphaned work.
            var baseDelay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), MaxBackoffSeconds));
            var jitter = TimeSpan.FromMilliseconds(random.Next(0, 500));
            var delay = baseDelay + jitter;

            var retryAfter = lastResponse?.Headers?.RetryAfter?.Delta;
            if (retryAfter != null)
            {
                delay = TimeSpan.FromSeconds(Math.Min(retryAfter.Value.TotalSeconds, MaxRetryAfterSeconds));
            }

            await Task.Delay(delay, ct);
        }
    }

    private sealed record ChatCompletion(IReadOnlyList<Choice> Choices);
    private sealed record Choice(Message Message);
    private sealed record Message(JsonElement Content);
}
