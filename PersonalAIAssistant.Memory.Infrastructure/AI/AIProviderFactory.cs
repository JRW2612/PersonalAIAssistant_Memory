using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;

namespace PersonalAIAssistant.Memory.Infrastructure.AI
{
    /// <summary>
    /// Default IAIProviderFactory implementation.
    /// Resolves providers from the DI container by matching ProviderName.
    /// Supports "auto" selection (Gemini → OpenAI → Ollama → Anthropic → built-in local fallback),
    /// explicit per-request overrides, and automatic fallback to "local" when the default remote
    /// provider has no usable API key or endpoint configured.
    /// </summary>
    public sealed class AIProviderFactory : IAIProviderFactory
    {
        private static readonly string[] AutoPriority = ["gemini", "openai", "ollama", "anthropic"];

        private readonly IEnumerable<IAIProvider> _providers;
        private readonly AiProviderOptions _opts;
        private readonly AiGovernanceOptions? _governanceOpts;
        private readonly IUserContext? _userContext;
        private readonly ILogger<AIProviderFactory>? _logger;

        public AIProviderFactory(
            IEnumerable<IAIProvider> providers,
            IOptions<AiProviderOptions> opts,
            IOptions<AiGovernanceOptions>? governanceOpts = null,
            IUserContext? userContext = null,
            ILogger<AIProviderFactory>? logger = null)
        {
            _providers = providers;
            _opts = opts.Value;
            _governanceOpts = governanceOpts?.Value;
            _userContext = userContext;
            _logger = logger;
        }

        /// <inheritdoc />
        public IAIProvider GetProvider(string? providerName = null)
        {
            var isExplicitRequest = !string.IsNullOrWhiteSpace(providerName);
            var name = (isExplicitRequest ? providerName! : (_opts.Default ?? string.Empty)).Trim().ToLowerInvariant();

            if (string.IsNullOrEmpty(name) || name == "auto")
            {
                return ResolveAutoProvider();
            }

            var provider = FindProvider(name);

            if (provider is null)
            {
                throw new InvalidOperationException(
                    $"No IAIProvider registered with ProviderName '{name}'. " +
                    $"Available: {string.Join(", ", _providers.Select(p => p.ProviderName))}");
            }

            if (!isExplicitRequest && _opts.FallbackToLocal && name != "local" && !IsConfigured(name))
            {
                var local = FindProvider("local");
                if (local is not null && IsAllowedByGovernance("local"))
                {
                    _logger?.LogInformation(
                        "[AIProviderFactory] Default provider '{Provider}' has no usable credentials/endpoint; falling back to built-in 'local' provider.",
                        name);
                    return local;
                }
            }

            return provider;
        }

        private IAIProvider ResolveAutoProvider()
        {
            foreach (var candidate in AutoPriority)
            {
                if (!IsAllowedByGovernance(candidate)) continue;
                if (!IsConfigured(candidate)) continue;

                var match = FindProvider(candidate);
                if (match is not null)
                {
                    return match;
                }
            }

            if (_opts.Local.Enabled && IsAllowedByGovernance("local"))
            {
                var local = FindProvider("local");
                if (local is not null)
                {
                    return local;
                }
            }

            throw new InvalidOperationException(
                "No configured or allowed IAIProvider is available. " +
                $"Registered: {string.Join(", ", _providers.Select(p => p.ProviderName))}");
        }

        private IAIProvider? FindProvider(string name) =>
            _providers.FirstOrDefault(p => p.ProviderName.Equals(name, StringComparison.OrdinalIgnoreCase));

        private bool IsAllowedByGovernance(string providerName) =>
            _governanceOpts is null
            || _governanceOpts.AllowedProviders.Count == 0
            || _governanceOpts.AllowedProviders.Contains(providerName, StringComparer.OrdinalIgnoreCase);

        private bool IsConfigured(string providerName) => providerName switch
        {
            "gemini" => AiProviderOptions.IsUsableApiKey(_userContext?.GetApiKey("gemini"))
                        || AiProviderOptions.IsUsableApiKey(_opts.Gemini.ApiKey),
            "openai" => AiProviderOptions.IsUsableApiKey(_userContext?.GetApiKey("openai"))
                        || AiProviderOptions.IsUsableApiKey(_opts.OpenAi.ApiKey),
            "anthropic" => AiProviderOptions.IsUsableApiKey(_userContext?.GetApiKey("anthropic"))
                           || AiProviderOptions.IsUsableApiKey(_opts.Anthropic.ApiKey),
            "ollama" => !string.IsNullOrWhiteSpace(_opts.Ollama.BaseUrl),
            "local" => _opts.Local.Enabled,
            _ => true
        };
    }
}
