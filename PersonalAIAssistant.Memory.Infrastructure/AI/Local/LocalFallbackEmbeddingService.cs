using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PersonalAIAssistant.Memory.Core.DTOs;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Models;

namespace PersonalAIAssistant.Memory.Infrastructure.AI.Local
{
    /// <summary>
    /// Built-in deterministic local embedding service requiring zero API keys and zero network access.
    /// Uses signed feature hashing over normalized tokens and character trigrams so lexically similar
    /// texts produce correlated unit-normalized vectors for local cosine similarity search.
    /// </summary>
    public sealed class LocalFallbackEmbeddingService : IEmbeddingService
    {
        private static readonly Regex TokenPattern = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private readonly int _dimensions;

        public LocalFallbackEmbeddingService(IOptions<AiProviderOptions>? options = null)
        {
            var configured = options?.Value?.Local?.EmbeddingDimensions ?? 1536;
            _dimensions = configured > 0 ? configured : 1536;
        }

        public Task<EmbeddingResult> GenerateEmbeddingAsync(string text, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(GenerateTextEmbedding(text, _dimensions));
        }

        public Task<EmbeddingResult> GenerateVisualEmbeddingAsync(VisualContent visualContent, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(GenerateVisualEmbedding(visualContent, _dimensions));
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
                return GenerateTextEmbedding("empty", _dimensions);
            }

            var textResult = await GenerateEmbeddingAsync(request.Text!, ct);
            var visualResult = await GenerateVisualEmbeddingAsync(request.Visual!, ct);
            var fused = FuseVectors(textResult.Vector, visualResult.Vector, (float)request.TextWeight, (float)request.VisualWeight);

            return new EmbeddingResult(
                EmbeddingId: Guid.NewGuid().ToString(),
                Vector: fused,
                Provider: "LocalFallback-Multimodal",
                Model: $"local-hash-{_dimensions}+local-visual-{_dimensions}");
        }

        public static EmbeddingResult GenerateTextEmbedding(string? text, int dimensions)
        {
            var vector = new float[dimensions > 0 ? dimensions : 1536];
            var normalized = string.IsNullOrWhiteSpace(text) ? "empty" : text.ToLowerInvariant();
            var tokens = TokenPattern.Matches(normalized).Select(m => m.Value).ToList();

            if (tokens.Count == 0)
            {
                AddFeature(vector, normalized, 1.0f);
            }
            else
            {
                foreach (var token in tokens)
                {
                    AddFeature(vector, $"tok:{token}", 1.5f);
                    if (token.Length >= 3)
                    {
                        for (var i = 0; i <= token.Length - 3; i++)
                        {
                            AddFeature(vector, $"tri:{token.Substring(i, 3)}", 0.35f);
                        }
                    }
                }

                for (var i = 0; i < tokens.Count - 1; i++)
                {
                    AddFeature(vector, $"bi:{tokens[i]}_{tokens[i + 1]}", 0.75f);
                }
            }

            NormalizeInPlace(vector);

            return new EmbeddingResult(
                EmbeddingId: Guid.NewGuid().ToString(),
                Vector: vector,
                Provider: "LocalFallback",
                Model: $"local-hash-{vector.Length}");
        }

        public static EmbeddingResult GenerateVisualEmbedding(VisualContent visual, int dimensions)
        {
            var vector = new float[dimensions > 0 ? dimensions : 1536];
            var payload = visual.Data.Length > 0 ? visual.Data : new byte[] { 1, 2, 3 };
            var hash = SHA256.HashData(payload);
            var seed = BitConverter.ToInt32(hash, 0) ^ visual.Modality.GetHashCode();
            if (!string.IsNullOrEmpty(visual.Caption))
            {
                seed ^= visual.Caption.GetHashCode();
            }

            var rand = new Random(seed);
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] = (float)(rand.NextDouble() * 2.0 - 1.0);
            }

            NormalizeInPlace(vector);

            return new EmbeddingResult(
                EmbeddingId: Guid.NewGuid().ToString(),
                Vector: vector,
                Provider: "LocalFallback-Visual",
                Model: $"local-visual-{visual.Modality}");
        }

        public static float[] FuseVectors(IReadOnlyList<float> vecA, IReadOnlyList<float> vecB, float weightA, float weightB)
        {
            var len = Math.Max(vecA.Count, vecB.Count);
            var fused = new float[len];
            for (var i = 0; i < len; i++)
            {
                var valA = i < vecA.Count ? vecA[i] : 0f;
                var valB = i < vecB.Count ? vecB[i] : 0f;
                fused[i] = (weightA * valA) + (weightB * valB);
            }

            NormalizeInPlace(fused);
            return fused;
        }

        private static void AddFeature(float[] vector, string feature, float weight)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(feature));
            var index = (int)(BitConverter.ToUInt32(hash, 0) % (uint)vector.Length);
            var sign = (hash[4] & 1) == 0 ? 1.0f : -1.0f;
            vector[index] += sign * weight;
        }

        private static void NormalizeInPlace(float[] vector)
        {
            var sumSq = 0f;
            for (var i = 0; i < vector.Length; i++)
            {
                sumSq += vector[i] * vector[i];
            }

            if (sumSq > 0f)
            {
                var norm = MathF.Sqrt(sumSq);
                for (var i = 0; i < vector.Length; i++)
                {
                    vector[i] /= norm;
                }
            }
        }
    }
}
