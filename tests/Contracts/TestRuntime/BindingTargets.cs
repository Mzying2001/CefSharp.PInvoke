using System;

namespace CefSharp.Core
{
    public static class Cef
    {
        public static string CefSharpVersion => "p1-test-runtime";
    }

    public sealed class RequestContext
    {
        public RequestContext(IRequestContextHandler handler)
        {
            bool disableDefaultHandling = false;
            handler.GetResourceRequestHandler(null, null, null, true, false, "p1-test-runtime", ref disableDefaultHandling);
            if (!disableDefaultHandling)
            {
                throw new InvalidOperationException("The handler did not update the by-reference argument.");
            }
        }
    }
}
