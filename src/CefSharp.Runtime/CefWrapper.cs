using System;

namespace CefSharp.Internals
{
    /// <summary>Common lifetime checks for objects backed by CEF references.</summary>
    public abstract class CefWrapper
    {
        /// <summary>Records disposal for derived Runtime consumers.</summary>
        protected bool _disposed;

        internal CefWrapper() { }

        internal abstract bool Released { get; }

        /// <summary>Gets whether the native reference has been released.</summary>
        public virtual bool IsDisposed => _disposed || Released;

        /// <summary>Rejects access after disposal.</summary>
        protected void ThrowIfDisposed()
        {
            if (IsDisposed) { throw new ObjectDisposedException(GetType().Name); }
        }

        /// <summary>Checks that the caller is on the CEF UI thread.</summary>
        protected void ThrowIfExecutedOnNonCefUiThread()
        {
            if (!Core.Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
            {
                throw new InvalidOperationException("This operation requires the CEF UI thread.");
            }
        }
    }
}
