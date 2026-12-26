// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides ambient or UTC timestamps with support for deterministic time-freezing scopes in testing and transactions.
/// </summary>
public sealed class AmbientAuditTimeProvider : IAuditTimeProvider
{
    private static readonly AsyncLocal<TimeScope?> _currentScope = new();

    /// <summary>
    /// Gets the singleton instance of <see cref="AmbientAuditTimeProvider"/>.
    /// </summary>
    public static AmbientAuditTimeProvider Instance { get; } = new();

    /// <inheritdoc/>
    public DateTimeOffset GetUtcNow() => _currentScope.Value?.FrozenUtc ?? DateTimeOffset.UtcNow;

    /// <summary>
    /// Attempts to retrieve the active frozen ambient UTC timestamp if a deterministic time scope is currently active.
    /// </summary>
    /// <param name="frozenUtc">When this method returns <see langword="true"/>, contains the active frozen UTC timestamp; otherwise, <see langword="default"/>.</param>
    /// <returns><see langword="true"/> if an ambient time scope is currently active; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetAmbientTime(out DateTimeOffset frozenUtc)
    {
        var current = _currentScope.Value;
        while (current is not null && current.IsDisposed)
        {
            current = current.Parent;
        }

        if (current is not null)
        {
            frozenUtc = current.FrozenUtc;
            return true;
        }

        frozenUtc = default;
        return false;
    }

    /// <summary>
    /// Begins a time scope where <see cref="GetUtcNow"/> returns the specified frozen timestamp normalized to UTC until disposed.
    /// </summary>
    /// <param name="frozenUtc">The deterministic timestamp to freeze (normalized to UTC).</param>
    /// <returns>A disposable scope that restores the previous active ambient time scope upon disposal.</returns>
    public static IDisposable BeginScope(DateTimeOffset frozenUtc)
    {
        var normalizedUtc = frozenUtc.ToUniversalTime();
        var parent = _currentScope.Value;
        while (parent is not null && parent.IsDisposed)
        {
            parent = parent.Parent;
        }

        var scope = new TimeScope(parent, normalizedUtc);
        _currentScope.Value = scope;
        return scope;
    }

    private sealed class TimeScope : IDisposable
    {
        public TimeScope? Parent { get; }
        public DateTimeOffset FrozenUtc { get; }
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public TimeScope(TimeScope? parent, DateTimeOffset frozenUtc)
        {
            Parent = parent;
            FrozenUtc = frozenUtc;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var current = _currentScope.Value;
            if (current is not null && current.IsDisposed)
            {
                var candidate = current.Parent;
                while (candidate is not null && candidate.IsDisposed)
                {
                    candidate = candidate.Parent;
                }

                _currentScope.Value = candidate;
            }
        }
    }
}
