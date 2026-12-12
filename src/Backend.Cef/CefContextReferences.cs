using Backend.Cef.Interop;
using System;
using System.Collections.Generic;

namespace Backend.Cef
{
    // The CEF session releases outstanding context and cookie references before cef_shutdown.
    internal sealed unsafe class CefContextReferences : IDisposable
    {
        private readonly HashSet<CefReference> references = new HashSet<CefReference>();
        private readonly Dictionary<nint, CefReference> schemeContexts = new Dictionary<nint, CefReference>();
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

        internal bool RegisterSchemeFactory(nint context, Func<bool> register)
        {
            lock (references)
            {
                if (closed) { throw new ObjectDisposedException(nameof(CefContextReferences)); }
                if (!register()) { return false; }
                if (!schemeContexts.ContainsKey(context)) { schemeContexts.Add(context, CefReference.Retain(context)); }
                return true;
            }
        }

        public void Dispose()
        {
            CefReference[] outstanding;
            CefReference[] registered;
            lock (references)
            {
                closed = true;
                registered = new CefReference[schemeContexts.Count];
                schemeContexts.Values.CopyTo(registered, 0);
                schemeContexts.Clear();
                outstanding = new CefReference[references.Count];
                references.CopyTo(outstanding);
                references.Clear();
            }
            foreach (var context in registered)
            {
                using (context)
                {
                    context.Use(self => ((cef_request_context_t*)self)->clear_scheme_handler_factories_fn(self));
                }
            }
            foreach (var reference in outstanding) { reference.Dispose(); }
        }
    }
}
