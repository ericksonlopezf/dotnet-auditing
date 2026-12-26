// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides high-throughput asynchronous batching for an <see cref="IAuditStore"/>
/// using tenant-partitioned bounded channels, background drain workers, and AES-256-GCM Dead-Letter Queue support.
/// </summary>
public sealed partial class BufferedAuditStoreDecorator :
    IAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAuditStoreDecorator,
    IAsyncDisposable,
    IDisposable
{
    private const byte _dlqFormatVersion = 0x01;
    private const int _nonceSize = 12;
    private const int _tagSize = 16;

    private readonly IAuditStore _innerStore;
    private readonly BufferedAuditStoreOptions _options;
    private readonly ILogger<BufferedAuditStoreDecorator>? _logger;
    private readonly IAuditSensitivityPipeline? _sensitivityPipeline;
    private readonly Channel<AuditRecord>[] _channels;
    private readonly Task[] _workerTasks;
    private readonly CountdownEvent _activeWorkers;
    private readonly KeyedSemaphoreSlim _tenantLocks = new();
    private readonly byte[]? _effectiveDlqKey;
    private long _droppedRecordCount;
    private int _disposed;

    [JsonSerializable(typeof(List<AuditRecord>))]
    [JsonSerializable(typeof(IReadOnlyList<AuditRecord>))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    [JsonSerializable(typeof(System.Collections.Immutable.ImmutableDictionary<string, string>))]
    private sealed partial class BufferedAuditStoreJsonContext : JsonSerializerContext
    {
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Unexpected error in BufferedAuditStoreDecorator background processing loop.")]
    private static partial void LogLoopError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Failed to flush {Count} buffered audit records to inner store.")]
    private static partial void LogFlushError(ILogger logger, Exception ex, int count);

    [LoggerMessage(EventId = 3, Level = LogLevel.Critical, Message = "Audit batch exhausted all retries and was written to Dead Letter Queue: {FilePath}")]
    private static partial void LogDeadLetterWrite(ILogger logger, string filePath);

    [LoggerMessage(EventId = 4, Level = LogLevel.Critical, Message = "Audit record {RecordId} for tenant {TenantId} (Action: {ActionCode}) was dropped due to bounded channel backpressure.")]
    private static partial void LogRecordDropped(ILogger logger, Guid recordId, string tenantId, string actionCode);

    private static readonly ResiliencePipeline _retryPipeline = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<Exception>(static ex => ex is not OperationCanceledException),
            Delay = TimeSpan.FromMilliseconds(50),
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            // Stryker disable once Boolean : Equivalent mutation - retry jitter timing is non-deterministic in unit tests
            UseJitter = true
        })
        .Build();

    /// <summary>
    /// Initializes a new instance of the <see cref="BufferedAuditStoreDecorator"/> class without a sensitivity pipeline,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="innerStore">The underlying audit store where batches are persisted.</param>
    /// <param name="options">Optional buffer configuration options.</param>
    /// <param name="logger">Optional logger for background worker diagnostics.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> is <see langword="null"/>.</exception>
    public BufferedAuditStoreDecorator(
        IAuditStore innerStore,
        BufferedAuditStoreOptions? options,
        ILogger<BufferedAuditStoreDecorator>? logger)
        : this(innerStore, options, logger, sensitivityPipeline: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BufferedAuditStoreDecorator"/> class.
    /// </summary>
    /// <param name="innerStore">The underlying audit store where batches are persisted.</param>
    /// <param name="options">Optional buffer configuration options.</param>
    /// <param name="logger">Optional logger for background worker diagnostics.</param>
    /// <param name="sensitivityPipeline">Optional sensitivity pipeline executed before buffering records.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> is <see langword="null"/>.</exception>
    public BufferedAuditStoreDecorator(
        IAuditStore innerStore,
        BufferedAuditStoreOptions? options = null,
        ILogger<BufferedAuditStoreDecorator>? logger = null,
        IAuditSensitivityPipeline? sensitivityPipeline = null)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _options = options ?? new BufferedAuditStoreOptions();
        _logger = logger;
        _sensitivityPipeline = sensitivityPipeline;

        if (_options.EncryptDeadLetterQueue)
        {
            _effectiveDlqKey = _options.DeadLetterEncryptionKey ?? RandomNumberGenerator.GetBytes(32);
        }

        var channelOptions = new BoundedChannelOptions(_options.Capacity)
        {
            FullMode = _options.FullMode,
            // Stryker disable once Boolean : Equivalent mutation - BoundedChannelOptions SingleReader hint does not alter observable behavior
            SingleReader = true,
            // Stryker disable once Boolean : Equivalent mutation - BoundedChannelOptions SingleWriter hint does not alter observable behavior
            SingleWriter = false
        };

        _channels = new Channel<AuditRecord>[_options.WorkerCount];
        _workerTasks = new Task[_options.WorkerCount];
        _activeWorkers = new CountdownEvent(_options.WorkerCount);

        for (int i = 0; i < _options.WorkerCount; i++)
        {
            var channel = Channel.CreateBounded<AuditRecord>(channelOptions, OnItemDropped);
            _channels[i] = channel;
            var reader = channel.Reader;
            _workerTasks[i] = Task.Run(() => ProcessQueueAsync(reader));
        }
    }

    IAuditStore IAuditStoreDecorator.InnerStore => _innerStore;

    /// <summary>
    /// Gets the total number of audit records dropped due to channel backpressure under
    /// <see cref="BoundedChannelFullMode.DropWrite"/>, <see cref="BoundedChannelFullMode.DropOldest"/>, or <see cref="BoundedChannelFullMode.DropNewest"/>.
    /// </summary>
    public long DroppedRecordCount => Interlocked.Read(ref _droppedRecordCount);

    /// <summary>
    /// Gets the effective 256-bit AES-GCM encryption key for Dead-Letter Queue files when <see cref="BufferedAuditStoreOptions.EncryptDeadLetterQueue"/> is enabled.
    /// </summary>
    public ReadOnlyMemory<byte>? EffectiveDeadLetterEncryptionKey => _effectiveDlqKey;

    /// <inheritdoc/>
    /// <remarks>
    /// Post-dispose writes deterministically throw <see cref="ObjectDisposedException"/> even when racing with
    /// concurrent <see cref="DisposeAsync"/> or <see cref="Dispose"/> channel completion.
    /// Within each flushed per-tenant batch slice, records are deterministically ordered by <c>(OccurredAt, Id)</c>
    /// before inner persistence; cross-batch strict chronological ordering when callers construct <see cref="AuditRecord"/>
    /// timestamps concurrently before entering <see cref="AppendAsync"/> requires monotonic timestamps at append order or insertion-ordered verification.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The decorator has already been disposed.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var channel = GetPartitionChannel(record.Context.TenantId.Value);
        try
        {
            await channel.Writer.WriteAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new ObjectDisposedException(nameof(BufferedAuditStoreDecorator), ex);
        }
    }

    /// <summary>
    /// Sanitizes and appends an audit record directly to the inner store, bypassing the asynchronous channel buffer
    /// for mandatory fail-closed security records.
    /// </summary>
    internal async ValueTask AppendBypassingBufferAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_sensitivityPipeline is not null)
        {
            record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _innerStore.AppendAsync(record, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The decorator has already been disposed.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (_sensitivityPipeline is not null)
            {
                record = await _sensitivityPipeline.SanitizeAsync(record, cancellationToken).ConfigureAwait(false);
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var channel = GetPartitionChannel(record.Context.TenantId.Value);
            try
            {
                await channel.Writer.WriteAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException ex)
            {
                throw new ObjectDisposedException(nameof(BufferedAuditStoreDecorator), ex);
            }
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return _innerStore.QueryAsync(query, cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
    {
        if (_innerStore is IAuditChainHeadProvider headProvider)
        {
            return await headProvider.GetLatestIntegrityHashAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }

        var query = new AuditQuery { TenantId = tenantId, PageSize = 1, SortDirection = AuditSortDirection.Descending };
        var result = await _innerStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return result.Records.Count > 0 ? result.Records[0].IntegrityHash : null;
    }

    /// <inheritdoc/>
    public ValueTask<string?> GetLatestIntegrityHashAsync(
        TenantId tenantId,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        if (_innerStore is ITransactionalAuditChainHeadProvider txHeadProvider)
        {
            return txHeadProvider.GetLatestIntegrityHashAsync(tenantId, connection, transaction, cancellationToken);
        }

        return GetLatestIntegrityHashAsync(tenantId, cancellationToken);
    }

    private void OnItemDropped(AuditRecord dropped)
    {
        Interlocked.Increment(ref _droppedRecordCount);
        if (_logger is not null)
        {
            LogRecordDropped(_logger, dropped.Id, dropped.Context.TenantId.Value, dropped.Action.Code);
        }

        try
        {
            _options.OnRecordDropped?.Invoke(dropped);
        }
        catch
        {
            // Never allow user drop callback errors to crash the channel writer thread
        }
    }

    private Channel<AuditRecord> GetPartitionChannel(string tenantId)
    {
        uint hash = (uint)StringComparer.Ordinal.GetHashCode(tenantId);
        int index = (int)(hash % (uint)_channels.Length);
        return _channels[index];
    }

    private async Task ProcessQueueAsync(ChannelReader<AuditRecord> reader)
    {
        var batch = new List<AuditRecord>(_options.BatchSize);

        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                // Stryker disable once Statement : Equivalent mutation - WaitAndDrainWithTimeoutAsync drains full batches identically
                DrainBatch(reader, batch);

                if (batch.Count < _options.BatchSize)
                {
                    await WaitAndDrainWithTimeoutAsync(reader, batch).ConfigureAwait(false);
                }

                await FlushBatchSafeAsync(batch).ConfigureAwait(false);
                batch.Clear();
            }
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogLoopError(_logger, ex);
            }
        }
        finally
        {
            _activeWorkers.Signal();
        }
    }

    private void DrainBatch(ChannelReader<AuditRecord> reader, List<AuditRecord> batch)
    {
        while (batch.Count < _options.BatchSize && reader.TryRead(out var item))
        {
            batch.Add(item);
        }
    }

    private async Task WaitAndDrainWithTimeoutAsync(ChannelReader<AuditRecord> reader, List<AuditRecord> batch)
    {
        using var timeoutCts = new CancellationTokenSource(_options.FlushInterval);
        try
        {
            do
            {
                if (!await reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false))
                {
                    break;
                }

                DrainBatch(reader, batch);
            }
            while (batch.Count < _options.BatchSize);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            // Flush interval elapsed, drain what has been accumulated
        }
    }

    private async Task FlushBatchSafeAsync(List<AuditRecord> batch)
    {
        try
        {
            await _retryPipeline.ExecuteAsync(async (cancellationToken) =>
            {
                await AppendTenantBatchesAsync(batch, cancellationToken).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
            {
                LogFlushError(_logger, ex, batch.Count);
            }

            await WriteDeadLetterSafeAsync(batch).ConfigureAwait(false);
        }
    }

    private static bool IsSingleTenant(List<AuditRecord> batch)
    {
        var firstTenant = batch[0].Context.TenantId;
        for (int i = 1; i < batch.Count; i++)
        {
            if (batch[i].Context.TenantId != firstTenant)
            {
                return false;
            }
        }
        // Stryker disable once Boolean : Equivalent mutation - dictionary grouping produces identical single-tenant batch
        return true;
    }

    private async Task AppendTenantBatchesAsync(List<AuditRecord> batch, CancellationToken cancellationToken)
    {
        if (IsSingleTenant(batch))
        {
            batch.Sort(CompareByOccurredAtAndId);

            var tenantKey = batch[0].Context.TenantId.Value;
            using (await _tenantLocks.LockAsync(tenantKey, cancellationToken).ConfigureAwait(false))
            {
                await _innerStore.AppendBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        var tenantBatches = new Dictionary<string, List<AuditRecord>>(StringComparer.Ordinal);
        for (int i = 0; i < batch.Count; i++)
        {
            var record = batch[i];
            var key = record.Context.TenantId.Value;
            if (!tenantBatches.TryGetValue(key, out var list))
            {
                list = new List<AuditRecord>();
                tenantBatches[key] = list;
            }
            list.Add(record);
        }

        foreach (var kvp in tenantBatches)
        {
            kvp.Value.Sort(CompareByOccurredAtAndId);

            using (await _tenantLocks.LockAsync(kvp.Key, cancellationToken).ConfigureAwait(false))
            {
                await _innerStore.AppendBatchAsync(kvp.Value, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static int CompareByOccurredAtAndId(AuditRecord left, AuditRecord right)
    {
        int timeCompare = left.OccurredAt.UtcTicks.CompareTo(right.OccurredAt.UtcTicks);
        return timeCompare != 0 ? timeCompare : left.Id.CompareTo(right.Id);
    }

    /// <summary>
    /// Encrypts a batch of audit records using authenticated AES-256-GCM (<c>[version:1B][nonce:12B][tag:16B][ciphertext:NB]</c>).
    /// </summary>
    /// <param name="batch">The batch of audit records to encrypt.</param>
    /// <param name="key">The 32-byte (256-bit) encryption key.</param>
    /// <returns>The authenticated encrypted payload.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="batch"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not 32 bytes in length.</exception>
    public static byte[] EncryptDeadLetterBatch(IReadOnlyList<AuditRecord> batch, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (key.Length != 32)
        {
            throw new ArgumentException("Key must be 32 bytes (256 bits) for AES-256-GCM.", nameof(key));
        }

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(batch, BufferedAuditStoreJsonContext.Default.IReadOnlyListAuditRecord);
        try
        {
            var output = new byte[1 + _nonceSize + _tagSize + plaintext.Length];
            output[0] = _dlqFormatVersion;

            var nonce = output.AsSpan(1, _nonceSize);
            var tag = output.AsSpan(1 + _nonceSize, _tagSize);
            var ciphertext = output.AsSpan(1 + _nonceSize + _tagSize, plaintext.Length);

            RandomNumberGenerator.Fill(nonce);

            using var aesGcm = new AesGcm(key, _tagSize);
            aesGcm.Encrypt(nonce, plaintext, ciphertext, tag);

            return output;
        }
        // Stryker disable once all : Equivalent mutation - scrubbing ephemeral local plaintext buffer in finally does not alter output
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Decrypts and authenticates an AES-256-GCM Dead-Letter Queue payload back into audit records.
    /// </summary>
    /// <param name="encryptedPayload">The encrypted byte payload (<c>[version:1B][nonce:12B][tag:16B][ciphertext:NB]</c>).</param>
    /// <param name="key">The 32-byte (256-bit) encryption key.</param>
    /// <returns>The deserialized list of <see cref="AuditRecord"/> instances.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not 32 bytes in length.</exception>
    /// <exception cref="CryptographicException"><paramref name="encryptedPayload"/> is invalid or has an unsupported format version.</exception>
    public static List<AuditRecord> DecryptDeadLetterBatch(ReadOnlySpan<byte> encryptedPayload, ReadOnlySpan<byte> key)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("Key must be 32 bytes (256 bits) for AES-256-GCM.", nameof(key));
        }

        if (encryptedPayload.Length < 1 + _nonceSize + _tagSize)
        {
            throw new CryptographicException("Invalid Dead-Letter Queue encrypted payload length.");
        }

        if (encryptedPayload[0] != _dlqFormatVersion)
        {
            throw new CryptographicException($"Unsupported Dead-Letter Queue payload version: {encryptedPayload[0]}.");
        }

        var nonce = encryptedPayload.Slice(1, _nonceSize);
        var tag = encryptedPayload.Slice(1 + _nonceSize, _tagSize);
        var ciphertext = encryptedPayload.Slice(1 + _nonceSize + _tagSize);

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aesGcm = new AesGcm(key, _tagSize);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);

            return JsonSerializer.Deserialize(plaintext, BufferedAuditStoreJsonContext.Default.ListAuditRecord)
                   ?? new List<AuditRecord>();
        }
        // Stryker disable once all : Equivalent mutation - scrubbing ephemeral local plaintext buffer in finally does not alter output
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task WriteDeadLetterSafeAsync(List<AuditRecord> batch)
    {
        try
        {
            var directory = !string.IsNullOrWhiteSpace(_options.DeadLetterDirectory)
                ? _options.DeadLetterDirectory!
                : Path.Combine(Path.GetTempPath(), "ericksonlopez-auditing-dlq");

            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            // Stryker disable once all : Best-effort OS-specific ACL hardening varies across Windows and Linux CI hosts
            TryRestrictDirectoryPermissions(directory);

            string dlqPath;
            if (_effectiveDlqKey is not null)
            {
                dlqPath = Path.Combine(directory, $"audit-deadletter-{Guid.NewGuid():N}.dlq.enc");
                var encryptedBytes = EncryptDeadLetterBatch(batch, _effectiveDlqKey);
                await File.WriteAllBytesAsync(dlqPath, encryptedBytes).ConfigureAwait(false);
            }
            else
            {
                dlqPath = Path.Combine(directory, $"audit-deadletter-{Guid.NewGuid():N}.json");
                var json = JsonSerializer.Serialize(batch, BufferedAuditStoreJsonContext.Default.ListAuditRecord);
                await File.WriteAllTextAsync(dlqPath, json).ConfigureAwait(false);
            }

            // Stryker disable once all : Best-effort OS-specific ACL hardening varies across Windows and Linux CI hosts
            TryRestrictFilePermissions(dlqPath);

            if (_logger is not null)
            {
                LogDeadLetterWrite(_logger, dlqPath);
            }
        }
        catch
        {
            // Swallow completely to avoid crashing the background worker
        }
    }

    // Stryker disable all : Cross-platform OS-specific ACL branches (WindowsIdentity vs UnixFileMode) cannot execute simultaneously on a single-OS CI host
    private static void TryRestrictDirectoryPermissions(string directoryPath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser is not null)
                {
                    var dirInfo = new DirectoryInfo(directoryPath);
                    var security = dirInfo.GetAccessControl();
                    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    security.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    dirInfo.SetAccessControl(security);
                }
            }
            else
            {
                File.SetUnixFileMode(directoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch
        {
            // Best-effort OS ACL hardening
        }
    }

    // Stryker restore all

    // Stryker disable all : Cross-platform OS-specific ACL branches (WindowsIdentity vs UnixFileMode) cannot execute simultaneously on a single-OS CI host
    internal static void TryRestrictFilePermissions(string filePath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser is not null)
                {
                    var fileInfo = new FileInfo(filePath);
                    var security = fileInfo.GetAccessControl();
                    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    security.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                    fileInfo.SetAccessControl(security);
                }
            }
            else
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Best-effort OS ACL hardening
        }
    }
    // Stryker restore all

    /// <summary>
    /// Asynchronously completes buffered channels, drains pending background workers, zeroizes the DLQ encryption key, and disposes the inner audit store.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        for (int i = 0; i < _channels.Length; i++)
        {
            _channels[i].Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(_workerTasks).ConfigureAwait(false);
        }
        finally
        {
            _activeWorkers.Dispose();
            _tenantLocks.Dispose();

            if (_effectiveDlqKey is not null)
            {
                CryptographicOperations.ZeroMemory(_effectiveDlqKey);
            }

            if (_innerStore is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (_innerStore is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    /// <summary>
    /// Completes buffered channels, waits for background workers to drain, zeroizes the DLQ encryption key, and disposes the inner audit store.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        for (int i = 0; i < _channels.Length; i++)
        {
            _channels[i].Writer.TryComplete();
        }

        try
        {
            _activeWorkers.Wait();
        }
        finally
        {
            _activeWorkers.Dispose();
            _tenantLocks.Dispose();

            if (_effectiveDlqKey is not null)
            {
                CryptographicOperations.ZeroMemory(_effectiveDlqKey);
            }

            if (_innerStore is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
