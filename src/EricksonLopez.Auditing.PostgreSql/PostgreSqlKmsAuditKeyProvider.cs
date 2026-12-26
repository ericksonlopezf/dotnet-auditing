// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>
/// Durable PostgreSQL + KMS-envelope per-tenant, per-subject AES-256 Data Encryption Key (DEK) provider supporting
/// concurrency-safe <c>ON CONFLICT DO NOTHING</c> provisioning, HKDF tenant integrity keys, RLS tenant isolation,
/// bounded TTL/cross-instance shred validation, and GDPR / Law 172-13 irreversible crypto-shredding.
/// </summary>
public sealed class PostgreSqlKmsAuditKeyProvider : IAuditCryptoKeyProvider, IAuditIntegrityProvider, IDisposable
{
    private const string _defaultTenantScope = "_default";

    private sealed class CachedDek
    {
        public byte[] Dek { get; }
        public DateTimeOffset ExpiresAt { get; }

        public CachedDek(byte[] dek, DateTimeOffset expiresAt)
        {
            Dek = dek;
            ExpiresAt = expiresAt;
        }
    }

    private sealed class GateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly PostgreSqlKmsAuditKeyOptions _options;
    private readonly IKmsEnvelopeKeyProtector _envelopeProtector;
    private readonly byte[] _integrityMasterKey;
    private readonly TimeProvider _timeProvider;
    private readonly string _selectSql;
    private readonly string _selectShredStatusSql;
    private readonly string _insertSql;
    private readonly string _shredSql;
    private readonly ConcurrentDictionary<string, CachedDek> _dekCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _shreddedSubjects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GateEntry> _subjectGates = new(StringComparer.Ordinal);
    private readonly Lock _gatesLock = new();
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgreSqlKmsAuditKeyProvider"/> class.
    /// </summary>
    /// <param name="options">Key store configuration options.</param>
    /// <param name="envelopeProtector">The KMS or local AES-GCM envelope KEK protector.</param>
    /// <param name="timeProvider">Optional time provider.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="envelopeProtector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="PostgreSqlKmsAuditKeyOptions.IntegrityMasterKey"/> is <see langword="null"/> or fewer than 32 bytes.</exception>
    public PostgreSqlKmsAuditKeyProvider(
        PostgreSqlKmsAuditKeyOptions options,
        IKmsEnvelopeKeyProtector envelopeProtector,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(envelopeProtector);

        if (options.IntegrityMasterKey is null || options.IntegrityMasterKey.Length < 32)
        {
            throw new ArgumentException("IntegrityMasterKey must be at least 32 bytes (256 bits).", nameof(options));
        }

        _options = options;
        _envelopeProtector = envelopeProtector;
        _integrityMasterKey = (byte[])options.IntegrityMasterKey.Clone();
        _timeProvider = timeProvider ?? TimeProvider.System;

        var fqTable = $"{options.Schema}.{options.Table}";
        _selectSql = $"""
            SELECT
                tenant_id AS TenantId,
                subject_id AS SubjectId,
                wrapped_dek AS WrappedDek,
                kms_key_uri AS KmsKeyUri,
                key_version AS KeyVersion,
                is_shredded AS IsShredded,
                created_at AS CreatedAt,
                shredded_at AS ShreddedAt
            FROM {fqTable}
            WHERE tenant_id = @TenantId
              AND subject_id = @SubjectId
            LIMIT 1;
            """;

        _selectShredStatusSql = $"""
            SELECT
                tenant_id AS TenantId,
                subject_id AS SubjectId,
                wrapped_dek AS WrappedDek,
                is_shredded AS IsShredded
            FROM {fqTable}
            WHERE tenant_id = @TenantId
              AND subject_id = @SubjectId
            LIMIT 1;
            """;

        _insertSql = $"""
            INSERT INTO {fqTable} (
                tenant_id,
                subject_id,
                wrapped_dek,
                kms_key_uri,
                key_version,
                is_shredded,
                created_at,
                version
            ) VALUES (
                @TenantId,
                @SubjectId,
                @WrappedDek,
                @KmsKeyUri,
                1,
                FALSE,
                @CreatedAt,
                1
            )
            ON CONFLICT (tenant_id, subject_id) DO NOTHING;
            """;

        _shredSql = $"""
            INSERT INTO {fqTable} (
                tenant_id,
                subject_id,
                wrapped_dek,
                kms_key_uri,
                key_version,
                is_shredded,
                created_at,
                shredded_at,
                shredded_by_user_id,
                shred_reason,
                version
            ) VALUES (
                @TenantId,
                @SubjectId,
                ''::bytea,
                @KmsKeyUri,
                1,
                TRUE,
                @Now,
                @Now,
                @ShreddedByUserId,
                @ShredReason,
                1
            )
            ON CONFLICT (tenant_id, subject_id) DO UPDATE
            SET wrapped_dek = ''::bytea,
                is_shredded = TRUE,
                shredded_at = @Now,
                shredded_by_user_id = COALESCE(@ShreddedByUserId, {fqTable}.shredded_by_user_id),
                shred_reason = COALESCE(@ShredReason, {fqTable}.shred_reason),
                version = {fqTable}.version + 1;
            """;
    }

