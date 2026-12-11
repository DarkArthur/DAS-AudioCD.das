namespace DiscCheck.Core;

/// <summary>
/// In-memory register of the drives in use by Scansione, Verifica or Masterizza (v2 Requirement 13.2): a second operation
/// on the same drive is refused instead of interleaving its commands with the first one.
/// </summary>
public sealed class DriveOperationGate
{
    private readonly Dictionary<char, string> _busy = [];
    private readonly Lock _lock = new();

    /// <summary>Takes the drive for <paramref name="operation"/>; null if it is already in use. Dispose the lease to release it.</summary>
    public IDisposable? TryAcquire(char letter, string operation)
    {
        letter = char.ToUpperInvariant(letter);
        lock (_lock)
        {
            if (!_busy.TryAdd(letter, operation)) return null;
        }
        return new Lease(this, letter);
    }

    /// <summary>The operation that holds the drive, or null when it is free.</summary>
    public string? BusyWith(char letter)
    {
        lock (_lock)
            return _busy.GetValueOrDefault(char.ToUpperInvariant(letter));
    }

    /// <summary>Message shown when an operation is refused because the drive is in use.</summary>
    public string BusyMessage(char letter) =>
        $"Il drive {char.ToUpperInvariant(letter)}: è già in uso ({BusyWith(letter) ?? "operazione in corso"}). Attendere la fine dell'operazione.";

    private void Release(char letter)
    {
        lock (_lock)
            _busy.Remove(letter);
    }

    private sealed class Lease(DriveOperationGate gate, char letter) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release(letter);
        }
    }
}
