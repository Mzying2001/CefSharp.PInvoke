using System;
using System.Collections.Generic;

namespace Backend.Cef
{
    // The CEF session releases outstanding context and cookie references before cef_shutdown.
    internal sealed class CefContextReferences : IDisposable
    {
        private readonly HashSet<CefReference> references = new HashSet<CefReference>();
        private bool closed;

        internal CefReference Own(nint pointer)
        {
            var reference = CefReference.Take(pointer);
            lock (references)
            {
                if (!closed)
                {
                    references.Add(reference);
                    return reference;
                }
            }
            reference.Dispose();
            throw new ObjectDisposedException(nameof(CefContextReferences));
        }

        internal void Release(CefReference reference)
        {
            reference.Dispose();
            lock (references) { references.Remove(reference); }
        }

        public void Dispose()
        {
            CefReference[] outstanding;
            lock (references)
            {
                closed = true;
                outstanding = new CefReference[references.Count];
                references.CopyTo(outstanding);
                references.Clear();
            }
            foreach (var reference in outstanding) { reference.Dispose(); }
        }
    }
}
