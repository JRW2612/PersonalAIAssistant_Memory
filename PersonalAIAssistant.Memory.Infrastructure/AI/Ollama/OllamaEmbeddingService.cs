using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonalAIAssistant.Memory.Core.DTOs;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;
using PersonalAIAssistant.Memory.Infrastructure.AI.Local;

namespace PersonalAIAssistant.Memory.Infrastructure.AI.Ollama
{
    /// <summary>
    /// Embedding service calling a local or self-hosted Ollama server (/api/embed).
    /// Falls back to LocalFallbackEmbeddingService when Ollama is not configured or unreachable.
    /// </summary>
    public sealed class OllamaEmbeddingService : IEmbeddingService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly OllamaOptions _opts;
        private readonly int _localDimensions;
        private readonly IUserContext _userContext;
        private readonly ILogger<OllamaEmbeddingService> _logger;

        public OllamaEmbeddingService(
            IHttpClientFactory httpClientFactory,
            IOptions<AiProviderOptions> opts,
            IUserContext userContext,
            ILogger<OllamaEmbeddingService> logger)
        {
            _httpClientFactory = httpClientFactory;
            _opts = opts.Value.Ollama;
            _localDimensions = opts.Value.Local?.EmbeddingDimensions > 0 ? opts.Value.Local.EmbeddingDimensions : 1536;
            _userContext = userContext;
            _logger = logger;
        }

        public async Task<EmbeddingResult> GenerateEmbeddingAsync(string text, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_opts.BaseUrl))
            {
                return LocalFallbackEmbeddingService.GenerateTextEmbedding(text, _localDimensions);
            }

            try
            {
                var client = _httpClientFactory.CreateClient("ollama");
                var model = string.IsNullOrWhiteSpace(_opts.EmbeddingModel) ? "nomic-embed-text" : _opts.EmbeddingModel;

                using var request = new HttpRequestMessage(HttpMethod.Post, "api/embed")
                {
                    Content = JsonContent.Create(new { model, input = text })
                };
                request.Headers.TryAddWithoutValidation("X-AI-User-Id", string.IsNullOrWhiteSpace(_userContext.UserId) ? "system" : _userContext.UserId);
                request.Headers.TryAddWithoutValidation("X-AI-Model", model);
                request.Headers.TryAddWithoutValidation("X-AI-Operation", "embedding");

                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(cancellationToken: ct);
                var vector = json?.Embeddings?.FirstOrDefault();
                if (vector is { Length: > 0 })
                {
                    return new EmbeddingResult(
                        EmbeddingId: Guid.NewGuid().ToString(),
                        Vector: vector,
                        Provider: "Ollama",
                        Model: model);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "[OllamaEmbed] Request failed. Falling back to built-in local embedding.");
            }

            return LocalFallbackEmbeddingService.GenerateTextEmbedding(text, _localDimensions);
        }

        public Task<EmbeddingResult> GenerateVisualEmbeddingAsync(VisualContent visualContent, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(LocalFallbackEmbeddingService.GenerateVisualEmbedding(visualContent, _localDimensions));
        }

        public async Task<EmbeddingResult> GenerateMultimodalEmbeddingAsync(MultimodalEmbeddingRequest request, CancellationToken ct)
        {
            var hasText = !string.IsNullOrWhiteSpace(request.Text);
            var hasVisual = request.Visual != null && request.Visual.Data.Length > 0;

            if (hasText && !hasVisual)
            {
                return await GenerateEmbeddingAsync(request.Text!, ct);
            }

            if (!hasText && hasVisual)
            {
                return await GenerateVisualEmbeddingAsync(request.Visual!, ct);
            }

            if (!hasText && !hasVisual)
            {
                return LocalFallbackEmbeddingService.GenerateTextEmbedding("empty", _localDimensions);
            }

            var textResult = await GenerateEmbeddingAsync(request.Text!, ct);
            var visualResult = await GenerateVisualEmbeddingAsync(request.Visual!, ct);
            var fused = LocalFallbackEmbeddingService.FuseVectors(
                textResult.Vector,
                visualResult.Vector,
                (float)request.TextWeight,
                (float)request.VisualWeight);

            return new EmbeddingResult(
                EmbeddingId: Guid.NewGuid().ToString(),
                Vector: fused,
                Provider: "Ollama-Multimodal",
                Model: $"{textResult.Model}+{visualResult.Model}");
        }

        private sealed class OllamaEmbedResponse
        {
            [JsonPropertyName("embeddings")]
            public List<float[]>? Embeddings { get; set; }
        }
    }
}
