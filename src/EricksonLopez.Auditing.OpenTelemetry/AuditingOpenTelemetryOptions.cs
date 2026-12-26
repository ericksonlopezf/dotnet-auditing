// Copyright © Erickson Lopez. MIT License.
namespace EricksonLopez.Auditing.OpenTelemetry;

/// <summary>
/// Configuration options for OpenTelemetry auditing instrumentation.
/// </summary>
public sealed class AuditingOpenTelemetryOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether <c>audit.tenant_id</c> is attached as a tag on OpenTelemetry metric instruments.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to attach <c>audit.tenant_id</c> on metric instruments; <see langword="false"/> to omit it from metrics to prevent high-cardinality time-series exhaustion (<c>audit.tenant_id</c> is always attached to distributed trace <see cref="System.Diagnostics.Activity"/> spans).
    /// The default value is <see langword="false"/>.
    /// </value>
    public bool IncludeTenantIdInMetrics { get; set; }
}
