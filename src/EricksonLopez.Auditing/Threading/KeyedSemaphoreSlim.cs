// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Threading;

/// <summary>
/// Provides keyed mutual exclusion locks based on <see cref="SemaphoreSlim"/>, ensuring that operations
/// for the same key are serialized while operations with different keys execute concurrently.
/// </summary>
public sealed class KeyedSemaphoreSlim : IDisposable
{
    private sealed class RefCountedSemaphore : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount = 1;

        public void Dispose()
        {
            Semaphore.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, RefCountedSemaphore> _semaphores = new(StringComparer.Ordinal);
    private readonly Lock _syncRoot = new();
    private bool _disposed;

    /// <summary>Gets the number of active keyed locks currently held or waiting.</summary>
    public int ActiveLockCount => _semaphores.Count;

    /// <summary>
    /// Marks this instance as disposed and clears the internal lock table.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        lock (_syncRoot)
        {
            _disposed = true;
            _semaphores.Clear();
        }
    }

    /// <summary>
    /// Asynchronously acquires a lock for the specified key. The returned disposable must be disposed
    /// to release the lock.
    /// </summary>
    /// <param name="key">The key identifying the critical section boundary (e.g. TenantId).</param>
    /// <param name="cancellationToken">A token to observe for cancellation while waiting for the lock.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains an <see cref="IDisposable"/> handle that releases the keyed semaphore when disposed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">This <see cref="KeyedSemaphoreSlim"/> instance has been disposed.</exception>
    public async ValueTask<IDisposable> LockAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);

        RefCountedSemaphore item;
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_semaphores.TryGetValue(key, out var existing))
            {
                existing.RefCount++;
                item = existing;
            }
            else
            {
                item = new RefCountedSemaphore();
                _semaphores[key] = item;
            }
        }

        try
        {
            await item.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Releaser(this, key, item);
        }
        catch
        {
            lock (_syncRoot)
            {
                item.RefCount--;
                if (item.RefCount == 0)
                {
                    _semaphores.TryRemove(new KeyValuePair<string, RefCountedSemaphore>(key, item));
                    item.Dispose();
                }
            }
            throw;
        }
    }

    private void Release(string key, RefCountedSemaphore item)
    {
        item.Semaphore.Release();
        lock (_syncRoot)
        {
            item.RefCount--;
            if (item.RefCount == 0)
            {
                _semaphores.TryRemove(new KeyValuePair<string, RefCountedSemaphore>(key, item));
                item.Dispose();
            }
        }
    }

    private sealed class Releaser : IDisposable
    {
        private KeyedSemaphoreSlim? _parent;
        private readonly string _key;
        private readonly RefCountedSemaphore _item;

        public Releaser(KeyedSemaphoreSlim parent, string key, RefCountedSemaphore item)
        {
            _parent = parent;
            _key = key;
            _item = item;
        }

        public void Dispose()
        {
            var parent = Interlocked.Exchange(ref _parent, null);
            if (parent != null)
            {
                parent.Release(_key, _item);
            }
        }
    }
}
