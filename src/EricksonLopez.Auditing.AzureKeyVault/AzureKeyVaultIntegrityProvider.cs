// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace EricksonLopez.Auditing.AzureKeyVault;

/// <summary>
/// Provides cryptographic integrity keys fetched dynamically from Azure Key Vault,
/// supporting case-sensitive tenant isolation, collision-free secret naming, and historical key-version resolution.
/// </summary>
public sealed class AzureKeyVaultIntegrityProvider : IAuditIntegrityProvider, IDisposable
{
    private static readonly TimeSpan _defaultCacheDuration = TimeSpan.FromMinutes(5);

    private readonly SecretClient _secretClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheDuration;
    private readonly ConcurrentDictionary<string, CachedVersionedKey> _currentKeyCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string TenantKey, string Version), byte[]> _versionedKeyCache = new();
    private int _disposed;

    private sealed class CachedVersionedKey
    {
        public readonly byte[] KeyBytes;
        public readonly string? VersionId;
        public readonly DateTimeOffset ExpiresAtUtc;

        public CachedVersionedKey(byte[] keyBytes, string? versionId, DateTimeOffset expiresAtUtc)
        {
            KeyBytes = keyBytes;
            VersionId = versionId;
            ExpiresAtUtc = expiresAtUtc;
        }
    }

    /// <summary>Initializes a new instance of the <see cref="AzureKeyVaultIntegrityProvider"/> class.</summary>
    /// <param name="keyVaultUri">The URI to the Azure Key Vault.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyVaultUri"/> is <see langword="null"/>.</exception>
    public AzureKeyVaultIntegrityProvider(Uri keyVaultUri)
        : this(new SecretClient(keyVaultUri ?? throw new ArgumentNullException(nameof(keyVaultUri)), new DefaultAzureCredential()), TimeProvider.System, _defaultCacheDuration)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AzureKeyVaultIntegrityProvider"/> class with a custom <see cref="SecretClient"/>.</summary>
    /// <param name="secretClient">The secret client.</param>
    /// <exception cref="ArgumentNullException"><paramref name="secretClient"/> is <see langword="null"/>.</exception>
    public AzureKeyVaultIntegrityProvider(SecretClient secretClient)
        : this(secretClient, TimeProvider.System, _defaultCacheDuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureKeyVaultIntegrityProvider"/> class with a custom <see cref="SecretClient"/>,
    /// deterministic <see cref="TimeProvider"/>, and cache TTL for active key rotation detection.
    /// </summary>
    /// <param name="secretClient">The secret client.</param>
    /// <param name="timeProvider">The optional time provider controlling cache expiration.</param>
    /// <param name="cacheDuration">The duration before active keys are refreshed from Key Vault to detect rotations (defaults to 5 minutes when <see langword="null"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="secretClient"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheDuration"/> is less than <see cref="TimeSpan.Zero"/>.</exception>
    public AzureKeyVaultIntegrityProvider(SecretClient secretClient, TimeProvider? timeProvider = null, TimeSpan? cacheDuration = null)
    {
        _secretClient = secretClient ?? throw new ArgumentNullException(nameof(secretClient));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheDuration = cacheDuration ?? _defaultCacheDuration;
        if (_cacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheDuration), "Cache duration cannot be negative.");
        }
    }

    /// <summary>
    /// Asynchronously retrieves and caches the current cryptographic key bytes for the specified tenant from Azure Key Vault without blocking threads.
    /// </summary>
    /// <param name="tenantId">The tenant identifier for which to retrieve the key.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains a read-only memory segment with the cryptographic key bytes.
    /// </returns>
    public async ValueTask<ReadOnlyMemory<byte>> GetCurrentKeyAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        var tenantKey = NormalizeTenantKey(tenantId);
        var now = _timeProvider.GetUtcNow();

        if (_cacheDuration > TimeSpan.Zero &&
            _currentKeyCache.TryGetValue(tenantKey, out var cached) &&
            now < cached.ExpiresAtUtc)
        {
            return cached.KeyBytes;
        }

        var secretName = BuildSecretName(tenantKey);
        var response = await _secretClient.GetSecretAsync(secretName, version: null, cancellationToken).ConfigureAwait(false);
        var keyBytes = Convert.FromBase64String(response.Value.Value);
        var versionId = response.Value.Properties?.Version;

        CacheCurrentKey(tenantKey, keyBytes, versionId, now);
        return keyBytes;
    }

    /// <summary>
    /// Asynchronously retrieves a historical or active key version for the specified tenant from Azure Key Vault.
    /// </summary>
    /// <param name="tenantId">The tenant identifier for which to retrieve the key.</param>
    /// <param name="keyId">The optional Azure Key Vault secret version identifier.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains a read-only memory segment with the cryptographic key bytes.
    /// </returns>
    public async ValueTask<ReadOnlyMemory<byte>> GetKeyAsync(TenantId tenantId, string? keyId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            return await GetCurrentKeyAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }

        var tenantKey = NormalizeTenantKey(tenantId);
        if (_versionedKeyCache.TryGetValue((tenantKey, keyId), out var cached))
        {
            return cached;
        }

        var secretName = BuildSecretName(tenantKey);
        var response = await _secretClient.GetSecretAsync(secretName, version: keyId, cancellationToken).ConfigureAwait(false);
        var keyBytes = Convert.FromBase64String(response.Value.Value);
        _versionedKeyCache.TryAdd((tenantKey, keyId), keyBytes);
        return keyBytes;
    }

    /// <summary>
    /// Preloads the cryptographic key for the specified tenant into the in-memory cache asynchronously.
    /// </summary>
    /// <param name="tenantId">The tenant identifier whose key should be preloaded.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) preload operation.</returns>
    public async ValueTask PreloadKeyAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        _ = await GetCurrentKeyAsync(tenantId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Invalidates cached active keys for the specified tenant so the next lookup retrieves the latest rotated key version.
    /// </summary>
    /// <param name="tenantId">The tenant identifier whose active key cache entry should be invalidated.</param>
    public void InvalidateCache(TenantId tenantId)
    {
        var tenantKey = NormalizeTenantKey(tenantId);
        _currentKeyCache.TryRemove(tenantKey, out _);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Because <see cref="IAuditIntegrityProvider.GetCurrentKey(TenantId)"/> is synchronous, callers in high-concurrency async paths
    /// should invoke <see cref="PreloadKeyAsync"/> or <see cref="GetCurrentKeyAsync"/> beforehand so cache hits return synchronously without blocking.
    /// </remarks>
    public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
    {
        var tenantKey = NormalizeTenantKey(tenantId);
        var now = _timeProvider.GetUtcNow();

        if (_cacheDuration > TimeSpan.Zero &&
            _currentKeyCache.TryGetValue(tenantKey, out var cached) &&
            now < cached.ExpiresAtUtc)
        {
            return cached.KeyBytes;
        }

        var secretName = BuildSecretName(tenantKey);
        var secret = _secretClient.GetSecret(secretName).Value;

        var keyBytes = Convert.FromBase64String(secret.Value);
        var versionId = secret.Properties?.Version;

        CacheCurrentKey(tenantKey, keyBytes, versionId, now);
        return keyBytes;
    }

    /// <inheritdoc/>
    public string? GetCurrentKeyId(TenantId tenantId)
    {
        var tenantKey = NormalizeTenantKey(tenantId);
        var now = _timeProvider.GetUtcNow();

        if (_cacheDuration > TimeSpan.Zero &&
            _currentKeyCache.TryGetValue(tenantKey, out var cached) &&
            now < cached.ExpiresAtUtc)
        {
            return cached.VersionId;
        }

        _ = GetCurrentKey(tenantId);
        return _currentKeyCache.TryGetValue(tenantKey, out cached) ? cached.VersionId : null;
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            return GetCurrentKey(tenantId);
        }

        var tenantKey = NormalizeTenantKey(tenantId);
        if (_versionedKeyCache.TryGetValue((tenantKey, keyId), out var cached))
        {
            return cached;
        }

        var secretName = BuildSecretName(tenantKey);
        var secret = _secretClient.GetSecret(secretName, version: keyId).Value;
        var keyBytes = Convert.FromBase64String(secret.Value);
        _versionedKeyCache.TryAdd((tenantKey, keyId), keyBytes);
        return keyBytes;
    }

    internal static string BuildSecretName(string tenantKey)
    {
        var utf8 = Encoding.UTF8.GetBytes(tenantKey);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8, hash);
        var hex = Convert.ToHexStringLower(hash);
        return string.Concat("audit-key-", hex);
    }

    private void CacheCurrentKey(string tenantKey, byte[] keyBytes, string? versionId, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            _versionedKeyCache.TryAdd((tenantKey, versionId), keyBytes);
        }

        if (_cacheDuration > TimeSpan.Zero)
        {
            _currentKeyCache[tenantKey] = new CachedVersionedKey(keyBytes, versionId, now.Add(_cacheDuration));
        }
    }

    private static string NormalizeTenantKey(TenantId tenantId)
    {
        return string.IsNullOrWhiteSpace(tenantId.Value) ? "default" : tenantId.Value;
    }

    /// <summary>
    /// Zeroizes all cached current and versioned key material and clears internal key caches.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var entry in _currentKeyCache.Values)
        {
            CryptographicOperations.ZeroMemory(entry.KeyBytes);
        }
        _currentKeyCache.Clear();

        foreach (var bytes in _versionedKeyCache.Values)
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        _versionedKeyCache.Clear();
    }
}
