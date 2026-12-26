// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text.RegularExpressions;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>
/// Configures PostgreSQL KMS-wrapped subject DEK persistence and HMAC integrity derivation for <see cref="PostgreSqlKmsAuditKeyProvider"/>.
/// </summary>
public sealed partial class PostgreSqlKmsAuditKeyOptions
{
    private string _schema = "audit";
    private string _table = "subject_encryption_keys";

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    /// <summary>
    /// Gets or sets the optional PostgreSQL connection string. When <see langword="null"/> or empty, keys are wrapped via <see cref="IKmsEnvelopeKeyProtector"/> in-process.
    /// </summary>
    /// <value>The PostgreSQL connection string, or <see langword="null"/> for in-memory envelope protection only. The default value is <see langword="null"/>.</value>
    public string? ConnectionString { get; set; }

    internal Func<System.Data.Common.DbConnection>? DbConnectionFactory { get; set; }

    /// <summary>
    /// Gets or sets the 32-byte master secret used to derive per-tenant HMAC-SHA256 audit chain integrity keys via HKDF.
    /// </summary>
    /// <value>A byte array containing at least 32 bytes (256 bits) of key material. The default value is an empty array.</value>
    public byte[] IntegrityMasterKey { get; set; } = [];

    /// <summary>
    /// Gets or sets the logical KMS KEK identifier URI recorded alongside wrapped DEKs.
    /// </summary>
    /// <value>The KMS KEK identifier URI string. The default value is <c>kms://audit-subject-kek-v1</c>.</value>
    public string KmsKeyUri { get; set; } = "kms://audit-subject-kek-v1";

    /// <summary>
    /// Gets or sets a value indicating whether <c>audit.tenant_id</c> and <c>audit.execution_plane = 'CONTROL'</c>
    /// transaction-scoped GUCs are applied before reading/writing the key table.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to apply control-plane RLS session GUCs; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool ApplyControlPlaneRlsGucs { get; set; } = true;

    /// <summary>
    /// Gets or sets the time-to-live for cached unwrapped subject DEKs in memory.
    /// </summary>
    /// <value>
    /// A non-negative <see cref="TimeSpan"/>; set to <see cref="TimeSpan.Zero"/> to disable caching.
    /// The default value is <c>5</c> seconds.
    /// </value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than <see cref="TimeSpan.Zero"/>.</exception>
    public TimeSpan DekCacheTtl
    {
        get => _dekCacheTtl;
        set
        {
            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "DekCacheTtl cannot be negative.");
            }
            _dekCacheTtl = value;
        }
    }

    private TimeSpan _dekCacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets a value indicating whether cache hits verify against PostgreSQL that the subject key
    /// has not been crypto-shredded by another instance.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to re-validate shred status against PostgreSQL on cache hits; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool VerifyShredOnCacheHit { get; set; } = true;

    /// <summary>
    /// Gets or sets the PostgreSQL schema hosting the encryption keys table.
    /// </summary>
    /// <value>
    /// A valid non-empty SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>. The default value is <c>audit</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white space, or not a valid SQL identifier.</exception>
    public string Schema
    {
        get => _schema;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!IdentifierRegex().IsMatch(value))
            {
                throw new ArgumentException($"Schema '{value}' is not a valid SQL identifier.", nameof(value));
            }

            _schema = value;
        }
    }

    /// <summary>
    /// Gets or sets the PostgreSQL table hosting per-subject wrapped DEKs.
    /// </summary>
    /// <value>
    /// A valid non-empty SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>. The default value is <c>subject_encryption_keys</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white space, or not a valid SQL identifier.</exception>
    public string Table
    {
        get => _table;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!IdentifierRegex().IsMatch(value))
            {
                throw new ArgumentException($"Table '{value}' is not a valid SQL identifier.", nameof(value));
            }

            _table = value;
        }
    }
}
