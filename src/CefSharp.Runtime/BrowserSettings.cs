namespace CefSharp.Core
{
    /// <summary>Holds CefSharp-compatible settings for an individual browser.</summary>
    /// <remarks>The Windows P/Invoke adapter applies <see cref="BackgroundColor"/>, <see cref="WindowlessFrameRate"/>, <see cref="Javascript"/> and <see cref="WebGl"/> to CEF. Other rendering preferences are retained for API compatibility.</remarks>
    public sealed class BrowserSettings : IBrowserSettings
    {
        /// <summary>Creates browser settings with automatic disposal disabled.</summary>
        public BrowserSettings() : this(false) { }

        /// <summary>Creates browser settings with the requested disposal preference.</summary>
        /// <param name="autoDispose">The value exposed through <see cref="AutoDispose"/>.</param>
        public BrowserSettings(bool autoDispose) => AutoDispose = autoDispose;

        /// <summary>Gets or sets the default font family.</summary>
        public string StandardFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the default monospace font family.</summary>
        public string FixedFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the font family for serif text.</summary>
        public string SerifFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the font family for sans-serif text.</summary>
        public string SansSerifFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the font family for cursive text.</summary>
        public string CursiveFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the font family for fantasy text.</summary>
        public string FantasyFontFamily { get; set; } = string.Empty;

        /// <summary>Gets or sets the fallback character encoding.</summary>
        public string DefaultEncoding { get; set; } = string.Empty;

        /// <summary>Gets or sets the default proportional font size in pixels.</summary>
        public int DefaultFontSize { get; set; }

        /// <summary>Gets or sets the default monospace font size in pixels.</summary>
        public int DefaultFixedFontSize { get; set; }

        /// <summary>Gets or sets the minimum font size in pixels.</summary>
        public int MinimumFontSize { get; set; }

        /// <summary>Gets or sets the minimum logical font size in pixels.</summary>
        public int MinimumLogicalFontSize { get; set; }

        /// <summary>Gets or sets whether pages can use fonts fetched from remote URLs.</summary>
        public CefState RemoteFonts { get; set; }

        /// <summary>Gets or sets whether pages can execute JavaScript.</summary>
        public CefState Javascript { get; set; }

        /// <summary>Gets or sets whether scripts can close browser windows.</summary>
        public CefState JavascriptCloseWindows { get; set; }

        /// <summary>Gets or sets whether scripts can access the clipboard.</summary>
        public CefState JavascriptAccessClipboard { get; set; }

        /// <summary>Gets or sets whether scripts can paste through DOM commands.</summary>
        public CefState JavascriptDomPaste { get; set; }

        /// <summary>Gets or sets whether pages load images.</summary>
        public CefState ImageLoading { get; set; }

        /// <summary>Gets or sets whether an image opened on its own shrinks to fit the viewport.</summary>
        public CefState ImageShrinkStandaloneToFit { get; set; }

        /// <summary>Gets or sets whether users can resize text areas.</summary>
        public CefState TextAreaResize { get; set; }

        /// <summary>Gets or sets whether pressing Tab moves focus to links.</summary>
        public CefState TabToLinks { get; set; }

        /// <summary>Gets or sets whether pages can use local storage.</summary>
        public CefState LocalStorage { get; set; }

        /// <summary>Gets or sets whether pages can use browser databases.</summary>
        public CefState Databases { get; set; }

        /// <summary>Gets or sets whether pages can use WebGL.</summary>
        public CefState WebGl { get; set; }

        /// <summary>Gets or sets whether Chrome displays a status bubble.</summary>
        public CefState ChromeStatusBubble { get; set; }

        /// <summary>Gets or sets whether Chrome displays a zoom bubble.</summary>
        public CefState ChromeZoomBubble { get; set; }

        /// <summary>Gets or sets the browser background color as a packed ARGB value.</summary>
        public uint BackgroundColor { get; set; }

        /// <summary>Gets or sets the maximum frame rate for windowless rendering in frames per second. The default is 30.</summary>
        public int WindowlessFrameRate { get; set; } = 30;

        /// <summary>Gets whether these settings have been disposed.</summary>
        public bool IsDisposed { get; private set; }

        /// <summary>Gets the automatic disposal preference for consumers of these settings.</summary>
        public bool AutoDispose { get; }

        /// <summary>Returns the underlying browser settings.</summary>
        /// <returns>This instance.</returns>
        public IBrowserSettings UnWrap() => this;

        /// <summary>Marks these browser settings as disposed.</summary>
        public void Dispose() => IsDisposed = true;
    }
}
