using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;

namespace PersonalAIAssistant.Memory.Infrastructure.AI.Local
{
    /// <summary>
    /// Built-in local fallback IAIProvider that operates without any API keys, network access,
    /// or external model daemon. Provides deterministic text consolidation, compression, and
    /// conservative fact extraction for offline and zero-config execution.
    /// </summary>
    public sealed class LocalChatProvider : IAIProvider
    {
        public string ProviderName => "local";

        private const string ModelName = "built-in-heuristic-v1";
        private static readonly Regex SentenceSplitPattern = new(@"(?<=[.!?])\s+|\r?\n+", RegexOptions.Compiled);
        private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

        private static readonly Regex UncertaintyPattern = new(
            @"\b(?:maybe|might|could|possibly|probably|perhaps|uncertain|not sure|i think|i guess|i believe|used to|if i|would like)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex NegationPattern = new(
            @"\b(?:not|never|no longer|don't|doesn't|didn't|isn't|aren't|wasn't|weren't|cannot|can't|won't|wouldn't)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AttributionPattern = new(
            @"\b(?:according to|said|says|claims|claimed|my friend|my coworker|my colleague|someone told me|they told me)\b|[""“”‘’]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly (string Predicate, Regex Pattern)[] ExplicitFactPatterns =
        [
            ("preferred_item", new Regex(@"\bI prefer\s+(?<val>[^.!?\n,;]{2,80})", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("lives_in", new Regex(@"\bI live in\s+(?<val>[^.!?\n,;]{2,80})", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("works_at", new Regex(@"\bI work (?:at|for)\s+(?<val>[^.!?\n,;]{2,80})", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("name", new Regex(@"\bMy name is\s+(?<val>[^.!?\n,;]{2,60})", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
            ("role", new Regex(@"\bI am (?:a|an)\s+(?<val>[^.!?\n,;]{2,60})", RegexOptions.Compiled | RegexOptions.IgnoreCase))
        ];

        private readonly IAiGovernanceValidator _governance;
        private readonly IAiMetricsLogger _metrics;
        private readonly IUserContext _userContext;
        private readonly ILogger<LocalChatProvider> _logger;

        public LocalChatProvider(
            IAiGovernanceValidator governance,
            IAiMetricsLogger metrics,
            IUserContext userContext,
            ILogger<LocalChatProvider> logger)
        {
            _governance = governance;
            _metrics = metrics;
            _userContext = userContext;
            _logger = logger;
        }

        public Task<string> GetResponseAsync(string prompt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _governance.ValidateProvider(ProviderName);

            var start = DateTimeOffset.UtcNow;
            var response = GenerateLocalResponse(prompt);
            var latency = DateTimeOffset.UtcNow - start;

            var promptTokens = EstimateTokens(prompt);
            var completionTokens = EstimateTokens(response);

            _logger.LogDebug("[LocalFallback] Generated deterministic response — prompt chars: {PromptLen}, output chars: {OutputLen}",
                prompt.Length, response.Length);

            _metrics.Record(new AiCallMetrics(
                Provider: ProviderName,
                Model: ModelName,
                Operation: "chat",
                PromptTokens: promptTokens,
                CompletionTokens: completionTokens,
                TotalTokens: promptTokens + completionTokens,
                EstimatedCostUsd: 0.0,
                Latency: latency,
                WasCacheHit: false,
                WasFallback: true,
                UserId: string.IsNullOrWhiteSpace(_userContext.UserId) ? null : _userContext.UserId,
                Timestamp: DateTime.UtcNow));

            return Task.FromResult(response);
        }

        private static string GenerateLocalResponse(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return string.Empty;
            }

            if (TryExtractAfterMarker(prompt, "Message JSON string:", out var jsonPayload))
            {
                return ExtractExplicitFactsJson(jsonPayload);
            }

            if (TryExtractAfterMarker(prompt, "Memory fragments:", out var fragments))
            {
                return SummarizeSentences(fragments, maxSentences: 3, maxChars: 600);
            }

            if (TryExtractAfterMarker(prompt, "Text to compress:", out var toCompress))
            {
                return SummarizeSentences(toCompress, maxSentences: 3, maxChars: 500);
            }

            return SummarizeSentences(prompt, maxSentences: 3, maxChars: 600);
        }

        private static bool TryExtractAfterMarker(string prompt, string marker, out string value)
        {
            var idx = prompt.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                value = string.Empty;
                return false;
            }

            value = prompt[(idx + marker.Length)..].Trim();
            return true;
        }

        private static string ExtractExplicitFactsJson(string jsonPayload)
        {
            string message;
            try
            {
                message = JsonSerializer.Deserialize<string>(jsonPayload) ?? string.Empty;
            }
            catch (JsonException)
            {
                return "[]";
            }

            if (string.IsNullOrWhiteSpace(message) || message.Contains('?'))
            {
                return "[]";
            }

            var facts = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (predicate, pattern) in ExplicitFactPatterns)
            {
                foreach (Match match in pattern.Matches(message))
                {
                    if (facts.Count >= 5) break;

                    var evidence = match.Value.Trim();
                    var val = match.Groups["val"].Value.Trim();
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    if (UncertaintyPattern.IsMatch(evidence) || NegationPattern.IsMatch(evidence) || AttributionPattern.IsMatch(evidence))
                    {
                        continue;
                    }

                    var key = $"{predicate}:{val}";
                    if (!seen.Add(key)) continue;

                    facts.Add(new
                    {
                        subject = "user",
                        predicate,
                        @object = val,
                        evidence,
                        isExplicit = true
                    });
                }
            }

            return JsonSerializer.Serialize(facts);
        }

        private static string SummarizeSentences(string text, int maxSentences, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selected = new List<string>();
            var totalChars = 0;

            foreach (var raw in SentenceSplitPattern.Split(text))
            {
                var cleaned = WhitespacePattern.Replace(raw, " ").Trim().TrimStart('-', '*', '•').Trim();
                if (cleaned.Length < 2) continue;

                var normalizedKey = cleaned.TrimEnd('.', '!', '?');
                if (!seen.Add(normalizedKey)) continue;

                if (selected.Count > 0 && totalChars + cleaned.Length + 1 > maxChars)
                {
                    break;
                }

                selected.Add(cleaned);
                totalChars += cleaned.Length + 1;

                if (selected.Count >= maxSentences)
                {
                    break;
                }
            }

            return selected.Count > 0 ? string.Join(" ", selected) : WhitespacePattern.Replace(text, " ").Trim();
        }

        private static int EstimateTokens(string text) =>
            string.IsNullOrWhiteSpace(text) ? 0 : Math.Max(1, text.Length / 4);
    }
}
