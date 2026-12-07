namespace AmiiTag.Core.Services;

/// <summary>
/// Whether a blocking dialog the page doesn't draw itself (the apps' native alerts and progress dialogs) is up, so the
/// page behind it can be made inert: otherwise Tab still reaches its controls, as a WebView keeps keyboard focus behind
/// a native dialog.
/// </summary>
public sealed class ModalState
{
    private int _depth;

    public bool IsBlocked => Volatile.Read(ref _depth) > 0;

    /// <summary>
    /// Raised (on any thread) when <see cref="IsBlocked"/> may have changed.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// A blocking dialog is showing until the result is disposed.
    /// </summary>
    public IDisposable Enter()
    {
        Interlocked.Increment(ref _depth);
        Changed?.Invoke(this, EventArgs.Empty);
        return new Scope(this);
    }

    private sealed class Scope(ModalState owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._depth);
                owner.Changed?.Invoke(owner, EventArgs.Empty);
            }
        }
    }
}
