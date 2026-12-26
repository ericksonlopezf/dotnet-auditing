// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Adapts the .NET BCL <see cref="TimeProvider"/> to <see cref="IAuditTimeProvider"/> while honoring active <see cref="AmbientAuditTimeProvider"/> deterministic scopes.
/// </summary>
public sealed class SystemTimeProviderAuditAdapter : IAuditTimeProvider
{
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemTimeProviderAuditAdapter"/> class.
    /// </summary>
    /// <param name="timeProvider">The optional BCL <see cref="TimeProvider"/>. Defaults to <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public SystemTimeProviderAuditAdapter(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    public DateTimeOffset GetUtcNow()
    {
        if (AmbientAuditTimeProvider.TryGetAmbientTime(out var frozenUtc))
        {
            return frozenUtc;
        }

        return _timeProvider.GetUtcNow();
    }
}
