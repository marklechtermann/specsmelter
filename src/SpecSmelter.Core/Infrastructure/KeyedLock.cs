using System.Collections.Concurrent;

namespace SpecSmelter.Core.Infrastructure;

/// <summary>
/// One lock per name, for example per clone. Leave it by disposing what <see cref="EnterAsync"/> returns,
/// so that it is free again also after an error or a cancellation. It cannot be entered twice by the same step.
/// </summary>
public sealed class KeyedLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IDisposable> EnterAsync(string key, CancellationToken cancellationToken)
    {
        var place = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await place.WaitAsync(cancellationToken);
        return new Held(place);
    }

    private sealed class Held(SemaphoreSlim place) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                place.Release();
            }
        }
    }
}
