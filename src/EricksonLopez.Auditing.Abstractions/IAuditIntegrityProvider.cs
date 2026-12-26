// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>Defines a provider for retrieving cryptographic keys used in HMAC chain integrity verification.</summary>
public interface IAuditIntegrityProvider
{
    /// <summary>Retrieves the current cryptographic key bytes for the specified tenant.</summary>
    /// <param name="tenantId">The tenant identifier for which to retrieve the key.</param>
    /// <returns>A read-only memory segment containing the cryptographic key bytes.</returns>
    ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId);

    /// <summary>
    /// Gets the identifier or version of the currently active cryptographic integrity key for the specified tenant,
    /// or <see langword="null"/> if key versioning is not used by this provider.
    /// </summary>
    /// <param name="tenantId">The tenant identifier for which to retrieve the active key identifier.</param>
    /// <returns>The active key version or identifier, or <see langword="null"/>.</returns>
    string? GetCurrentKeyId(TenantId tenantId) => null;

    /// <summary>
    /// Retrieves the cryptographic key bytes for the specified tenant and optional historical <paramref name="keyId"/>.
    /// </summary>
    /// <param name="tenantId">The tenant identifier for which to retrieve the key.</param>
    /// <param name="keyId">The optional historical key identifier or version recorded on the audit record.</param>
    /// <returns>A read-only memory segment containing the cryptographic key bytes.</returns>
    ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) => GetCurrentKey(tenantId);
}
