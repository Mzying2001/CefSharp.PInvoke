using System;

namespace CefSharp.Core
{
    public static class Cef
    {
        public static string CefSharpVersion => "binding-test-runtime";
    }

    public sealed class RequestContext
    {
        public RequestContext(IRequestContextHandler handler)
        {
            bool disableDefaultHandling = false;
            handler.GetResourceRequestHandler(null, null, null, true, false, "binding-test-runtime", ref disableDefaultHandling);
            if (!disableDefaultHandling)
            {
                throw new InvalidOperationException("The handler did not update the by-reference argument.");
            }
        }
    }
}
