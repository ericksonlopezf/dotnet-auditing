// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Auditing;

/// <summary>
/// Decorates an <see cref="IAuditStore"/> to evaluate high-criticality security audit events (including root <c>GENESIS</c> identity operations,
/// <c>BreakGlass</c> emergency access, <c>BOOTSTRAP</c> plane mutations, delegated support impersonation, and denied security-sensitive actions)
/// and emit structured alerts to <see cref="IAuditSecurityAlertSink"/> subscribers and diagnostic loggers.
/// </summary>
public sealed partial class SecurityAlertAuditStoreDecorator :
    ITransactionalAuditStore,
    IAuditChainHeadProvider,
    ITransactionalAuditChainHeadProvider,
    IAuditStoreDecorator,
    IAsyncDisposable,
    IDisposable
{
    /// <summary>Specifies the alert code emitted when an operation is executed under <see cref="AuditSecurityClassification.Genesis"/>.</summary>
    public const string GenesisAlertCode = "GENESIS_ACCOUNT_ACTIVITY";

    /// <summary>Specifies the alert code emitted when an operation is executed under <see cref="AuditSecurityClassification.BreakGlass"/>.</summary>
    public const string BreakGlassAlertCode = "BREAK_GLASS_ACTIVITY";

    /// <summary>Specifies the alert code emitted when an operation is executed on <see cref="AuditExecutionPlane.Bootstrap"/>.</summary>
    public const string BootstrapPlaneAlertCode = "BOOTSTRAP_PLANE_ACTIVITY";

    /// <summary>Specifies the alert code emitted when an operation is executed under active delegated support impersonation.</summary>
    public const string ImpersonationAlertCode = "DELEGATED_IMPERSONATION_ACTIVITY";

    /// <summary>Specifies the alert code emitted when a security-classified operation is rejected (<see cref="AuditOutcome.Denied"/>).</summary>
    public const string SecurityAccessDeniedAlertCode = "SECURITY_ACCESS_DENIED";

    private readonly IAuditStore _innerStore;
    private readonly IEnumerable<IAuditSecurityAlertSink> _alertSinks;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SecurityAlertAuditStoreDecorator>? _logger;

    [LoggerMessage(
        EventId = 100,
        Level = LogLevel.Critical,
        Message = "CRITICAL SECURITY AUDIT ALERT [{AlertCode}]: RecordId={RecordId}, TenantId={TenantId}, Plane={Plane}, ActorId={ActorId}, Action={ActionCode}, ResourceType={ResourceType}, ResourceId={ResourceId}, Outcome={Outcome}")]
    private static partial void LogCriticalSecurityAlert(
        ILogger logger,
        string alertCode,
        Guid recordId,
        string tenantId,
        string plane,
        string actorId,
        string actionCode,
        string resourceType,
        string resourceId,
        AuditOutcome outcome);

    [LoggerMessage(
        EventId = 101,
        Level = LogLevel.Warning,
        Message = "SECURITY AUDIT ALERT [{AlertCode}]: RecordId={RecordId}, TenantId={TenantId}, Plane={Plane}, ActorId={ActorId}, ImpersonatorId={ImpersonatorId}, Ticket={TicketReference}, Action={ActionCode}, Outcome={Outcome}")]
    private static partial void LogElevatedSecurityAlert(
        ILogger logger,
        string alertCode,
        Guid recordId,
        string tenantId,
        string plane,
        string actorId,
        string? impersonatorId,
        string? ticketReference,
        string actionCode,
        AuditOutcome outcome);

    [LoggerMessage(
        EventId = 102,
        Level = LogLevel.Error,
        Message = "Security alert sink {SinkType} failed while emitting alert {AlertCode} for record {RecordId}. The audit record was already persisted.")]
    private static partial void LogAlertSinkFailure(
        ILogger logger,
        Exception ex,
        string sinkType,
        string alertCode,
        Guid recordId);

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityAlertAuditStoreDecorator"/> class.
    /// </summary>
    /// <param name="innerStore">The underlying audit store to decorate.</param>
    /// <param name="alertSinks">The optional sequence of registered security alert sinks.</param>
    /// <param name="timeProvider">The optional deterministic <see cref="TimeProvider"/>.</param>
    /// <param name="logger">The optional structured logger.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerStore"/> is <see langword="null"/>.</exception>
    public SecurityAlertAuditStoreDecorator(
        IAuditStore innerStore,
        IEnumerable<IAuditSecurityAlertSink>? alertSinks = null,
        TimeProvider? timeProvider = null,
        ILogger<SecurityAlertAuditStoreDecorator>? logger = null)
    {
        _innerStore = innerStore ?? throw new ArgumentNullException(nameof(innerStore));
        _alertSinks = alertSinks ?? Array.Empty<IAuditSecurityAlertSink>();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    IAuditStore IAuditStoreDecorator.InnerStore => _innerStore;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _innerStore.AppendAsync(record, cancellationToken).ConfigureAwait(false);

        if (TryBuildAlert(record, out var alert))
        {
            await DispatchAlertAsync(alert!, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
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

        await txStore.AppendAsync(record, connection, transaction, cancellationToken).ConfigureAwait(false);

        if (TryBuildAlert(record, out var alert))
        {
            await DispatchAlertAsync(alert!, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        await _innerStore.AppendBatchAsync(records, cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < records.Count; i++)
        {
            if (TryBuildAlert(records[i], out var alert))
            {
                await DispatchAlertAsync(alert!, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="records"/> or <paramref name="connection"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The inner store does not implement <see cref="ITransactionalAuditStore"/>.</exception>
    public async ValueTask AppendBatchAsync(
        IReadOnlyList<AuditRecord> records,
        IDbConnection connection,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(connection);
        if (records.Count == 0)
        {
            return;
        }

        if (_innerStore is not ITransactionalAuditStore txStore)
        {
            throw new NotSupportedException($"Inner store '{_innerStore.GetType().Name}' does not implement {nameof(ITransactionalAuditStore)}.");
        }

        await txStore.AppendBatchAsync(records, connection, transaction, cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < records.Count; i++)
        {
            if (TryBuildAlert(records[i], out var alert))
            {
                await DispatchAlertAsync(alert!, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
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

    /// <summary>
    /// Evaluates whether the specified <see cref="AuditRecord"/> warrants a real-time <see cref="AuditSecurityAlert"/>.
    /// </summary>
    /// <param name="record">The audit record to inspect.</param>
    /// <param name="alert">When this method returns <see langword="true"/>, contains the constructed <see cref="AuditSecurityAlert"/>; otherwise, <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if an alert was generated; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public bool TryBuildAlert(AuditRecord record, out AuditSecurityAlert? alert)
    {
        ArgumentNullException.ThrowIfNull(record);

        var now = AmbientAuditTimeProvider.TryGetAmbientTime(out var ambientUtc)
            ? ambientUtc
            : _timeProvider.GetUtcNow();

        if (record.SecurityClassification == AuditSecurityClassification.Genesis)
        {
            alert = new AuditSecurityAlert(
                AlertId: AuditId.NewId(),
                Severity: AuditSecuritySeverity.Critical,
                AlertCode: GenesisAlertCode,
                Summary: $"Root GENESIS account '{record.Actor.Id}' executed '{record.Action.Code}' on '{record.Resource.Type}:{record.Resource.Id}'.",
                Record: record,
                EmittedAt: now);
            return true;
        }

        if (record.SecurityClassification == AuditSecurityClassification.BreakGlass)
        {
            alert = new AuditSecurityAlert(
                AlertId: AuditId.NewId(),
                Severity: AuditSecuritySeverity.Critical,
                AlertCode: BreakGlassAlertCode,
                Summary: $"Emergency break-glass principal '{record.Actor.Id}' executed '{record.Action.Code}' on '{record.Resource.Type}:{record.Resource.Id}'.",
                Record: record,
                EmittedAt: now);
            return true;
        }

        if (record.Context.ExecutionPlane == AuditExecutionPlane.Bootstrap)
        {
            alert = new AuditSecurityAlert(
                AlertId: AuditId.NewId(),
                Severity: AuditSecuritySeverity.High,
                AlertCode: BootstrapPlaneAlertCode,
                Summary: $"Bootstrap execution plane operation '{record.Action.Code}' performed by '{record.Actor.Id}' on '{record.Resource.Type}:{record.Resource.Id}'.",
                Record: record,
                EmittedAt: now);
            return true;
        }

        if (record.Impersonation is { } imp)
        {
            alert = new AuditSecurityAlert(
                AlertId: AuditId.NewId(),
                Severity: AuditSecuritySeverity.Warning,
                AlertCode: ImpersonationAlertCode,
                Summary: $"Delegated operator '{imp.ImpersonatorId}' executed '{record.Action.Code}' on behalf of '{record.Actor.Id}' (Ticket: {imp.TicketReference ?? "N/A"}).",
                Record: record,
                EmittedAt: now);
            return true;
        }

        if (record.Outcome == AuditOutcome.Denied && record.SecurityClassification >= AuditSecurityClassification.SecuritySensitive)
        {
            alert = new AuditSecurityAlert(
                AlertId: AuditId.NewId(),
                Severity: AuditSecuritySeverity.Warning,
                AlertCode: SecurityAccessDeniedAlertCode,
                Summary: $"Security-sensitive action '{record.Action.Code}' by '{record.Actor.Id}' was denied on '{record.Resource.Type}:{record.Resource.Id}'.",
                Record: record,
                EmittedAt: now);
            return true;
        }

        alert = null;
        return false;
    }

    private async ValueTask DispatchAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken)
    {
        var record = alert.Record;
        var planeWire = record.Context.ExecutionPlane.ToWireCode();

        if (_logger is not null)
        {
            if (alert.Severity == AuditSecuritySeverity.Critical)
            {
                LogCriticalSecurityAlert(
                    _logger,
                    alert.AlertCode,
                    record.Id,
                    record.Context.TenantId.Value,
                    planeWire,
                    record.Actor.Id,
                    record.Action.Code,
                    record.Resource.Type,
                    record.Resource.Id,
                    record.Outcome);
            }
            else
            {
                LogElevatedSecurityAlert(
                    _logger,
                    alert.AlertCode,
                    record.Id,
                    record.Context.TenantId.Value,
                    planeWire,
                    record.Actor.Id,
                    record.Impersonation?.ImpersonatorId,
                    record.Impersonation?.TicketReference,
                    record.Action.Code,
                    record.Outcome);
            }
        }

        foreach (var sink in _alertSinks)
        {
            try
            {
                await sink.EmitAlertAsync(alert, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger is not null)
                {
                    LogAlertSinkFailure(_logger, ex, sink.GetType().Name, alert.AlertCode, record.Id);
                }
            }
        }
    }

    /// <summary>
    /// Asynchronously disposes the underlying inner audit store if it implements <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/>.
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
    /// Disposes the underlying inner audit store if it implements <see cref="IDisposable"/>.
    /// </summary>
    public void Dispose()
    {
        if (_innerStore is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
