using CefSharp;

namespace FrozenPlugin
{
    public static class BrowserCheck
    {
        public static bool Check(IWebBrowser browser) => browser.IsBrowserInitialized;
    }
}
