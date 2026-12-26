// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace EricksonLopez.Auditing.AzureKeyVault;

/// <summary>
/// Provides asynchronous per-subject cryptographic key management and GDPR Art. 17 crypto-shredding backed by Azure Key Vault.
/// </summary>
public sealed class AzureKeyVaultCryptoKeyProvider : IAuditCryptoKeyProvider, IDisposable
{
    private static readonly TimeSpan _defaultCacheDuration = TimeSpan.FromMinutes(1);

    private readonly SecretClient _secretClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheDuration;
    private readonly ConcurrentDictionary<string, CachedKeyEntry> _keyCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _shreddedSubjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GateEntry> _subjectGates = new(StringComparer.Ordinal);
    private readonly Lock _gateSync = new();
    private int _disposed;

    private sealed class CachedKeyEntry
    {
        public readonly byte[] KeyBytes;
        public readonly DateTimeOffset ExpiresAtUtc;

        public CachedKeyEntry(byte[] keyBytes, DateTimeOffset expiresAtUtc)
        {
            KeyBytes = keyBytes;
            ExpiresAtUtc = expiresAtUtc;
        }
    }

    private sealed class GateEntry : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount = 1;

        public void Dispose()
        {
            Semaphore.Dispose();
        }
    }

    private sealed class GateReleaser : IDisposable
    {
        private readonly AzureKeyVaultCryptoKeyProvider _owner;
        private readonly string _subjectId;
        private readonly GateEntry _entry;
        private int _released;

        public GateReleaser(AzureKeyVaultCryptoKeyProvider owner, string subjectId, GateEntry entry)
        {
            _owner = owner;
            _subjectId = subjectId;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.ReleaseGateEntry(_subjectId, _entry, releaseSemaphore: true);
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureKeyVaultCryptoKeyProvider"/> class using <see cref="DefaultAzureCredential"/>.
    /// </summary>
    /// <param name="keyVaultUri">The URI to the Azure Key Vault.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyVaultUri"/> is <see langword="null"/>.</exception>
    public AzureKeyVaultCryptoKeyProvider(Uri keyVaultUri)
        : this(new SecretClient(keyVaultUri ?? throw new ArgumentNullException(nameof(keyVaultUri)), new DefaultAzureCredential()), TimeProvider.System, _defaultCacheDuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureKeyVaultCryptoKeyProvider"/> class with a custom <see cref="SecretClient"/>.
    /// </summary>
    /// <param name="secretClient">The Azure Key Vault secret client.</param>
    /// <exception cref="ArgumentNullException"><paramref name="secretClient"/> is <see langword="null"/>.</exception>
    public AzureKeyVaultCryptoKeyProvider(SecretClient secretClient)
        : this(secretClient, TimeProvider.System, _defaultCacheDuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureKeyVaultCryptoKeyProvider"/> class with a custom <see cref="SecretClient"/>,
    /// deterministic <see cref="TimeProvider"/>, and key cache TTL.
    /// </summary>
    /// <param name="secretClient">The Azure Key Vault secret client.</param>
    /// <param name="timeProvider">The time provider controlling cache expiration.</param>
    /// <param name="cacheDuration">The duration to cache DEKs locally before re-validating against Key Vault (use <see cref="TimeSpan.Zero"/> to disable local caching; defaults to 1 minute when <see langword="null"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="secretClient"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cacheDuration"/> is less than <see cref="TimeSpan.Zero"/>.</exception>
    public AzureKeyVaultCryptoKeyProvider(SecretClient secretClient, TimeProvider? timeProvider = null, TimeSpan? cacheDuration = null)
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
    /// Retrieves or creates the 256-bit encryption key scoped to the specified <paramref name="tenantId"/> and <paramref name="subjectId"/>.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The data subject identifier within the tenant.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains a 32-byte AES-256 encryption key.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is invalid or <paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
    /// <exception cref="AuditKeyShreddedException">The encryption key for the scoped subject has been permanently shredded.</exception>
    public ValueTask<byte[]> GetEncryptionKeyAsync(TenantId tenantId, string subjectId, CancellationToken cancellationToken = default)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId cannot be default or whitespace.", nameof(tenantId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return GetEncryptionKeyAsync(FormatScopedSubjectId(tenantId.Value, subjectId), cancellationToken);
    }

    /// <summary>
    /// Permanently shreds the encryption key scoped to the specified <paramref name="tenantId"/> and <paramref name="subjectId"/>.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The data subject identifier within the tenant.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) key-shredding operation.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is invalid or <paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
    public ValueTask ShredKeyAsync(TenantId tenantId, string subjectId, CancellationToken cancellationToken = default)
    {
        if (!tenantId.IsValid)
        {
            throw new ArgumentException("TenantId cannot be default or whitespace.", nameof(tenantId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return ShredKeyAsync(FormatScopedSubjectId(tenantId.Value, subjectId), cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
    /// <exception cref="AuditKeyShreddedException">The encryption key for <paramref name="subjectId"/> has been permanently shredded.</exception>
    public async ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_shreddedSubjects.ContainsKey(subjectId))
        {
            throw new AuditKeyShreddedException(subjectId);
        }

        var now = _timeProvider.GetUtcNow();
        if (_cacheDuration > TimeSpan.Zero &&
            _keyCache.TryGetValue(subjectId, out var cached) &&
            now < cached.ExpiresAtUtc)
        {
            return (byte[])cached.KeyBytes.Clone();
        }

        using (await AcquireSubjectGateAsync(subjectId, cancellationToken).ConfigureAwait(false))
        {
            if (_shreddedSubjects.ContainsKey(subjectId))
            {
                throw new AuditKeyShreddedException(subjectId);
            }

            now = _timeProvider.GetUtcNow();
            if (_cacheDuration > TimeSpan.Zero &&
                _keyCache.TryGetValue(subjectId, out cached) &&
                now < cached.ExpiresAtUtc)
            {
                return (byte[])cached.KeyBytes.Clone();
            }

            var secretName = BuildSecretName(subjectId);
            try
            {
                var response = await _secretClient.GetSecretAsync(secretName, version: null, cancellationToken).ConfigureAwait(false);
                if (IsMarkedShredded(response.Value))
                {
                    MarkLocalShredded(subjectId);
                    throw new AuditKeyShreddedException(subjectId);
                }

                var keyBytes = Convert.FromBase64String(response.Value.Value);
                CacheKey(subjectId, keyBytes, now);
                return (byte[])keyBytes.Clone();
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Verify secret is not currently soft-deleted (shredded on another node)
                if (await IsDeletedInVaultAsync(secretName, cancellationToken).ConfigureAwait(false))
                {
                    MarkLocalShredded(subjectId);
                    throw new AuditKeyShreddedException(subjectId);
                }

                var newKey = RandomNumberGenerator.GetBytes(32);
                var base64Key = Convert.ToBase64String(newKey);
                await _secretClient.SetSecretAsync(secretName, base64Key, cancellationToken).ConfigureAwait(false);

                // Re-read canonical active/earliest version to resolve potential multi-node 404 creation race
                var canonicalKey = await ResolveCanonicalCreatedKeyAsync(secretName, newKey, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(canonicalKey, newKey))
                {
                    CryptographicOperations.ZeroMemory(newKey);
                }

                CacheKey(subjectId, canonicalKey, now);
                return (byte[])canonicalKey.Clone();
            }
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
    public async ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using (await AcquireSubjectGateAsync(subjectId, cancellationToken).ConfigureAwait(false))
        {
            MarkLocalShredded(subjectId);

            var secretName = BuildSecretName(subjectId);
            try
            {
                var deleteOp = await _secretClient.StartDeleteSecretAsync(secretName, cancellationToken).ConfigureAwait(false);
                if (deleteOp is not null)
                {
                    await deleteOp.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await _secretClient.PurgeDeletedSecretAsync(secretName, cancellationToken).ConfigureAwait(false);
                    }
                    catch (RequestFailedException ex) when (ex.Status is 403 or 404 or 409)
                    {
                        // Vault purge protection or missing purge permission: soft-delete remains active and detectable via GetDeletedSecretAsync
                    }
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Already deleted or never existed
            }
        }
    }

    internal static string BuildSecretName(string subjectId)
    {
        var utf8 = Encoding.UTF8.GetBytes(subjectId);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8, hash);
        var hex = Convert.ToHexStringLower(hash);
        return string.Concat("audit-crypto-", hex);
    }

    private static string FormatScopedSubjectId(string tenantId, string subjectId)
    {
        var normalizedTenant = tenantId ?? string.Empty;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"t:{normalizedTenant.Length}:{normalizedTenant}|s:{subjectId.Length}:{subjectId}");
    }

    private void CacheKey(string subjectId, byte[] keyBytes, DateTimeOffset now)
    {
        if (_cacheDuration <= TimeSpan.Zero || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_keyCache.TryRemove(subjectId, out var old))
        {
            CryptographicOperations.ZeroMemory(old.KeyBytes);
        }

        _keyCache[subjectId] = new CachedKeyEntry((byte[])keyBytes.Clone(), now.Add(_cacheDuration));
    }

    private void MarkLocalShredded(string subjectId)
    {
        _shreddedSubjects[subjectId] = 1;
        if (_keyCache.TryRemove(subjectId, out var cached))
        {
            CryptographicOperations.ZeroMemory(cached.KeyBytes);
        }
    }

    private static bool IsMarkedShredded(KeyVaultSecret secret)
    {
        if (secret.Properties?.Tags is { } tags &&
            tags.TryGetValue("audit-shredded", out var flag) &&
            string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private async ValueTask<bool> IsDeletedInVaultAsync(string secretName, CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await _secretClient.GetDeletedSecretAsync(secretName, cancellationToken).ConfigureAwait(false);
            return deleted is not null && deleted.Value is not null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    private async ValueTask<byte[]> ResolveCanonicalCreatedKeyAsync(string secretName, byte[] fallbackNewKey, CancellationToken cancellationToken)
    {
        try
        {
            string? oldestVersion = null;
            DateTimeOffset? oldestCreatedOn = null;
            var versions = _secretClient.GetPropertiesOfSecretVersionsAsync(secretName, cancellationToken);
            if (versions is null)
            {
                return fallbackNewKey;
            }

            await foreach (var prop in versions.ConfigureAwait(false))
            {
                if (prop.Enabled == false)
                {
                    continue;
                }

                if (oldestCreatedOn is null || (prop.CreatedOn.HasValue && prop.CreatedOn.Value < oldestCreatedOn.Value))
                {
                    oldestCreatedOn = prop.CreatedOn;
                    oldestVersion = prop.Version;
                }
            }

            if (!string.IsNullOrEmpty(oldestVersion))
            {
                var canonical = await _secretClient.GetSecretAsync(secretName, oldestVersion, cancellationToken).ConfigureAwait(false);
                if (canonical?.Value?.Value is not null)
                {
                    return Convert.FromBase64String(canonical.Value.Value);
                }
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Ignore if version enumeration returns 404
        }

        return fallbackNewKey;
    }

    private async ValueTask<GateReleaser> AcquireSubjectGateAsync(string subjectId, CancellationToken cancellationToken)
    {
        GateEntry entry;
        lock (_gateSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_subjectGates.TryGetValue(subjectId, out var existing))
            {
                existing.RefCount++;
                entry = existing;
            }
            else
            {
                entry = new GateEntry();
                _subjectGates[subjectId] = entry;
            }
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new GateReleaser(this, subjectId, entry);
        }
        catch
        {
            ReleaseGateEntry(subjectId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseGateEntry(string subjectId, GateEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        bool shouldDisposeEntry = false;
        lock (_gateSync)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                if (_subjectGates.TryGetValue(subjectId, out var current) && ReferenceEquals(current, entry))
                {
                    _subjectGates.Remove(subjectId);
                }

                shouldDisposeEntry = true;
            }
        }

        if (shouldDisposeEntry)
        {
            entry.Dispose();
        }
    }

    /// <summary>
    /// Zeroizes all cached key material and clears internal caches managed by this provider.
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

        foreach (var kvp in _keyCache)
        {
            CryptographicOperations.ZeroMemory(kvp.Value.KeyBytes);
        }
        _keyCache.Clear();

        lock (_gateSync)
        {
            _subjectGates.Clear();
        }
    }
}
