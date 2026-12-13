using System;
using System.IO;

namespace CefSharp.PInvoke.Demos
{
    internal static class BrowserNavigation
    {
        internal static string HomeAddress =>
            new Uri(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Pages", "Home.html")).AbsoluteUri;

        internal static bool TryGetAddress(string input, out Uri address)
        {
            var text = input.Trim();
            var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0 || text.IndexOfAny(new[] { '/', '?', '#' }) < schemeEnd)
            {
                text = "https://" + text;
            }
            return Uri.TryCreate(text, UriKind.Absolute, out address)
                && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp || address.IsFile);
        }
    }
}
