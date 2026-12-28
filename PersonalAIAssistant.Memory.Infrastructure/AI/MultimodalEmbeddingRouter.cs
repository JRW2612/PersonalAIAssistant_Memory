using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonalAIAssistant.Memory.Core.DTOs;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;
using PersonalAIAssistant.Memory.Infrastructure.AI.Gemini;
using PersonalAIAssistant.Memory.Infrastructure.AI.Local;
using PersonalAIAssistant.Memory.Infrastructure.AI.Ollama;
using PersonalAIAssistant.Memory.Infrastructure.AI.OpenAi;

namespace PersonalAIAssistant.Memory.Infrastructure.AI
{
    /// <summary>
    /// Composite router that delegates embedding operations to Gemini, OpenAI/CLIP, Ollama,
    /// or the built-in local fallback based on user context, configuration, and available credentials.
    /// </summary>
    public class MultimodalEmbeddingRouter : IEmbeddingService
    {
        private readonly OpenAiEmbeddingService _openAiEmbedding;
        private readonly GeminiMultimodalEmbeddingService _geminiEmbedding;
        private readonly OllamaEmbeddingService? _ollamaEmbedding;
        private readonly LocalFallbackEmbeddingService? _localEmbedding;
        private readonly AiProviderOptions _options;
        private readonly IUserContext _userContext;
        private readonly ILogger<MultimodalEmbeddingRouter> _logger;

        public MultimodalEmbeddingRouter(
            OpenAiEmbeddingService openAiEmbedding,
            GeminiMultimodalEmbeddingService geminiEmbedding,
            IOptions<AiProviderOptions> options,
            IUserContext userContext,
            ILogger<MultimodalEmbeddingRouter> logger,
            OllamaEmbeddingService? ollamaEmbedding = null,
            LocalFallbackEmbeddingService? localEmbedding = null)
        {
            _openAiEmbedding = openAiEmbedding;
            _geminiEmbedding = geminiEmbedding;
            _ollamaEmbedding = ollamaEmbedding;
            _localEmbedding = localEmbedding;
            _options = options.Value;
            _userContext = userContext;
            _logger = logger;
        }

        private string ResolveTarget()
        {
            var preferred = _userContext.PreferredProvider?.Trim().ToLowerInvariant();
            if (preferred is "gemini" or "openai" or "ollama" or "local")
            {
                return preferred;
            }

            var configuredDefault = _options.Default?.Trim().ToLowerInvariant();
            if (configuredDefault is "local")
            {
                return "local";
            }

            if (configuredDefault is "ollama" && _ollamaEmbedding != null)
            {
                return "ollama";
            }

            if (configuredDefault is "gemini")
            {
                if (HasGeminiKey() || _localEmbedding is null) return "gemini";
                return ResolveAutoTarget();
            }

            if (configuredDefault is "openai")
            {
                if (HasOpenAiKey() || _localEmbedding is null) return "openai";
                return ResolveAutoTarget();
            }

            return ResolveAutoTarget();
        }

        private string ResolveAutoTarget()
        {
            if (HasGeminiKey()) return "gemini";
            if (HasOpenAiKey()) return "openai";
            if (_ollamaEmbedding != null && !string.IsNullOrWhiteSpace(_options.Ollama.BaseUrl)) return "ollama";
            return _localEmbedding != null ? "local" : "openai";
        }

        private bool HasGeminiKey() =>
            AiProviderOptions.IsUsableApiKey(_userContext.GetApiKey("gemini"))
            || AiProviderOptions.IsUsableApiKey(_options.Gemini.ApiKey);

        private bool HasOpenAiKey() =>
            AiProviderOptions.IsUsableApiKey(_userContext.GetApiKey("openai"))
            || AiProviderOptions.IsUsableApiKey(_options.OpenAi.ApiKey);

        public async Task<EmbeddingResult> GenerateEmbeddingAsync(string text, CancellationToken ct)
        {
            var target = ResolveTarget();
            switch (target)
            {
                case "gemini":
                    try { return await _geminiEmbedding.GenerateEmbeddingAsync(text, ct); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EmbeddingRouter] Gemini text embedding failed. Falling back.");
                    }
                    break;
                case "ollama" when _ollamaEmbedding != null:
                    try { return await _ollamaEmbedding.GenerateEmbeddingAsync(text, ct); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EmbeddingRouter] Ollama text embedding failed. Falling back.");
                    }
                    break;
                case "local" when _localEmbedding != null:
                    return await _localEmbedding.GenerateEmbeddingAsync(text, ct);
                case "openai":
                    return await _openAiEmbedding.GenerateEmbeddingAsync(text, ct);
            }

            if (_localEmbedding != null && !HasOpenAiKey())
            {
                return await _localEmbedding.GenerateEmbeddingAsync(text, ct);
            }

            return await _openAiEmbedding.GenerateEmbeddingAsync(text, ct);
        }

        public async Task<EmbeddingResult> GenerateVisualEmbeddingAsync(VisualContent visualContent, CancellationToken ct)
        {
            var target = ResolveTarget();
            switch (target)
            {
                case "gemini":
                    try { return await _geminiEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EmbeddingRouter] Gemini visual embedding failed. Falling back.");
                    }
                    break;
                case "ollama" when _ollamaEmbedding != null:
                    return await _ollamaEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct);
                case "local" when _localEmbedding != null:
                    return await _localEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct);
                case "openai":
                    return await _openAiEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct);
            }

            if (_localEmbedding != null && !HasOpenAiKey())
            {
                return await _localEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct);
            }

            return await _openAiEmbedding.GenerateVisualEmbeddingAsync(visualContent, ct);
        }

        public async Task<EmbeddingResult> GenerateMultimodalEmbeddingAsync(MultimodalEmbeddingRequest request, CancellationToken ct)
        {
            var target = ResolveTarget();
            switch (target)
            {
                case "gemini":
                    try { return await _geminiEmbedding.GenerateMultimodalEmbeddingAsync(request, ct); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EmbeddingRouter] Gemini multimodal embedding failed. Falling back.");
                    }
                    break;
                case "ollama" when _ollamaEmbedding != null:
                    try { return await _ollamaEmbedding.GenerateMultimodalEmbeddingAsync(request, ct); }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[EmbeddingRouter] Ollama multimodal embedding failed. Falling back.");
                    }
                    break;
                case "local" when _localEmbedding != null:
                    return await _localEmbedding.GenerateMultimodalEmbeddingAsync(request, ct);
                case "openai":
                    return await _openAiEmbedding.GenerateMultimodalEmbeddingAsync(request, ct);
            }

            if (_localEmbedding != null && !HasOpenAiKey())
            {
                return await _localEmbedding.GenerateMultimodalEmbeddingAsync(request, ct);
            }

            return await _openAiEmbedding.GenerateMultimodalEmbeddingAsync(request, ct);
        }
    }
}
