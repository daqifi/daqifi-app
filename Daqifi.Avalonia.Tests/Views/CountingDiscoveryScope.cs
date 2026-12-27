using Daqifi.Avalonia.Services;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Stands in for the platform discovery scope — on Android, the one that takes and releases
/// the <c>WifiManager.MulticastLock</c> — and counts how many have been entered and how many
/// of those released.
/// </summary>
internal sealed class CountingDiscoveryScope : INetworkDiscoveryScope
{
    private int _entered;
    private int _disposed;

    public int Entered => Volatile.Read(ref _entered);
    public int Disposed => Volatile.Read(ref _disposed);

    public IDisposable Enter()
    {
        Interlocked.Increment(ref _entered);
        return new Handle(this);
    }

    private sealed class Handle(CountingDiscoveryScope owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            // Idempotent: a double dispose must not make the books look balanced when they
            // are not, nor unbalanced when they are.
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Increment(ref owner._disposed);
            }
        }
    }
}
