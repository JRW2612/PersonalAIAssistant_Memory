using System.Security.Cryptography;
using System.Text;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;

namespace PersonalAIAssistant.Memory.Infrastructure.Security
{
    /// <summary>
    /// Thread-safe in-memory replay protection cache for consumed SAML 2.0 assertion IDs.
    /// Registered as a singleton so replay protection spans across HTTP requests.
    /// </summary>
    public sealed class InMemorySamlAssertionReplayCache : ISamlAssertionReplayCache
    {
        private const int CleanupThreshold = 1024;
        private const int MaximumEntries = 100_000;
        private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
        private readonly object _sync = new();
        private readonly Dictionary<string, DateTimeOffset> _consumed = new(StringComparer.Ordinal);
        private DateTimeOffset _lastCleanupUtc = DateTimeOffset.MinValue;

        public bool TryConsume(string tenantId, string assertionId, DateTimeOffset expiresAtUtc)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(assertionId))
            {
                return false;
            }

            var utcNow = DateTimeOffset.UtcNow;
            if (expiresAtUtc <= utcNow)
            {
                return false;
            }

            // Hash the tenant-scoped identifier so the cache does not retain raw SAML IDs.
            var keyMaterial = $"{tenantId.Trim().ToUpperInvariant()}:{assertionId.Trim()}";
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));

            lock (_sync)
            {
                if (_consumed.Count >= CleanupThreshold || utcNow - _lastCleanupUtc >= CleanupInterval)
                {
                    PurgeExpiredLocked(utcNow);
                    _lastCleanupUtc = utcNow;
                }

                if (_consumed.TryGetValue(key, out var existingExpiry) && existingExpiry > utcNow)
                {
                    return false;
                }

                // Preserve replay guarantees by failing closed when all bounded slots
                // still represent live assertions. Never evict an unexpired assertion.
                if (_consumed.Count >= MaximumEntries)
                {
                    return false;
                }

                _consumed[key] = expiresAtUtc;
                return true;
            }
        }

        private void PurgeExpiredLocked(DateTimeOffset utcNow)
        {
            var expiredKeys = _consumed
                .Where(kvp => kvp.Value <= utcNow)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expiredKeys)
            {
                _consumed.Remove(key);
            }
        }
    }
}
