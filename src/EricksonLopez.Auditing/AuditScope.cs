// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace EricksonLopez.Auditing;

/// <summary>Provides an ambient scope for enriching audit records with additional context.</summary>
/// <remarks>
/// Disposing this scope restores the nearest non-disposed enclosing ambient scope, supporting nested execution contexts
/// and safe out-of-order disposal.
/// </remarks>
public sealed class AuditScope : IDisposable
{
    private static readonly AsyncLocal<AuditScope?> _current = new();

    private readonly AuditScope? _parent;
    private ImmutableDictionary<string, string> _metadata;
    private TenantId? _tenantId;
    private string? _correlationId;
    private string? _causationId;
    private AuditActor? _actor;
    private AuditExecutionPlane? _executionPlane;
    private string? _organizationId;
    private AuditImpersonation? _impersonation;
    private AuditSecurityClassification? _securityClassification;
    private int _disposed;

    private AuditScope(AuditScope? parent, ImmutableDictionary<string, string> metadata)
    {
        _parent = parent;
        _metadata = metadata;
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets the current ambient <see cref="AuditScope"/>, or <see langword="null"/> if none is active.</summary>
    public static AuditScope? Current
    {
        get
        {
            var scope = _current.Value;
            while (scope is not null && scope.IsDisposed)
            {
                scope = scope._parent;
            }
            return scope;
        }
    }

    /// <summary>Gets the parent <see cref="AuditScope"/>, or <see langword="null"/> if this is a root scope.</summary>
    public AuditScope? Parent => _parent;

    /// <summary>Gets the metadata key-value pairs registered directly within this scope.</summary>
    public IReadOnlyDictionary<string, string> Metadata => _metadata;

    /// <summary>
    /// Gets the effective metadata key-value pairs merged hierarchically from all enclosing parent scopes down to this scope,
    /// with child scope entries overriding parent scope entries of the same key.
    /// </summary>
    public IReadOnlyDictionary<string, string> EffectiveMetadata
    {
        get
        {
            if (_parent is null)
            {
                return _metadata;
            }

            var stack = new Stack<AuditScope>();
            for (var current = this; current is not null; current = current._parent)
            {
                if (!current.IsDisposed || ReferenceEquals(current, this))
                {
                    stack.Push(current);
                }
            }

            var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            while (stack.Count > 0)
            {
                var scope = stack.Pop();
                foreach (var kvp in scope._metadata)
                {
                    builder[kvp.Key] = kvp.Value;
                }
            }

            return builder.ToImmutable();
        }
    }

    /// <summary>Gets the tenant identifier explicitly set on this scope, or <see langword="null"/>.</summary>
    public TenantId? TenantId => _tenantId;

    /// <summary>Gets the effective tenant identifier resolved from this scope or the nearest enclosing parent scope.</summary>
    public TenantId? EffectiveTenantId
    {
        get
        {
            if (_tenantId.HasValue) return _tenantId;
            if (_metadata.TryGetValue("TenantId", out var metaTenant) && !string.IsNullOrWhiteSpace(metaTenant))
            {
                return new TenantId(metaTenant);
            }
            return _parent?.EffectiveTenantId;
        }
    }

    /// <summary>Gets the correlation identifier explicitly set on this scope, or <see langword="null"/>.</summary>
    public string? CorrelationId => _correlationId;

    /// <summary>Gets the effective correlation identifier resolved from this scope or the nearest enclosing parent scope.</summary>
    public string? EffectiveCorrelationId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_correlationId)) return _correlationId;
            if (_metadata.TryGetValue("CorrelationId", out var metaCorr) && !string.IsNullOrWhiteSpace(metaCorr))
            {
                return metaCorr;
            }
            return _parent?.EffectiveCorrelationId;
        }
    }

    /// <summary>Gets the causation identifier explicitly set on this scope, or <see langword="null"/>.</summary>
    public string? CausationId => _causationId;

    /// <summary>Gets the effective causation identifier resolved from this scope or the nearest enclosing parent scope.</summary>
    public string? EffectiveCausationId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_causationId)) return _causationId;
            if (_metadata.TryGetValue("CausationId", out var metaCaus) && !string.IsNullOrWhiteSpace(metaCaus))
            {
                return metaCaus;
            }
            return _parent?.EffectiveCausationId;
        }
    }

    /// <summary>Gets the actor explicitly set on this scope, or <see langword="null"/>.</summary>
    public AuditActor? Actor => _actor;

    /// <summary>Gets the effective actor resolved from this scope or the nearest enclosing parent scope.</summary>
    public AuditActor? EffectiveActor => _actor ?? _parent?.EffectiveActor;

    /// <summary>Gets the security execution plane explicitly set on this scope, or <see langword="null"/>.</summary>
    public AuditExecutionPlane? ExecutionPlane => _executionPlane;

    /// <summary>Gets the effective security execution plane resolved from this scope, scope metadata, or the nearest enclosing parent scope.</summary>
    public AuditExecutionPlane? EffectiveExecutionPlane
    {
        get
        {
            if (_executionPlane.HasValue) return _executionPlane;
            if (_metadata.TryGetValue("ExecutionPlane", out var metaPlane)
                && AuditExecutionPlaneExtensions.TryParseWireCode(metaPlane, out var parsedPlane))
            {
                return parsedPlane;
            }

            return _parent?.EffectiveExecutionPlane;
        }
    }

    /// <summary>Gets the sub-tenant organization or company identifier explicitly set on this scope, or <see langword="null"/>.</summary>
    public string? OrganizationId => _organizationId;

    /// <summary>Gets the effective sub-tenant organization identifier resolved from this scope, scope metadata, or the nearest enclosing parent scope.</summary>
    public string? EffectiveOrganizationId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_organizationId)) return _organizationId;
            if (_metadata.TryGetValue("OrganizationId", out var metaOrg) && !string.IsNullOrWhiteSpace(metaOrg))
            {
                return metaOrg;
            }

            return _parent?.EffectiveOrganizationId;
        }
    }

    /// <summary>Gets the delegated support impersonation context explicitly set on this scope, or <see langword="null"/>.</summary>
    public AuditImpersonation? Impersonation => _impersonation;

    /// <summary>Gets the effective delegated support impersonation context resolved from this scope or the nearest enclosing parent scope.</summary>
    public AuditImpersonation? EffectiveImpersonation => _impersonation ?? _parent?.EffectiveImpersonation;

    /// <summary>Gets the security criticality classification explicitly set on this scope, or <see langword="null"/>.</summary>
    public AuditSecurityClassification? SecurityClassification => _securityClassification;

    /// <summary>Gets the effective security criticality classification resolved from this scope or the nearest enclosing parent scope.</summary>
    public AuditSecurityClassification? EffectiveSecurityClassification => _securityClassification ?? _parent?.EffectiveSecurityClassification;

    /// <summary>Begins a new ambient audit scope with optional initial metadata.</summary>
    /// <param name="initialMetadata">The optional initial key-value metadata to seed into the new scope.</param>
    /// <returns>A new <see cref="AuditScope"/> instance. Disposing it restores the enclosing scope.</returns>
    public static AuditScope Begin(IReadOnlyDictionary<string, string>? initialMetadata = null)
    {
        var parent = Current;
        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);

        if (initialMetadata is not null)
        {
            foreach (var kvp in initialMetadata)
            {
                builder[kvp.Key] = kvp.Value;
            }
        }

        var scope = new AuditScope(parent, builder.ToImmutable());
        _current.Value = scope;
        return scope;
    }

    /// <summary>Adds or updates a metadata entry within this scope in a thread-safe manner.</summary>
    /// <param name="key">The metadata key to set.</param>
    /// <param name="value">The metadata value to associate with the specified key.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    public AuditScope WithMetadata(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ImmutableInterlocked.Update(ref _metadata, static (dict, pair) => dict.SetItem(pair.Key, pair.Value), (Key: key, Value: value));
        return this;
    }

    /// <summary>Sets the ambient tenant identifier for this scope.</summary>
    /// <param name="tenantId">The tenant identifier to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    public AuditScope WithTenant(TenantId tenantId)
    {
        _tenantId = tenantId;
        return this;
    }

    /// <summary>Sets the ambient tenant identifier for this scope.</summary>
    /// <param name="tenantId">The tenant identifier string to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or white-space.</exception>
    public AuditScope WithTenant(string tenantId)
    {
        _tenantId = new TenantId(tenantId);
        return this;
    }

    /// <summary>Sets the ambient correlation identifier for this scope.</summary>
    /// <param name="correlationId">The correlation identifier to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="correlationId"/> is <see langword="null"/> or white-space.</exception>
    public AuditScope WithCorrelationId(string correlationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        _correlationId = correlationId;
        return this;
    }

    /// <summary>Sets the ambient causation identifier for this scope.</summary>
    /// <param name="causationId">The causation identifier to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="causationId"/> is <see langword="null"/> or white-space.</exception>
    public AuditScope WithCausationId(string causationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(causationId);
        _causationId = causationId;
        return this;
    }

    /// <summary>Sets the ambient actor for this scope.</summary>
    /// <param name="actor">The actor to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="actor"/> is <see langword="null"/>.</exception>
    public AuditScope WithActor(AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        _actor = actor;
        return this;
    }

    /// <summary>Sets the ambient security execution plane (<c>CONTROL</c>, <c>TENANT</c>, <c>M2M</c>, or <c>BOOTSTRAP</c>) for this scope.</summary>
    /// <param name="executionPlane">The security execution plane to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    public AuditScope WithExecutionPlane(AuditExecutionPlane executionPlane)
    {
        _executionPlane = executionPlane;
        return this;
    }

    /// <summary>Sets the ambient sub-tenant organization or company identifier for this scope.</summary>
    /// <param name="organizationId">The non-empty organization or company identifier.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="organizationId"/> is <see langword="null"/> or white-space.</exception>
    public AuditScope WithOrganizationId(string organizationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationId);
        _organizationId = organizationId.Trim();
        return this;
    }

    /// <summary>
    /// Sets the ambient delegated support impersonation context for this scope, enforcing the anti-nested-impersonation security invariant by default.
    /// </summary>
    /// <param name="impersonation">The delegated impersonation context.</param>
    /// <param name="allowOverride">
    /// If <see langword="false"/> (the default), throws <see cref="InvalidOperationException"/> when an enclosing scope already carries a conflicting active impersonation session.
    /// </param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="impersonation"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Nested impersonation is attempted while an active impersonation session is already present.</exception>
    public AuditScope WithImpersonation(AuditImpersonation impersonation, bool allowOverride = false)
    {
        ArgumentNullException.ThrowIfNull(impersonation);

        var existing = EffectiveImpersonation;
        if (!allowOverride && existing is not null && existing != impersonation)
        {
            throw new InvalidOperationException("Nested impersonation is prohibited: an active AuditImpersonation context is already established in the ambient scope.");
        }

        _impersonation = impersonation;
        return this;
    }

    /// <summary>Sets the ambient security criticality classification for this scope.</summary>
    /// <param name="classification">The security classification to associate with this scope.</param>
    /// <returns>The current <see cref="AuditScope"/> instance for method chaining.</returns>
    public AuditScope WithSecurityClassification(AuditSecurityClassification classification)
    {
        _securityClassification = classification;
        return this;
    }

    /// <summary>
    /// Restores the nearest non-disposed enclosing ambient <see cref="AuditScope"/>.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            var current = _current.Value;
            if (current is not null && current.IsDisposed)
            {
                do
                {
                    current = current._parent;
                }
                while (current is not null && current.IsDisposed);

                _current.Value = current;
            }
        }
    }
}
