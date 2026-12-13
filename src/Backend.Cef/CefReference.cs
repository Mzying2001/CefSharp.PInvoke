using Backend.Cef.Interop;
using System;

namespace Backend.Cef
{
    internal sealed unsafe class CefReference : IDisposable
    {
        private readonly object gate = new object();
        private nint pointer;

        internal bool IsDisposed
        {
            get { lock (gate) { return pointer == 0; } }
        }

        private CefReference(nint pointer)
        {
            this.pointer = pointer != 0 ? pointer : throw new ArgumentNullException(nameof(pointer));
        }

        // This call takes over a reference the CEF API returned to the caller.
        internal static CefReference Take(nint owned) => new CefReference(owned);

        // The incoming callback reference remains valid through this AddRef.
        internal static CefReference Retain(nint borrowed)
        {
            var reference = new CefReference(borrowed);
            AddRef(borrowed);
            return reference;
        }

        internal TResult Use<TResult>(Func<nint, TResult> operation) =>
            TryUse(operation, out TResult result) ? result : throw new ObjectDisposedException(nameof(CefReference));

        internal bool TryUse<TResult>(Func<nint, TResult> operation, out TResult result)
        {
            nint acquired;
            lock (gate)
            {
                acquired = pointer;
                if (acquired == 0)
                {
                    result = default!;
                    return false;
                }
                // Hold a temporary reference so concurrent disposal cannot free the pointer after the lock is released.
                AddRef(acquired);
            }
            try
            {
                result = operation(acquired);
                return true;
            }
            finally
            {
                Release(acquired);
            }
        }

        public void Dispose()
        {
            nint owned;
            lock (gate)
            {
                owned = pointer;
                pointer = 0;
            }
            if (owned != 0)
            {
                Release(owned);
            }
        }

        internal static void AddRef(nint pointer) => ((cef_base_ref_counted_t*)pointer)->add_ref_fn(pointer);

        internal static void Release(nint pointer) => ((cef_base_ref_counted_t*)pointer)->release_fn(pointer);
    }
}
