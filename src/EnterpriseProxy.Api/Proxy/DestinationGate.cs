using System.Collections.Concurrent;
using EnterpriseProxy.Api.Data;

namespace EnterpriseProxy.Api.Proxy;

/// <summary>
/// Bounded concurrency per destination. A full destination refuses at once: there is no queue, so a
/// slow upstream cannot pile up waiting requests in the proxy. The running calls are counted per
/// destination and compared with the limit as configured now, so changing the limit never resets the count.
/// </summary>
public sealed class DestinationGate
{
    private readonly ConcurrentDictionary<Guid, Counter> _running = new();

    public IDisposable? TryEnter(DestinationConfig destination)
    {
        var counter = _running.GetOrAdd(destination.Id, _ => new Counter());
        if (Interlocked.Increment(ref counter.Count) > destination.MaxConcurrency)
        {
            Interlocked.Decrement(ref counter.Count);
            return null;
        }

        return new Lease(counter);
    }

    private sealed class Counter
    {
        public int Count;
    }

    private sealed class Lease(Counter counter) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref counter.Count);
            }
        }
    }
}
