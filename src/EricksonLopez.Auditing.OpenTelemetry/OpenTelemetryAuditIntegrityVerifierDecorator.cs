// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.OpenTelemetry;

/// <summary>
/// Provides OpenTelemetry metrics and tracing instrumentation for an underlying <see cref="IAuditIntegrityVerifier"/>.
/// Telemetry listener/exporter failures are fault-isolated so verification results are never aborted or masked.
/// </summary>
public sealed class OpenTelemetryAuditIntegrityVerifierDecorator : IAuditIntegrityVerifier
{
    private readonly IAuditIntegrityVerifier _innerVerifier;
    private readonly AuditingOpenTelemetryOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenTelemetryAuditIntegrityVerifierDecorator"/> class with default options,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="innerVerifier">The underlying verifier to decorate.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerVerifier"/> is <see langword="null"/>.</exception>
    public OpenTelemetryAuditIntegrityVerifierDecorator(IAuditIntegrityVerifier innerVerifier)
        : this(innerVerifier, options: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OpenTelemetryAuditIntegrityVerifierDecorator"/> class.</summary>
    /// <param name="innerVerifier">The underlying verifier to decorate.</param>
    /// <param name="options">Optional telemetry instrumentation options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="innerVerifier"/> is <see langword="null"/>.</exception>
    public OpenTelemetryAuditIntegrityVerifierDecorator(
        IAuditIntegrityVerifier innerVerifier,
        AuditingOpenTelemetryOptions? options = null)
    {
        _innerVerifier = innerVerifier ?? throw new ArgumentNullException(nameof(innerVerifier));
        _options = options ?? new AuditingOpenTelemetryOptions();
    }

    /// <inheritdoc/>
    public async ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
        string tenantId,
        DateTimeOffset from,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        var activity = OpenTelemetryAuditStoreDecorator.TryStartActivity("Audit.VerifyChain");
        OpenTelemetryAuditStoreDecorator.TrySetTag(activity, AuditActivitySource.Tags.TenantId, tenantId);

        try
        {
            AuditIntegrityVerificationResult result;
            try
            {
                result = await _innerVerifier.VerifyChainAsync(tenantId, from, until, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OpenTelemetryAuditStoreDecorator.TrySetActivityError(activity, ex);
                throw;
            }

            try
            {
                if (AuditMetrics.IntegrityVerifications.Enabled)
                {
                    if (_options.IncludeTenantIdInMetrics)
                    {
                        AuditMetrics.IntegrityVerifications.Add(1,
                            new KeyValuePair<string, object?>(AuditActivitySource.Tags.TenantId, tenantId),
                            new KeyValuePair<string, object?>("audit.verification_valid", result.IsValid));
                    }
                    else
                    {
                        AuditMetrics.IntegrityVerifications.Add(1,
                            new KeyValuePair<string, object?>("audit.verification_valid", result.IsValid));
                    }
                }
            }
            catch (Exception)
            {
                // Fault-isolate MeterListener callbacks from verification results
            }

            return result;
        }
        finally
        {
            OpenTelemetryAuditStoreDecorator.TryStopAndDisposeActivity(activity);
        }
    }
}
