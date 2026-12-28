using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;
using Polly.Registry;

namespace PersonalAIAssistant.Memory.Infrastructure.AI.Ollama
{
    /// <summary>
    /// IAIProvider implementation for a local or self-hosted Ollama server (/api/chat).
    /// Configured via AI:Ollama:* or env vars OLLAMA_BASE_URL / OLLAMA_HOST and OLLAMA_MODEL.
    /// </summary>
    public sealed class OllamaChatProvider : IAIProvider
    {
        public string ProviderName => "ollama";

        private readonly HttpClient _http;
        private readonly OllamaOptions _opts;
        private readonly ResiliencePipelineProvider<string> _polly;
        private readonly ILogger<OllamaChatProvider> _logger;
        private readonly IAiMetricsLogger _metrics;
        private readonly IAiGovernanceValidator _governance;
        private readonly IUserContext _userContext;

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public OllamaChatProvider(
            IHttpClientFactory httpFactory,
            IOptions<AiProviderOptions> opts,
            ResiliencePipelineProvider<string> polly,
            ILogger<OllamaChatProvider> logger,
            IAiMetricsLogger metrics,
            IAiGovernanceValidator governance,
            IUserContext userContext)
        {
            _http = httpFactory.CreateClient("ollama");
            _opts = opts.Value.Ollama;
            _polly = polly;
            _logger = logger;
            _metrics = metrics;
            _governance = governance;
            _userContext = userContext;
        }

        public async Task<string> GetResponseAsync(string prompt, CancellationToken ct)
        {
            _governance.ValidateProvider(ProviderName);

            if (string.IsNullOrWhiteSpace(_opts.BaseUrl) && _http.BaseAddress is null)
            {
                throw new InvalidOperationException(
                    "[Ollama] No BaseUrl configured. Set OLLAMA_BASE_URL (or OLLAMA_HOST / AI:Ollama:BaseUrl).");
            }

            var pipeline = _polly.GetPipeline("AiServiceProtection");
            return await pipeline.ExecuteAsync(async token =>
            {
                var requestBody = new OllamaChatRequest
                {
                    Model = _opts.Model,
                    Stream = false,
                    Messages = [new OllamaMessage { Role = "user", Content = prompt }],
                    Options = new OllamaGenerationOptions
                    {
                        NumPredict = _opts.MaxTokens,
                        Temperature = _opts.Temperature
                    }
                };

                _logger.LogDebug("[Ollama] Sending request — model: {Model}, prompt length: {Len}",
                    requestBody.Model, prompt.Length);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/chat")
                {
                    Content = JsonContent.Create(requestBody, options: JsonOpts)
                };
                httpRequest.Headers.TryAddWithoutValidation("X-AI-User-Id", string.IsNullOrWhiteSpace(_userContext.UserId) ? "system" : _userContext.UserId);
                httpRequest.Headers.TryAddWithoutValidation("X-AI-Model", requestBody.Model);
                httpRequest.Headers.TryAddWithoutValidation("X-AI-Operation", "chat");
                foreach (var header in _governance.GetComplianceHeaders())
                {
                    httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                var start = DateTimeOffset.UtcNow;
                using var response = await _http.SendAsync(httpRequest, token);
                response.EnsureSuccessStatusCode();
                var latency = DateTimeOffset.UtcNow - start;

                var body = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(JsonOpts, token)
                    ?? throw new InvalidOperationException("[Ollama] Empty response body.");

                var text = body.Message?.Content
                    ?? throw new InvalidOperationException("[Ollama] No content in response message.");

                var promptTokens = body.PromptEvalCount ?? 0;
                var completionTokens = body.EvalCount ?? 0;

                _metrics.Record(new AiCallMetrics(
                    Provider: ProviderName,
                    Model: requestBody.Model,
                    Operation: "chat",
                    PromptTokens: promptTokens,
                    CompletionTokens: completionTokens,
                    TotalTokens: promptTokens + completionTokens,
                    EstimatedCostUsd: 0.0,
                    Latency: latency,
                    WasCacheHit: false,
                    WasFallback: false,
                    UserId: string.IsNullOrWhiteSpace(_userContext.UserId) ? null : _userContext.UserId,
                    Timestamp: DateTime.UtcNow));

                return text;
            }, ct);
        }

        private sealed class OllamaChatRequest
        {
            public string Model { get; set; } = string.Empty;
            public bool Stream { get; set; }
            public List<OllamaMessage> Messages { get; set; } = [];
            public OllamaGenerationOptions? Options { get; set; }
        }

        private sealed class OllamaGenerationOptions
        {
            [JsonPropertyName("num_predict")]
            public int NumPredict { get; set; }
            public double Temperature { get; set; }
        }

        private sealed class OllamaMessage
        {
            public string Role { get; set; } = string.Empty;
            public string Content { get; set; } = string.Empty;
        }

        private sealed class OllamaChatResponse
        {
            public OllamaMessage? Message { get; set; }
            [JsonPropertyName("prompt_eval_count")]
            public int? PromptEvalCount { get; set; }
            [JsonPropertyName("eval_count")]
            public int? EvalCount { get; set; }
        }
    }
}
