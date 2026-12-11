using System.Runtime.InteropServices;

namespace DiscCheck.App.Startup;

/// <summary>Keeps Windows awake (no sleep, no screen off) while a Burn_Job runs (v2 Requirement 9.2).</summary>
public interface IPowerRequest
{
    /// <summary>Active until the returned object is disposed. Call and dispose on the same thread.</summary>
    IDisposable Acquire();
}

/// <summary><c>SetThreadExecutionState</c> on the calling thread (the UI thread, which lives as long as the job).</summary>
public sealed class WindowsPowerRequest : IPowerRequest
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    public IDisposable Acquire()
    {
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        return new Release();
    }

    private sealed class Release : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (OperatingSystem.IsWindows()) SetThreadExecutionState(EsContinuous);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
