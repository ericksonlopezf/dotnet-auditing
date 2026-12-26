// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Channels;

namespace EricksonLopez.Auditing;

/// <summary>
/// Represents configuration options for <see cref="BufferedAuditStoreDecorator"/>.
/// </summary>
public sealed class BufferedAuditStoreOptions
{
    private int _capacity = 10_000;
    private int _batchSize = 100;
    private TimeSpan _flushInterval = TimeSpan.FromMilliseconds(500);
    private int _workerCount = 1;
    private byte[]? _deadLetterEncryptionKey;

    /// <summary>
    /// Gets or sets the maximum number of audit records buffered in memory before applying backpressure.
    /// </summary>
    /// <value>A positive integer specifying the channel capacity in records. The default value is <c>10000</c>.</value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to zero.</exception>
    public int Capacity
    {
        get => _capacity;
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), "Capacity must be greater than zero.");
            _capacity = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of audit records dispatched in a single batch to the underlying store.
    /// </summary>
    /// <value>A positive integer specifying the batch size in records. The default value is <c>100</c>.</value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to zero.</exception>
    public int BatchSize
    {
        get => _batchSize;
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), "BatchSize must be greater than zero.");
            _batchSize = value;
        }
    }

    /// <summary>
    /// Gets or sets the maximum duration to wait before flushing accumulated records even if <see cref="BatchSize"/> has not been reached.
    /// </summary>
    /// <value>A positive <see cref="TimeSpan"/> flush interval. The default value is <c>500</c> milliseconds.</value>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    public TimeSpan FlushInterval
    {
        get => _flushInterval;
        set
        {
            if (value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(value), "FlushInterval must be greater than zero.");
            _flushInterval = value;
        }
    }

    /// <summary>
    /// Gets or sets the behavior when writing to a full buffer.
    /// </summary>
    /// <value>The bounded channel backpressure policy. The default value is <see cref="BoundedChannelFullMode.Wait"/>.</value>
    public BoundedChannelFullMode FullMode { get; set; } = BoundedChannelFullMode.Wait;

    /// <summary>
    /// Gets or sets the number of concurrent background workers draining the buffer.
    /// </summary>
    /// <value>A positive integer specifying the worker count. The default value is <c>1</c>.</value>
    /// <remarks>
    /// When greater than 1, records are partitioned by <see cref="TenantId"/> across workers
    /// so different tenants flush concurrently while preserving strict per-tenant FIFO causal ordering.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to zero.</exception>
    public int WorkerCount
    {
        get => _workerCount;
        set
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), "WorkerCount must be greater than zero.");
            _workerCount = value;
        }
    }

    /// <summary>
    /// Gets or sets an optional callback invoked synchronously whenever an audit record is dropped due to channel backpressure
    /// (<see cref="BoundedChannelFullMode.DropWrite"/>, <see cref="BoundedChannelFullMode.DropOldest"/>, or <see cref="BoundedChannelFullMode.DropNewest"/>).
    /// </summary>
    /// <value>The callback delegate, or <see langword="null"/>. The default value is <see langword="null"/>.</value>
    public Action<AuditRecord>? OnRecordDropped { get; set; }

    /// <summary>
    /// Gets or sets the directory path where Dead-Letter Queue (DLQ) files are written when all store retries fail.
    /// </summary>
    /// <value>The target directory path, or <see langword="null"/> to use the system temporary directory. The default value is <see langword="null"/>.</value>
    public string? DeadLetterDirectory { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Dead-Letter Queue (DLQ) files are encrypted on disk using authenticated AES-256-GCM.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to encrypt DLQ files on disk (automatically enabled when <see cref="DeadLetterEncryptionKey"/> is assigned); otherwise, <see langword="false"/>.
    /// The default value is <see langword="false"/>.
    /// </value>
    public bool EncryptDeadLetterQueue { get; set; }

    /// <summary>
    /// Gets or sets the 256-bit (32-byte) AES-GCM key used to encrypt Dead-Letter Queue (DLQ) files.
    /// Setting a valid key automatically enables <see cref="EncryptDeadLetterQueue"/>.
    /// </summary>
    /// <value>A 32-byte encryption key, or <see langword="null"/>. The default value is <see langword="null"/>.</value>
    /// <exception cref="ArgumentException">The provided key is not 32 bytes (256 bits) in length.</exception>
    public byte[]? DeadLetterEncryptionKey
    {
        get => _deadLetterEncryptionKey;
        set
        {
            if (value is not null && value.Length != 32)
            {
                throw new ArgumentException("DeadLetterEncryptionKey must be exactly 32 bytes (256 bits) for AES-256-GCM.", nameof(value));
            }

            _deadLetterEncryptionKey = value is not null ? (byte[])value.Clone() : null;
            if (_deadLetterEncryptionKey is not null)
            {
                EncryptDeadLetterQueue = true;
            }
        }
    }
}
