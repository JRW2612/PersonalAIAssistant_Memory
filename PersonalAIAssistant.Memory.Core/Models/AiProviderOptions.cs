namespace PersonalAIAssistant.Memory.Core.Models
{
    // ─────────────────────────────────────────────
    // Top-level AI router options
    // ─────────────────────────────────────────────

    /// <summary>
    /// Root AI configuration. Bound from the "AI" section of appsettings.
    /// </summary>
    public sealed class AiProviderOptions
    {
        public const string SectionName = "AI";

        /// <summary>
        /// The provider name to use when no per-request override is supplied.
        /// Valid values: "auto", "local", "gemini", "openai", "ollama", "anthropic".
        /// "auto" selects the first configured external provider (Gemini → OpenAI → Ollama → Anthropic)
        /// and falls back to the built-in "local" provider when no API keys or endpoints are set.
        /// </summary>
        public string Default { get; set; } = "auto";

        /// <summary>Whether AI calls are enabled at all (kill-switch).</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// When true, falls back to the built-in "local" provider if the default remote provider
        /// has no configured credentials or endpoint.
        /// </summary>
        public bool FallbackToLocal { get; set; } = true;

        public OpenAiOptions OpenAi { get; set; } = new();
        public GeminiOptions Gemini { get; set; } = new();
        public AnthropicOptions Anthropic { get; set; } = new();
        public OllamaOptions Ollama { get; set; } = new();
        public LocalAiOptions Local { get; set; } = new();
        public ChunkingOptions Chunking { get; set; } = new();

        /// <summary>Returns true when a key is non-empty and not an obvious placeholder template.</summary>
        public static bool IsUsableApiKey(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var trimmed = value.Trim();
            if (trimmed.StartsWith("sk-placeholder", StringComparison.OrdinalIgnoreCase)) return false;
            if (trimmed.StartsWith("REPLACE-WITH-", StringComparison.OrdinalIgnoreCase)) return false;
            if (trimmed.Contains("${", StringComparison.Ordinal) && trimmed.Contains('}')) return false;
            return true;
        }
    }

    // ─────────────────────────────────────────────
    // Provider-specific options
    // ─────────────────────────────────────────────

    /// <summary>
    /// OpenAI provider settings. Bind API key from user-secrets / env var OPENAI__APIKEY.
    /// </summary>
    public sealed class OpenAiOptions
    {
        public const string SectionName = "AI:OpenAi";

        /// <summary>Your OpenAI API key (sk-...).</summary>
        public string ApiKey { get; set; } = string.Empty;

        /// <summary>
        /// Model used by ConsolidateMemoriesCommandHandler (high-quality, larger model).
        /// Default: gpt-4o-mini.
        /// </summary>
        public string ConsolidationModel { get; set; } = "gpt-4o-mini";

        /// <summary>
        /// Model used by CompressMemoryCommandHandler (faster, cheaper model).
        /// Default: gpt-3.5-turbo.
        /// </summary>
        public string CompressionModel { get; set; } = "gpt-3.5-turbo";

        /// <summary>Maximum tokens to request in the completion.</summary>
        public int MaxTokens { get; set; } = 1024;

        /// <summary>Sampling temperature (0 = deterministic, 1 = creative).</summary>
        public double Temperature { get; set; } = 0.3;
    }

    /// <summary>
    /// Gemini (Google Generative Language API) provider settings.
    /// Bind API key from user-secrets / env var GEMINI__APIKEY.
    /// </summary>
    public sealed class GeminiOptions
    {
        public const string SectionName = "AI:Gemini";

        /// <summary>Your Gemini API key (AIza...).</summary>
        public string ApiKey { get; set; } = string.Empty;

        /// <summary>Model for consolidation tasks.</summary>
        public string ConsolidationModel { get; set; } = "gemini-1.5-pro";

        /// <summary>Model for compression tasks (cheaper tier).</summary>
        public string CompressionModel { get; set; } = "gemini-1.5-flash";

        /// <summary>Maximum output tokens.</summary>
        public int MaxOutputTokens { get; set; } = 1024;

        /// <summary>Sampling temperature.</summary>
        public double Temperature { get; set; } = 0.3;
    }

    /// <summary>Anthropic Claude Messages API settings.</summary>
    public sealed class AnthropicOptions
    {
        public const string SectionName = "AI:Anthropic";
        public string ApiKey { get; set; } = string.Empty;
        public string Model { get; set; } = "claude-haiku-4-5-20251001";
        public int MaxTokens { get; set; } = 1024;
        public double Temperature { get; set; } = 0.3;
    }

    /// <summary>
    /// Ollama local/self-hosted LLM provider settings.
    /// Configure via AI:Ollama:* or env vars OLLAMA_BASE_URL / OLLAMA_HOST, OLLAMA_MODEL, OLLAMA_EMBEDDING_MODEL.
    /// </summary>
    public sealed class OllamaOptions
    {
        public const string SectionName = "AI:Ollama";

        /// <summary>Ollama server base URL (e.g. http://localhost:11434). Empty means Ollama is not configured.</summary>
        public string BaseUrl { get; set; } = string.Empty;

        /// <summary>Chat/completion model name (e.g. llama3.2, qwen2.5, mistral).</summary>
        public string Model { get; set; } = "llama3.2";

        /// <summary>Embedding model name (e.g. nomic-embed-text, mxbai-embed-large).</summary>
        public string EmbeddingModel { get; set; } = "nomic-embed-text";

        /// <summary>Maximum output tokens.</summary>
        public int MaxTokens { get; set; } = 1024;

        /// <summary>Sampling temperature.</summary>
        public double Temperature { get; set; } = 0.3;

        /// <summary>Request timeout in seconds.</summary>
        public int TimeoutSeconds { get; set; } = 60;
    }

    /// <summary>
    /// Built-in local fallback provider settings (zero API keys, zero external dependencies).
    /// </summary>
    public sealed class LocalAiOptions
    {
        public const string SectionName = "AI:Local";

        /// <summary>Whether the built-in local fallback provider is enabled.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Vector dimensionality for deterministic local embeddings.</summary>
        public int EmbeddingDimensions { get; set; } = 1536;
    }

    // ─────────────────────────────────────────────
    // Teams options
    // ─────────────────────────────────────────────

    /// <summary>
    /// Microsoft Teams Incoming Webhook settings. Bound from "Teams" section.
    /// </summary>
    public sealed class TeamsOptions
    {
        public const string SectionName = "Teams";

        /// <summary>
        /// Full webhook URL from the Teams Incoming Webhook connector.
        /// Example: https://outlook.office.com/webhook/...
        /// </summary>
        public string WebhookUrl { get; set; } = string.Empty;

        /// <summary>Whether Teams notifications are enabled.</summary>
        public bool Enabled { get; set; } = true;
    }

    public sealed class ChunkingOptions
    {
        public bool Enabled { get; set; } = true;
        public int MaxTokens { get; set; } = 512;
        public int OverlapTokens { get; set; } = 64;
    }
}
