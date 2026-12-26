// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides an in-memory implementation of <see cref="IAuditCryptoKeyProvider"/> supporting per-subject AES-256 key generation
/// and irreversible cryptographic key destruction (GDPR Art. 17 Crypto-Shredding).
/// </summary>
public sealed class InMemoryCryptoKeyProvider : IAuditCryptoKeyProvider
{
    private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _shreddedSubjects = new(StringComparer.Ordinal);
    private readonly Lock _syncRoot = new();

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    /// <exception cref="AuditKeyShreddedException">The encryption key for <paramref name="subjectId"/> has been permanently shredded.</exception>
    public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncRoot)
        {
            if (_shreddedSubjects.ContainsKey(subjectId))
            {
                throw new AuditKeyShreddedException(subjectId);
            }

            if (!_keys.TryGetValue(subjectId, out var key))
            {
                key = RandomNumberGenerator.GetBytes(32);
                _keys[subjectId] = key;
            }

            return ValueTask.FromResult((byte[])key.Clone());
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncRoot)
        {
            _shreddedSubjects[subjectId] = 1;
            _keys.TryRemove(subjectId, out var key);
            CryptographicOperations.ZeroMemory(key);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Determines whether the cryptographic key for the specified subject has been permanently shredded.
    /// </summary>
    /// <param name="subjectId">The subject identifier to check.</param>
    /// <returns><see langword="true"/> if the subject's key has been shredded; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    public bool IsKeyShredded(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        return _shreddedSubjects.ContainsKey(subjectId);
    }
}