    /// <summary>
    /// Generates idempotent PostgreSQL DDL for the tenant-isolated, RLS-protected KMS-wrapped subject encryption keys table.
    /// </summary>
    /// <param name="schema">Target PostgreSQL schema name. The default value is <c>audit</c>.</param>
    /// <param name="table">Target PostgreSQL table name. The default value is <c>subject_encryption_keys</c>.</param>
    /// <returns>Parameterized-safe DDL script creating the subject encryption keys table and RLS policy.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> or <paramref name="table"/> is <see langword="null"/>, empty, white space, or not a valid SQL identifier.</exception>
    public static string GenerateEncryptionKeysDdl(string schema = "audit", string table = "subject_encryption_keys")
    {
        var check = new PostgreSqlKmsAuditKeyOptions { Schema = schema, Table = table };
        return $"""
            CREATE SCHEMA IF NOT EXISTS {check.Schema};
            CREATE TABLE IF NOT EXISTS {check.Schema}.{check.Table} (
                tenant_id TEXT NOT NULL,
                subject_id TEXT NOT NULL,
                wrapped_dek BYTEA NULL,
                kms_key_uri TEXT NOT NULL,
                key_version INT NOT NULL DEFAULT 1,
                is_shredded BOOLEAN NOT NULL DEFAULT FALSE,
                created_at TIMESTAMPTZ NOT NULL,
                shredded_at TIMESTAMPTZ NULL,
                shredded_by_user_id UUID NULL,
                shred_reason TEXT NULL,
                version INT NOT NULL DEFAULT 1,
                PRIMARY KEY (tenant_id, subject_id)
            );
            ALTER TABLE {check.Schema}.{check.Table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {check.Schema}.{check.Table} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS audit_subject_keys_tenant_isolation ON {check.Schema}.{check.Table};
            CREATE POLICY audit_subject_keys_tenant_isolation
                ON {check.Schema}.{check.Table}
                FOR ALL
                USING (tenant_id = current_setting('audit.tenant_id', true))
                WITH CHECK (tenant_id = current_setting('audit.tenant_id', true));
            """;
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var scope = string.IsNullOrWhiteSpace(tenantId.Value) ? "system" : tenantId.Value.Trim();
        var info = Encoding.UTF8.GetBytes($"ericksonlopez.audit.hmac.v1:{scope}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, _integrityMasterKey, 32, info: info);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(keyId) || string.Equals(keyId, "v1", StringComparison.Ordinal))
        {
            return GetCurrentKey(tenantId);
        }

        var scope = string.IsNullOrWhiteSpace(tenantId.Value) ? "system" : tenantId.Value.Trim();
        var info = Encoding.UTF8.GetBytes($"ericksonlopez.audit.hmac.{keyId.Trim()}:{scope}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, _integrityMasterKey, 32, info: info);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    /// <exception cref="AuditKeyShreddedException">The encryption key for the resolved subject has been permanently shredded.</exception>
    public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var (tenant, rawSubject) = ParseScopedSubject(subjectId);
        return GetEncryptionKeyCoreAsync(tenant, rawSubject, cancellationToken);
    }

    /// <summary>
    /// Retrieves or generates the 256-bit encryption key associated with a specific tenant and subject.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The subject identifier within the tenant.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains a 32-byte AES-GCM Data Encryption Key.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    /// <exception cref="AuditKeyShreddedException">The encryption key for the scoped subject has been permanently shredded.</exception>
    public ValueTask<byte[]> GetEncryptionKeyAsync(
        TenantId tenantId,
        string subjectId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var normalizedSubject = NormalizeSubject(subjectId);
        return GetEncryptionKeyCoreAsync(normalizedTenant, normalizedSubject, cancellationToken);
    }

    private async ValueTask<byte[]> GetEncryptionKeyCoreAsync(
        string tenantId,
        string subjectId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var compositeKey = BuildCompositeKey(tenantId, subjectId);
        if (_shreddedSubjects.ContainsKey(compositeKey))
        {
            throw new AuditKeyShreddedException(compositeKey);
        }

        var now = _timeProvider.GetUtcNow();
        if (_options.DekCacheTtl > TimeSpan.Zero &&
            _dekCache.TryGetValue(compositeKey, out var cached) &&
            now < cached.ExpiresAt)
        {
            if (!HasDatabaseBacking || !_options.VerifyShredOnCacheHit)
            {
                return (byte[])cached.Dek.Clone();
            }

            if (!await IsShreddedInDbAsync(tenantId, subjectId, compositeKey, cancellationToken).ConfigureAwait(false))
            {
                return (byte[])cached.Dek.Clone();
            }
        }

        var gate = AcquireGate(compositeKey);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_shreddedSubjects.ContainsKey(compositeKey))
                {
                    throw new AuditKeyShreddedException(compositeKey);
                }

                now = _timeProvider.GetUtcNow();
                if (_options.DekCacheTtl > TimeSpan.Zero &&
                    _dekCache.TryGetValue(compositeKey, out var rechecked) &&
                    now < rechecked.ExpiresAt)
                {
                    if (!HasDatabaseBacking || !_options.VerifyShredOnCacheHit)
                    {
                        return (byte[])rechecked.Dek.Clone();
                    }

                    if (!await IsShreddedInDbAsync(tenantId, subjectId, compositeKey, cancellationToken).ConfigureAwait(false))
                    {
                        return (byte[])rechecked.Dek.Clone();
                    }
                }

                var aad = BuildSubjectAad(tenantId, subjectId);
                byte[] dek;
                if (HasDatabaseBacking)
                {
                    dek = await LoadOrProvisionPersistentDekAsync(tenantId, subjectId, compositeKey, aad, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    dek = RandomNumberGenerator.GetBytes(32);
                    _ = await _envelopeProtector.WrapKeyAsync(dek, aad, cancellationToken).ConfigureAwait(false);
                }

                if (_options.DekCacheTtl > TimeSpan.Zero)
                {
                    var expiresAt = _timeProvider.GetUtcNow().Add(_options.DekCacheTtl);
                    CacheDek(compositeKey, dek, expiresAt);
                    return (byte[])dek.Clone();
                }

                return dek;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseGate(compositeKey, gate);
        }
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        var (tenant, rawSubject) = ParseScopedSubject(subjectId);
        return ShredSubjectKeyCoreAsync(tenant, rawSubject, shreddedByUserId: null, reason: "GDPR / Right to Erasure", cancellationToken);
    }

    /// <summary>
    /// Permanently destroys the encryption key associated with a specific tenant and subject.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The subject identifier whose key must be destroyed.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) key-shredding operation.</returns>
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ValueTask ShredKeyAsync(
        TenantId tenantId,
        string subjectId,
        CancellationToken cancellationToken = default) =>
        ShredSubjectKeyCoreAsync(NormalizeTenant(tenantId), NormalizeSubject(subjectId), shreddedByUserId: null, reason: "GDPR / Right to Erasure", cancellationToken);

    /// <summary>
    /// Irreversibly destroys the subject's DEK in memory (<c>ZeroMemory</c>) and physically erases it in PostgreSQL.
    /// </summary>
    /// <param name="subjectId">The subject identifier (or scoped subject identifier) whose PII key must be destroyed.</param>
    /// <param name="shreddedByUserId">Optional actor user ID executing the erasure.</param>
    /// <param name="reason">Audit reason recorded on the tombstone.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) key-erasure operation.</returns>
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ValueTask ShredSubjectKeyAsync(
        string subjectId,
        Guid? shreddedByUserId = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            return ValueTask.CompletedTask;
        }

        var (tenant, rawSubject) = ParseScopedSubject(subjectId);
        return ShredSubjectKeyCoreAsync(tenant, rawSubject, shreddedByUserId, reason, ct);
    }

