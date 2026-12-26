// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace EricksonLopez.Auditing;

/// <summary>Encapsulates technical execution context metadata for an audited action.</summary>
/// <param name="TenantId">The tenant identifier scoping the audit record.</param>
/// <param name="Source">The application or service component that generated the audit record.</param>
/// <param name="CorrelationId">The optional correlation identifier linking related operations across services.</param>
/// <param name="CausationId">The optional identifier of the direct causal event or command.</param>
/// <param name="RequestId">The optional transport-level request identifier.</param>
/// <param name="IpAddress">The optional network IP address of the originating client.</param>
/// <param name="UserAgent">The optional user agent string from the originating client request.</param>
/// <param name="IdempotencyKey">The optional idempotency key preventing duplicate writes during concurrent retries.</param>
/// <param name="Metadata">The optional ambient key-value metadata propagated from <c>AuditScope</c> or enrichers.</param>
/// <exception cref="ArgumentException"><paramref name="TenantId"/> has a null or white-space value, or <paramref name="Source"/> is <see langword="null"/> or white-space.</exception>
[method: JsonConstructor]
public sealed record AuditContext(
    TenantId TenantId,
    string Source,
    string? CorrelationId = null,
    string? CausationId = null,
    string? RequestId = null,
    string? IpAddress = null,
    string? UserAgent = null,
    string? IdempotencyKey = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    private readonly TenantId _tenantId = !string.IsNullOrWhiteSpace(TenantId.Value)
        ? TenantId
        : throw new ArgumentException("TenantId cannot be default or whitespace.", nameof(TenantId));

    private readonly string _source = !string.IsNullOrWhiteSpace(Source)
        ? Source
        : throw new ArgumentException("Source cannot be null or whitespace.", nameof(Source));

    private readonly IReadOnlyDictionary<string, string>? _metadata = FreezeMetadata(Metadata);
    private readonly AuditExecutionPlane _executionPlane;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditContext"/> record without ambient metadata,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="TenantId">The tenant identifier scoping the audit record.</param>
    /// <param name="Source">The application or service component that generated the audit record.</param>
    /// <param name="CorrelationId">The optional correlation identifier linking related operations across services.</param>
    /// <param name="CausationId">The optional identifier of the direct causal event or command.</param>
    /// <param name="RequestId">The optional transport-level request identifier.</param>
    /// <param name="IpAddress">The optional network IP address of the originating client.</param>
    /// <param name="UserAgent">The optional user agent string from the originating client request.</param>
    /// <param name="IdempotencyKey">The optional idempotency key preventing duplicate writes during concurrent retries.</param>
    /// <exception cref="ArgumentException"><paramref name="TenantId"/> has a null or white-space value, or <paramref name="Source"/> is <see langword="null"/> or white-space.</exception>
    public AuditContext(
        TenantId TenantId,
        string Source,
        string? CorrelationId,
        string? CausationId,
        string? RequestId,
        string? IpAddress,
        string? UserAgent,
        string? IdempotencyKey)
        : this(TenantId, Source, CorrelationId, CausationId, RequestId, IpAddress, UserAgent, IdempotencyKey, Metadata: null)
    {
    }

    /// <summary>Gets the tenant identifier scoping the audit record.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is default or white-space.</exception>
    public TenantId TenantId
    {
        get => _tenantId;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value.Value, nameof(TenantId));
            _tenantId = value;
        }
    }

    /// <summary>Gets the application or service component that generated the audit record.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string Source
    {
        get => _source;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _source = value;
        }
    }

    /// <summary>Gets the optional immutable ambient key-value metadata propagated from <c>AuditScope</c> or enrichers.</summary>
    public IReadOnlyDictionary<string, string>? Metadata
    {
        get => _metadata;
        init => _metadata = FreezeMetadata(value);
    }

    /// <summary>Gets the security execution plane in which the audited action occurred. Defaults to <see cref="AuditExecutionPlane.Unspecified"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a defined <see cref="AuditExecutionPlane"/> member.</exception>
    public AuditExecutionPlane ExecutionPlane
    {
        get => _executionPlane;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(ExecutionPlane), value, "ExecutionPlane must be a defined AuditExecutionPlane value.");
            }
            _executionPlane = value;
        }
    }

    /// <summary>Gets the optional hierarchical sub-tenant organization, company, or workspace identifier scoping the operation.</summary>
    public string? OrganizationId { get; init; }

    /// <summary>Gets the reserved tenant identifier for system-level or platform-wide events.</summary>
    public static readonly TenantId SystemTenantId = new TenantId("system");

    /// <summary>Gets the reserved tenant identifier for SaaS control-plane operations not bound to a customer tenant.</summary>
    public static readonly TenantId ControlPlaneTenantId = new TenantId("control-plane");

    /// <summary>Gets the reserved tenant identifier for deterministic system bootstrap and root genesis initialization events.</summary>
    public static readonly TenantId BootstrapTenantId = new TenantId("bootstrap");

    /// <summary>
    /// Anonymizes the specified IP address for privacy compliance.
    /// </summary>
    /// <param name="ipAddress">The IP address string to anonymize.</param>
    /// <returns>The anonymized IP address string, or <see langword="null"/> if input is <see langword="null"/>, white-space, or invalid.</returns>
    public static string? AnonymizeIp(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
            return null;

        if (!IPAddress.TryParse(ipAddress, out var ip))
            return null;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            bytes[3] = 0;
            return new IPAddress(bytes).ToString();
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            for (int i = 6; i < 16; i++)
            {
                bytes[i] = 0;
            }
            return new IPAddress(bytes).ToString();
        }

        return null;
    }

    private static ImmutableDictionary<string, string>? FreezeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        if (metadata is ImmutableDictionary<string, string> immutable)
        {
            return immutable;
        }

        return metadata.Count == 0
            ? ImmutableDictionary<string, string>.Empty
            : metadata.ToImmutableDictionary(StringComparer.Ordinal);
    }
}
