namespace CefSharp.Core
{
    public sealed class BrowserSettings : IBrowserSettings
    {
        public BrowserSettings() : this(false) { }

        public BrowserSettings(bool autoDispose) => AutoDispose = autoDispose;

        public string StandardFontFamily { get; set; } = string.Empty;
        public string FixedFontFamily { get; set; } = string.Empty;
        public string SerifFontFamily { get; set; } = string.Empty;
        public string SansSerifFontFamily { get; set; } = string.Empty;
        public string CursiveFontFamily { get; set; } = string.Empty;
        public string FantasyFontFamily { get; set; } = string.Empty;
        public string DefaultEncoding { get; set; } = string.Empty;
        public int DefaultFontSize { get; set; }
        public int DefaultFixedFontSize { get; set; }
        public int MinimumFontSize { get; set; }
        public int MinimumLogicalFontSize { get; set; }
        public CefState RemoteFonts { get; set; }
        public CefState Javascript { get; set; }
        public CefState JavascriptCloseWindows { get; set; }
        public CefState JavascriptAccessClipboard { get; set; }
        public CefState JavascriptDomPaste { get; set; }
        public CefState ImageLoading { get; set; }
        public CefState ImageShrinkStandaloneToFit { get; set; }
        public CefState TextAreaResize { get; set; }
        public CefState TabToLinks { get; set; }
        public CefState LocalStorage { get; set; }
        public CefState Databases { get; set; }
        public CefState WebGl { get; set; }
        public CefState ChromeStatusBubble { get; set; }
        public CefState ChromeZoomBubble { get; set; }
        public uint BackgroundColor { get; set; }
        public int WindowlessFrameRate { get; set; } = 30;
        public bool IsDisposed { get; private set; }
        public bool AutoDispose { get; }

        public IBrowserSettings UnWrap() => this;
        public void Dispose() => IsDisposed = true;
    }
}
