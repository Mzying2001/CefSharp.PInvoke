using CefSharp.RenderProcess;
using System;

namespace CefSharp.PInvoke.Hosting
{
    /// <summary>Entry point for a custom managed CEF subprocess.</summary>
    public static class RendererProcess
    {
        /// <summary>Run from a dedicated managed helper before starting application code.
        /// Browser, frame and V8 context arguments are scoped to the renderer callback.
        /// Native sandbox helpers do not load managed handlers.</summary>
        public static int Run(IRenderProcessHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            return Core.RuntimeV8Context.Run(handler);
        }
    }
}