    /// <summary>
    /// Irreversibly destroys the tenant-scoped subject's DEK in memory (<c>ZeroMemory</c>) and physically erases it in PostgreSQL.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The subject identifier whose PII key must be destroyed.</param>
    /// <param name="shreddedByUserId">Optional actor user ID executing the erasure.</param>
    /// <param name="reason">Audit reason recorded on the tombstone.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) key-erasure operation.</returns>
    /// <exception cref="ObjectDisposedException">The key provider has been disposed.</exception>
    public ValueTask ShredSubjectKeyAsync(
        TenantId tenantId,
        string subjectId,
        Guid? shreddedByUserId = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            return ValueTask.CompletedTask;
        }

        return ShredSubjectKeyCoreAsync(NormalizeTenant(tenantId), NormalizeSubject(subjectId), shreddedByUserId, reason, ct);
    }

    private async ValueTask ShredSubjectKeyCoreAsync(
        string tenantId,
        string subjectId,
        Guid? shreddedByUserId,
        string? reason,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var compositeKey = BuildCompositeKey(tenantId, subjectId);
        var gate = AcquireGate(compositeKey);
        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _shreddedSubjects[compositeKey] = 1;
                EvictCachedDek(compositeKey);

                if (HasDatabaseBacking)
                {
                    var now = _timeProvider.GetUtcNow();
                    await using var conn = CreateDbConnection();
                    await conn.OpenAsync(ct).ConfigureAwait(false);
                    await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
                    await ApplyRlsGucsAsync(conn, tx, tenantId, ct).ConfigureAwait(false);

                    await conn.ExecuteAsync(new CommandDefinition(
                        _shredSql,
                        new
                        {
                            TenantId = tenantId,
                            SubjectId = subjectId,
                            KmsKeyUri = _options.KmsKeyUri,
                            Now = now,
                            ShreddedByUserId = shreddedByUserId,
                            ShredReason = string.IsNullOrWhiteSpace(reason) ? "GDPR / Right to Erasure" : reason
                        },
                        tx,
                        cancellationToken: ct)).ConfigureAwait(false);

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseGate(compositeKey, gate);
        }
    }

    /// <summary>
    /// Releases internal synchronization gates and zeroizes cached DEKs and the in-memory integrity master key.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        lock (_gatesLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var (_, gate) in _subjectGates)
            {
                if (gate.RefCount == 0)
                {
                    gate.Semaphore.Dispose();
                }
            }

            _subjectGates.Clear();
        }

        foreach (var (_, cached) in _dekCache)
        {
            CryptographicOperations.ZeroMemory(cached.Dek);
        }

        _dekCache.Clear();
        CryptographicOperations.ZeroMemory(_integrityMasterKey);
    }

    private async Task<bool> IsShreddedInDbAsync(
        string tenantId,
        string subjectId,
        string compositeKey,
        CancellationToken ct)
    {
        await using var conn = CreateDbConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await ApplyRlsGucsAsync(conn, tx, tenantId, ct).ConfigureAwait(false);

        var row = await conn.QuerySingleOrDefaultAsync<SubjectEncryptionKeyRow>(
            new CommandDefinition(_selectShredStatusSql, new { TenantId = tenantId, SubjectId = subjectId }, tx, cancellationToken: ct)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (row is null || row.IsShredded || row.WrappedDek is null || row.WrappedDek.Length == 0)
        {
            _shreddedSubjects[compositeKey] = 1;
            EvictCachedDek(compositeKey);
            throw new AuditKeyShreddedException(compositeKey);
        }

        return false;
    }

    private async Task<byte[]> LoadOrProvisionPersistentDekAsync(
        string tenantId,
        string subjectId,
        string compositeKey,
        byte[] aad,
        CancellationToken ct)
    {
        await using var conn = CreateDbConnection();
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await ApplyRlsGucsAsync(conn, tx, tenantId, ct).ConfigureAwait(false);

        var existing = await conn.QuerySingleOrDefaultAsync<SubjectEncryptionKeyRow>(
            new CommandDefinition(_selectSql, new { TenantId = tenantId, SubjectId = subjectId }, tx, cancellationToken: ct)).ConfigureAwait(false);

        if (existing is not null)
        {
            if (existing.IsShredded || existing.WrappedDek is null || existing.WrappedDek.Length == 0)
            {
                _shreddedSubjects[compositeKey] = 1;
                EvictCachedDek(compositeKey);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                throw new AuditKeyShreddedException(compositeKey);
            }

            var unwrappedExisting = await _envelopeProtector.UnwrapKeyAsync(existing.WrappedDek, aad, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return unwrappedExisting;
        }

        var generatedDek = RandomNumberGenerator.GetBytes(32);
        byte[] wrapped;
        try
        {
            wrapped = await _envelopeProtector.WrapKeyAsync(generatedDek, aad, ct).ConfigureAwait(false);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(generatedDek);
            throw;
        }

        await conn.ExecuteAsync(new CommandDefinition(
            _insertSql,
            new
            {
                TenantId = tenantId,
                SubjectId = subjectId,
                WrappedDek = wrapped,
                KmsKeyUri = _options.KmsKeyUri,
                CreatedAt = _timeProvider.GetUtcNow()
            },
            tx,
            cancellationToken: ct)).ConfigureAwait(false);

        var persisted = await conn.QuerySingleAsync<SubjectEncryptionKeyRow>(
            new CommandDefinition(_selectSql, new { TenantId = tenantId, SubjectId = subjectId }, tx, cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(generatedDek);

        if (persisted.IsShredded || persisted.WrappedDek is null || persisted.WrappedDek.Length == 0)
        {
            _shreddedSubjects[compositeKey] = 1;
            EvictCachedDek(compositeKey);
            throw new AuditKeyShreddedException(compositeKey);
        }

        return await _envelopeProtector.UnwrapKeyAsync(persisted.WrappedDek, aad, ct).ConfigureAwait(false);
    }

    private async Task ApplyRlsGucsAsync(
        DbConnection conn,
        DbTransaction tx,
        string tenantId,
        CancellationToken ct)
    {
        if (_options.ApplyControlPlaneRlsGucs)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                SELECT
                    set_config('audit.tenant_id', @TenantId, true),
                    set_config('audit.execution_plane', 'CONTROL', true);
                """,
                new { TenantId = tenantId },
                transaction: tx,
                cancellationToken: ct)).ConfigureAwait(false);
            return;
        }

        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('audit.tenant_id', @TenantId, true);",
            new { TenantId = tenantId },
            transaction: tx,
            cancellationToken: ct)).ConfigureAwait(false);
    }

    private bool HasDatabaseBacking =>
        _options.DbConnectionFactory is not null || !string.IsNullOrWhiteSpace(_options.ConnectionString);

    private DbConnection CreateDbConnection() =>
        _options.DbConnectionFactory?.Invoke() ?? new NpgsqlConnection(_options.ConnectionString!);

    internal int ActiveGateCount
    {
        get
        {
            lock (_gatesLock)
            {
                return _subjectGates.Count;
            }
        }
    }

    private GateEntry AcquireGate(string compositeKey)
    {
        lock (_gatesLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_subjectGates.TryGetValue(compositeKey, out var entry))
            {
                entry = new GateEntry();
                _subjectGates[compositeKey] = entry;
            }
            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseGate(string compositeKey, GateEntry entry)
    {
        lock (_gatesLock)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                if (_subjectGates.TryGetValue(compositeKey, out var current) &&
                    ReferenceEquals(current, entry))
                {
                    _subjectGates.TryRemove(compositeKey, out _);
                }

                entry.Semaphore.Dispose();
            }
        }
    }

    private void CacheDek(string compositeKey, byte[] dek, DateTimeOffset expiresAt)
    {
        if (_disposed)
        {
            return;
        }

        var copy = (byte[])dek.Clone();
        _dekCache.AddOrUpdate(
            compositeKey,
            _ => new CachedDek(copy, expiresAt),
            (_, old) =>
            {
                CryptographicOperations.ZeroMemory(old.Dek);
                return new CachedDek(copy, expiresAt);
            });
    }

    private void EvictCachedDek(string compositeKey)
    {
        if (_dekCache.TryRemove(compositeKey, out var evicted))
        {
            CryptographicOperations.ZeroMemory(evicted.Dek);
        }
    }

    private static string NormalizeTenant(TenantId tenantId) =>
        string.IsNullOrWhiteSpace(tenantId.Value) ? _defaultTenantScope : tenantId.Value.Trim();

    private static string NormalizeSubject(string subjectId) =>
        string.IsNullOrWhiteSpace(subjectId) ? "default" : subjectId.Trim();

    private static (string TenantId, string SubjectId) ParseScopedSubject(string subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId))
        {
            return (_defaultTenantScope, "default");
        }

        var trimmed = subjectId.Trim();
        // Match AesGcmAuditFieldEncryptor.FormatScopedSubjectId: "t:{len}:{tenant}|s:{len}:{subject}"
        if (trimmed.StartsWith("t:", StringComparison.Ordinal))
        {
            int secondColon = trimmed.IndexOf(':', 2);
            if (secondColon > 2 &&
                int.TryParse(trimmed.AsSpan(2, secondColon - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int tenantLen) &&
                tenantLen >= 0)
            {
                int sepIndex = secondColon + 1 + tenantLen;
                if (sepIndex + 3 <= trimmed.Length &&
                    string.CompareOrdinal(trimmed, sepIndex, "|s:", 0, 3) == 0)
                {
                    int subColon = trimmed.IndexOf(':', sepIndex + 3);
                    if (subColon > sepIndex + 3 &&
                        int.TryParse(trimmed.AsSpan(sepIndex + 3, subColon - (sepIndex + 3)), NumberStyles.None, CultureInfo.InvariantCulture, out int subjectLen) &&
                        subjectLen >= 0 &&
                        subColon + 1 + subjectLen == trimmed.Length)
                    {
                        var tenant = trimmed.Substring(secondColon + 1, tenantLen);
                        var subject = trimmed.Substring(subColon + 1, subjectLen);
                        return (string.IsNullOrWhiteSpace(tenant) ? _defaultTenantScope : tenant, NormalizeSubject(subject));
                    }
                }
            }
        }

        return (_defaultTenantScope, trimmed);
    }

    private static string BuildCompositeKey(string tenantId, string subjectId) =>
        string.Create(CultureInfo.InvariantCulture, $"t:{tenantId.Length}:{tenantId}|s:{subjectId.Length}:{subjectId}");

    private static byte[] BuildSubjectAad(string tenantId, string subjectId) =>
        Encoding.UTF8.GetBytes($"ericksonlopez.audit.subject.dek.v2|t:{tenantId.Length}:{tenantId}|s:{subjectId.Length}:{subjectId}");
}
