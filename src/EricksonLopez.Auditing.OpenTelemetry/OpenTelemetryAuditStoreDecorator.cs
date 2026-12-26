// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.OpenTelemetry;

/// <summary>
/// Provides OpenTelemetry distributed tracing spans and metrics instrumentation for an underlying <see cref="IAuditStore"/>.
/// Telemetry listener/exporter failures are strictly fault-isolated so observability errors never abort or lose audit persistence.
/// </summary>
public sealed class OpenTelemetryAuditStoreDecorator :
    ITransactionalAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAsyncDisposable,
    IDisposable
{
    private readonly IAuditStore _innerStore;
    private readonly AuditingOpenTelemetryOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenTelemetryAuditStoreDecorator"/> class with default options,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="innerStore">The underlying store to decorate with telemetry.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> is <see langword="null"/>.</exception>
    public OpenTelemetryAuditStoreDecorator(IAuditStore innerStore)
        : this(innerStore, options: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OpenTelemetryAuditStoreDecorator"/> class.</summary>
    /// <param name="innerStore">The underlying store to decorate with telemetry.</param>
    /// <param name="options">Optional telemetry instrumentation options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> is <see langword="null"/>.</exception>
    public OpenTelemetryAuditStoreDecorator(IAuditStore innerStore, AuditingOpenTelemetryOptions? options = null)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _options = options ?? new AuditingOpenTelemetryOptions();
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var activity = TryStartActivity("Audit.Append");
        TryEnrichActivity(activity, record);
        var trackDuration = TryIsEnabled(AuditMetrics.AppendDuration);
        var startTimestamp = trackDuration ? Stopwatch.GetTimestamp() : 0L;

        try
        {
            try
            {
                await _innerStore.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryRecordAppendFailureMetrics(record.Context.TenantId.Value, record.Outcome, 1, startTimestamp, trackDuration);
                TrySetActivityError(activity, ex);
                throw;
            }

            TryRecordAppendSuccessMetrics(record, startTimestamp, trackDuration);
        }
        finally
        {
            TryStopAndDisposeActivity(activity);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The decorated inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
    public async ValueTask AppendAsync(
        AuditRecord record,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(connection);

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        var activity = TryStartActivity("Audit.Append");
        TryEnrichActivity(activity, record);
        var trackDuration = TryIsEnabled(AuditMetrics.AppendDuration);
        var startTimestamp = trackDuration ? Stopwatch.GetTimestamp() : 0L;

        try
        {
            try
            {
                await txStore.AppendAsync(record, connection, transaction, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryRecordAppendFailureMetrics(record.Context.TenantId.Value, record.Outcome, 1, startTimestamp, trackDuration);
                TrySetActivityError(activity, ex);
                throw;
            }

            TryRecordAppendSuccessMetrics(record, startTimestamp, trackDuration);
        }
        finally
        {
            TryStopAndDisposeActivity(activity);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0)
            return;

        var activity = TryStartActivity("Audit.AppendBatch");
        var batchTenantTag = TryResolveBatchTenantAttribution(records, activity);

        var trackDuration = TryIsEnabled(AuditMetrics.AppendDuration);
        var startTimestamp = trackDuration ? Stopwatch.GetTimestamp() : 0L;
        try
        {
            try
            {
                await _innerStore.AppendBatchAsync(records, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryRecordAppendFailureMetrics(batchTenantTag, null, records.Count, startTimestamp, trackDuration);
                TrySetActivityError(activity, ex);
                throw;
            }

            TryRecordBatchSuccessMetrics(records, batchTenantTag, startTimestamp, trackDuration);
        }
        finally
        {
            TryStopAndDisposeActivity(activity);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The decorated inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(connection);

        if (records.Count == 0)
            return;

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        var activity = TryStartActivity("Audit.AppendBatch");
        var batchTenantTag = TryResolveBatchTenantAttribution(records, activity);

        var trackDuration = TryIsEnabled(AuditMetrics.AppendDuration);
        var startTimestamp = trackDuration ? Stopwatch.GetTimestamp() : 0L;
        try
        {
            try
            {
                await txStore.AppendBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryRecordAppendFailureMetrics(batchTenantTag, null, records.Count, startTimestamp, trackDuration);
                TrySetActivityError(activity, ex);
                throw;
            }

            TryRecordBatchSuccessMetrics(records, batchTenantTag, startTimestamp, trackDuration);
        }
        finally
        {
            TryStopAndDisposeActivity(activity);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public async ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var activity = TryStartActivity("Audit.Query");
        TrySetTag(activity, AuditActivitySource.Tags.TenantId, query.TenantId.Value);

        var trackDuration = TryIsEnabled(AuditMetrics.QueryDuration);
        var startTimestamp = trackDuration ? Stopwatch.GetTimestamp() : 0L;
        try
        {
            AuditQueryResult result;
            try
            {
                result = await _innerStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryRecordQueryFailureMetrics(startTimestamp, trackDuration);
                TrySetActivityError(activity, ex);
                throw;
            }

            TryRecordQuerySuccessMetrics(query.TenantId.Value, startTimestamp, trackDuration);
            return result;
        }
        finally
        {
            TryStopAndDisposeActivity(activity);
        }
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

    /// <summary>
    /// Asynchronously disposes the decorated inner audit store if it implements <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/>.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_innerStore is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>
    /// Disposes the decorated inner audit store if it implements <see cref="IDisposable"/>.
    /// </summary>
    public void Dispose()
    {
        if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void TryRecordAppendSuccessMetrics(AuditRecord record, long startTimestamp, bool trackDuration)
    {
        try
        {
            RecordAppendSuccessMetrics(record, startTimestamp, trackDuration);
        }
        catch (Exception)
        {
            // Fault-isolate MeterListener callbacks from store operations
        }
    }

    private void TryRecordBatchSuccessMetrics(IReadOnlyList<AuditRecord> records, string batchTenantTag, long startTimestamp, bool trackDuration)
    {
        try
        {
            RecordBatchSuccessMetrics(records, batchTenantTag, startTimestamp, trackDuration);
        }
        catch (Exception)
        {
            // Fault-isolate MeterListener callbacks from store operations
        }
    }

    private void TryRecordAppendFailureMetrics(string? tenantId, AuditOutcome? outcome, int count, long startTimestamp, bool trackDuration)
    {
        try
        {
            RecordAppendFailureMetrics(tenantId, outcome, count, startTimestamp, trackDuration);
        }
        catch (Exception)
        {
            // Fault-isolate MeterListener callbacks from store operations
        }
    }

    private void TryRecordQuerySuccessMetrics(string? tenantId, long startTimestamp, bool trackDuration)
    {
        try
        {
            if (trackDuration)
            {
                AuditMetrics.QueryDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            }

            if (AuditMetrics.QueriesExecuted.Enabled)
            {
                if (_options.IncludeTenantIdInMetrics)
                {
                    AuditMetrics.QueriesExecuted.Add(1,
                        new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, tenantId));
                }
                else
                {
                    AuditMetrics.QueriesExecuted.Add(1);
                }
            }
        }
        catch (Exception)
        {
            // Fault-isolate MeterListener callbacks from store operations
        }
    }

    private static void TryRecordQueryFailureMetrics(long startTimestamp, bool trackDuration)
    {
        try
        {
            if (trackDuration)
            {
                AuditMetrics.QueryDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            }
        }
        catch (Exception)
        {
            // Fault-isolate MeterListener callbacks from store operations
        }
    }

    internal static Activity? TryStartActivity(string name)
    {
        var previous = Activity.Current;
        try
        {
            return AuditActivitySource.Source.StartActivity(name);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(Activity.Current, previous))
            {
                try
                {
                    Activity.Current?.Dispose();
                }
                catch (Exception)
                {
                    // Ignore secondary ActivityStopped failure during cleanup
                }
                Activity.Current = previous;
            }
            return null;
        }
    }

    internal static void TryStopAndDisposeActivity(Activity? activity)
    {
        if (activity is null)
            return;

        try
        {
            activity.Dispose();
        }
        catch (Exception)
        {
            // Fault-isolate ActivityStopped callbacks from store operations
        }
    }

    internal static void TrySetTag(Activity? activity, string key, object? value)
    {
        if (activity is null)
            return;

        try
        {
            activity.SetTag(key, value);
        }
        catch (Exception)
        {
            // Ignore telemetry enrichment failures
        }
    }

    internal static void TrySetActivityError(Activity? activity, Exception ex)
    {
        if (activity is null)
            return;

        try
        {
            activity.SetStatus(ActivityStatusCode.Error, ex.Message);
        }
        catch (Exception)
        {
            // Ignore telemetry status failures
        }
    }

    private static void TryEnrichActivity(Activity? activity, AuditRecord record)
    {
        if (activity is null)
            return;

        try
        {
            record.EnrichCurrentActivity();
        }
        catch (Exception)
        {
            // Ignore telemetry enrichment failures
        }
    }

    private static bool TryIsEnabled(System.Diagnostics.Metrics.Instrument instrument)
    {
        try
        {
            return instrument.Enabled;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string TryResolveBatchTenantAttribution(IReadOnlyList<AuditRecord> records, Activity? activity)
    {
        try
        {
            return ResolveBatchTenantAttribution(records, activity);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void RecordAppendSuccessMetrics(AuditRecord record, long startTimestamp, bool trackDuration)
    {
        if (trackDuration)
        {
            AuditMetrics.AppendDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        }

        if (AuditMetrics.RecordsAppended.Enabled)
        {
            var outcomeStr = SafeOutcomeString(record.Outcome);
            if (_options.IncludeTenantIdInMetrics)
            {
                AuditMetrics.RecordsAppended.Add(1,
                    new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, record.Context.TenantId.Value),
                    new KeyValuePair<string, object?>("audit.outcome", outcomeStr));
            }
            else
            {
                AuditMetrics.RecordsAppended.Add(1,
                    new KeyValuePair<string, object?>("audit.outcome", outcomeStr));
            }
        }

        if (AuditMetrics.PrivilegedSecurityRecords.Enabled && IsPrivilegedRecord(record))
        {
            AuditMetrics.PrivilegedSecurityRecords.Add(1,
                new KeyValuePair<string, object?>(AuditActivitySource.Tags.ExecutionPlane, SafeToWireCode(record.Context.ExecutionPlane)),
                new KeyValuePair<string, object?>(AuditActivitySource.Tags.SecurityClassification, SafeClassificationString(record.SecurityClassification)));
        }
    }

    private void RecordBatchSuccessMetrics(IReadOnlyList<AuditRecord> records, string batchTenantTag, long startTimestamp, bool trackDuration)
    {
        if (trackDuration)
        {
            AuditMetrics.AppendDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        }

        if (AuditMetrics.RecordsAppended.Enabled)
        {
            if (_options.IncludeTenantIdInMetrics)
            {
                AuditMetrics.RecordsAppended.Add(records.Count,
                    new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, batchTenantTag));
            }
            else
            {
                AuditMetrics.RecordsAppended.Add(records.Count);
            }
        }

        if (AuditMetrics.PrivilegedSecurityRecords.Enabled)
        {
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                if (IsPrivilegedRecord(r))
                {
                    AuditMetrics.PrivilegedSecurityRecords.Add(1,
                        new KeyValuePair<string, object?>(AuditActivitySource.Tags.ExecutionPlane, SafeToWireCode(r.Context.ExecutionPlane)),
                        new KeyValuePair<string, object?>(AuditActivitySource.Tags.SecurityClassification, SafeClassificationString(r.SecurityClassification)));
                }
            }
        }
    }

    private void RecordAppendFailureMetrics(string? tenantId, AuditOutcome? outcome, int count, long startTimestamp, bool trackDuration)
    {
        if (trackDuration)
        {
            AuditMetrics.AppendDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        }

        if (!AuditMetrics.RecordsFailed.Enabled)
        {
            return;
        }

        if (_options.IncludeTenantIdInMetrics && outcome.HasValue)
        {
            AuditMetrics.RecordsFailed.Add(count,
                new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, tenantId),
                new KeyValuePair<string, object?>("audit.outcome", SafeOutcomeString(outcome.Value)));
        }
        else if (_options.IncludeTenantIdInMetrics)
        {
            AuditMetrics.RecordsFailed.Add(count,
                new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, tenantId));
        }
        else if (outcome.HasValue)
        {
            AuditMetrics.RecordsFailed.Add(count,
                new KeyValuePair<string, object?>("audit.outcome", SafeOutcomeString(outcome.Value)));
        }
        else
        {
            AuditMetrics.RecordsFailed.Add(count);
        }
    }

    private static string ResolveBatchTenantAttribution(IReadOnlyList<AuditRecord> records, Activity? activity)
    {
        var firstTenant = records[0].Context.TenantId.Value ?? string.Empty;
        var isSingleTenant = true;
        HashSet<string>? distinctTenants = null;

        for (int i = 1; i < records.Count; i++)
        {
            var tenant = records[i].Context.TenantId.Value ?? string.Empty;
            if (!string.Equals(tenant, firstTenant, StringComparison.Ordinal))
            {
                if (isSingleTenant)
                {
                    isSingleTenant = false;
                    distinctTenants = new HashSet<string>(StringComparer.Ordinal) { firstTenant };
                }
                distinctTenants!.Add(tenant);
            }
        }

        var attribution = isSingleTenant ? firstTenant : "mixed";
        if (activity is not null)
        {
            activity.SetTag(AuditActivitySource.Tags.TenantId, attribution);
            activity.SetTag("audit.batch_size", records.Count);
            if (!isSingleTenant)
            {
                activity.SetTag("audit.tenant_count", distinctTenants!.Count);
            }
        }

        return attribution;
    }

    private static bool IsPrivilegedRecord(AuditRecord record)
    {
        return record.SecurityClassification >= AuditSecurityClassification.PrivilegedControl
            || record.Context.ExecutionPlane == AuditExecutionPlane.Bootstrap
            || record.Impersonation is not null;
    }

    internal static string SafeToWireCode(AuditExecutionPlane plane) => plane switch
    {
        AuditExecutionPlane.Unspecified => "UNSPECIFIED",
        AuditExecutionPlane.Tenant => "TENANT",
        AuditExecutionPlane.Control => "CONTROL",
        AuditExecutionPlane.Service => "M2M",
        AuditExecutionPlane.Bootstrap => "BOOTSTRAP",
        _ => "UNKNOWN"
    };

    internal static string SafeClassificationString(AuditSecurityClassification classification) =>
        Enum.IsDefined(classification) ? classification.ToString() : "Unknown";

    internal static string SafeOutcomeString(AuditOutcome outcome) =>
        Enum.IsDefined(outcome) ? outcome.ToString() : "Unknown";
}
