using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Callback;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    /// <summary>Manages a CEF request context for browser storage, cookies and scheme handlers.</summary>
#if !PORTABLE_OFFSCREEN
    public
#else
    internal
#endif
    unsafe partial class RequestContext : IRequestContext
    {
        private readonly CefContextReferences references;
        private readonly CefReference native;

#if !PORTABLE_OFFSCREEN
        /// <summary>Creates a request context with default settings.</summary>
        public RequestContext() : this(new RequestContextSettings(), null) { }

        /// <summary>Creates a request context with default settings and a handler.</summary>
        /// <param name="handler">The handler for request context callbacks.</param>
        public RequestContext(IRequestContextHandler handler) : this(new RequestContextSettings(), handler) { }

        /// <summary>Creates a request context with the supplied settings.</summary>
        /// <param name="settings">The storage, language and cookie settings for the context.</param>
        public RequestContext(RequestContextSettings settings) : this(settings, null) { }

        /// <summary>Creates a request context with the supplied settings and an optional handler.</summary>
        /// <param name="settings">The storage, language and cookie settings for the context.</param>
        /// <param name="handler">The optional handler for request context callbacks.</param>
        public RequestContext(RequestContextSettings settings, IRequestContextHandler? handler)
            : this(Cef.Session.ContextReferences, settings, handler) { }

        /// <summary>Creates a context that shares storage with an existing context.</summary>
        /// <param name="other">The existing P/Invoke request context whose storage will be shared.</param>
        public RequestContext(IRequestContext other) : this(other, null) { }

        /// <summary>Creates a context that shares storage with an existing context and can receive its own callbacks.</summary>
        /// <param name="other">The existing P/Invoke request context whose storage will be shared.</param>
        /// <param name="handler">The optional handler for the new context.</param>
        public RequestContext(IRequestContext other, IRequestContextHandler? handler)
            : this(Cef.Session.ContextReferences, other, handler) { }
#endif

        internal RequestContext(CefContextReferences references, RequestContextSettings settings, IRequestContextHandler? handler)
            : this(references, Create(references, settings, handler)) { }

        internal RequestContext(CefContextReferences references, IRequestContext other, IRequestContextHandler? handler)
            : this(references, CreateShared(references, other, handler)) { }

        internal RequestContext(CefContextReferences references, nint owned)
        {
            this.references = references;
            native = references.Own(owned);
        }

        internal static RequestContext? Global(CefContextReferences references)
        {
            nint context = NativeMethods.cef_request_context_get_global_context();
            return context != 0 ? new RequestContext(references, context) : null;
        }

        internal static CefReference? Acquire(IRequestContext? context) =>
            context == null ? null : Unwrap(context).native.Use(CefReference.Retain);

        private static RequestContext Unwrap(IRequestContext context) =>
            context.UnWrap() as RequestContext ?? throw new ArgumentException("Expected a CEF P/Invoke request context.", nameof(context));

        /// <summary>Returns the underlying request context.</summary>
        /// <returns>This instance.</returns>
        public virtual IRequestContext UnWrap() => this;

        /// <summary>Gets whether this wrapper has released its native request context reference.</summary>
        public bool IsDisposed => native.IsDisposed;

        /// <summary>Gets whether this is the process-wide global request context.</summary>
        public virtual bool IsGlobal => native.Use(self => ((cef_request_context_t*)self)->is_global_fn(self) != 0);

        /// <summary>Gets the cache directory, or an empty string when the context has no disk cache.</summary>
        public virtual string CachePath => native.Use(self => CefStrings.TakeUserFree(((cef_request_context_t*)self)->get_cache_path_fn(self)) ?? string.Empty);

        /// <summary>Checks whether two wrappers refer to the same native request context.</summary>
        /// <param name="that">The context to compare.</param>
        /// <returns><see langword="true"/> if both wrappers refer to the same context.</returns>
        public virtual bool IsSame(IRequestContext that) => Compare(that, sharing: false);

        /// <summary>Checks whether two request contexts share storage.</summary>
        /// <param name="that">The context to compare.</param>
        /// <returns><see langword="true"/> if the contexts share storage.</returns>
        public virtual bool IsSharingWith(IRequestContext that) => Compare(that, sharing: true);

        private bool Compare(IRequestContext that, bool sharing) => native.Use(self =>
            Unwrap(that).native.Use(other =>
            {
                CefReference.AddRef(other);
                return (sharing ? ((cef_request_context_t*)self)->is_sharing_with_fn(self, other)
                    : ((cef_request_context_t*)self)->is_same_fn(self, other)) != 0;
            }));

        /// <summary>Gets the cookie manager for this request context.</summary>
        /// <param name="callback">An optional callback invoked when the cookie manager is ready.</param>
        /// <returns>The cookie manager, or <see langword="null"/> if it is unavailable.</returns>
        public virtual ICookieManager? GetCookieManager(ICompletionCallback? callback) => native.Use(self =>
        {
            nint manager = ((cef_request_context_t*)self)->get_cookie_manager_fn(self, RuntimeCookieManager.Completion(callback));
            return manager != 0 ? new RuntimeCookieManager(references, manager) : null;
        });

        /// <summary>Removes all scheme handler factories from this context.</summary>
        /// <returns><see langword="true"/> if CEF cleared the factories.</returns>
        public virtual bool ClearSchemeHandlerFactories() =>
            native.Use(self => ((cef_request_context_t*)self)->clear_scheme_handler_factories_fn(self) != 0);

        /// <summary>Forgets certificate exceptions stored by this context.</summary>
        /// <param name="callback">An optional callback invoked when the operation completes.</param>
        public virtual void ClearCertificateExceptions(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_certificate_exceptions_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        /// <summary>Forgets cached HTTP authentication credentials in this context.</summary>
        /// <param name="callback">An optional callback invoked when the operation completes.</param>
        public virtual void ClearHttpAuthCredentials(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_http_auth_credentials_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        /// <summary>Clears cached HTTP responses in this context.</summary>
        /// <param name="callback">An optional callback invoked when the operation completes.</param>
        public virtual void ClearHttpCache(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_http_cache_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        /// <summary>Closes network connections associated with this context.</summary>
        /// <param name="callback">An optional callback invoked when the operation completes.</param>
        public virtual void CloseAllConnections(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->close_all_connections_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        /// <summary>Registers or removes a factory that can serve requests for a scheme and domain.</summary>
        /// <param name="schemeName">The URL scheme to handle.</param>
        /// <param name="domainName">The domain to match, or an empty string to match all domains for the scheme.</param>
        /// <param name="factory">The factory to register, or <see langword="null"/> to remove the matching registration.</param>
        /// <returns><see langword="true"/> if CEF accepted the change.</returns>
        public virtual bool RegisterSchemeHandlerFactory(string schemeName, string domainName, ISchemeHandlerFactory? factory) =>
            native.Use(self => MessageHeaders.WithString(schemeName, scheme => MessageHeaders.WithString(domainName, domain =>
                references.RegisterSchemeFactory(self,
                    () => ((cef_request_context_t*)self)->register_scheme_handler_factory_fn(self, scheme, domain, CreateSchemeFactory(factory)) != 0))));

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint SchemeFactoryCallback(nint self, nint browser, nint frame, nint scheme, nint request);

        private static nint CreateSchemeFactory(ISchemeHandlerFactory? factory)
        {
            if (factory == null) { return 0; }
            nint pointer = CefCallbackObject.Create<cef_scheme_handler_factory_t>(factory);
            ((cef_scheme_handler_factory_t*)pointer)->create = Marshal.GetFunctionPointerForDelegate(SchemeFactory);
            return pointer;
        }

        private static readonly SchemeFactoryCallback SchemeFactory = (self, browser, frame, scheme, request) =>
        {
            try
            {
                return CefCallbackObject.Invoke<ISchemeHandlerFactory, nint>(self, "create_scheme_resource", browser, factory =>
                {
                    using var args = new RequestCallbackArguments(browser, frame, request);
                    return RuntimeResourceHandler.Create(factory.Create(args.Browser, args.Frame,
                        CefStrings.Read((cef_string_utf16_t*)scheme), args.Request));
                }, 0);
            }
            finally { CefClient.ReleaseRequestArguments(browser, frame, request); }
        };

        /// <summary>Checks a named preference through the CefSharp compatibility interface.</summary>
        /// <param name="name">The preference name.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual bool HasPreference(string name) => throw new NotSupportedException();

        /// <summary>Reads a named preference through the CefSharp compatibility interface.</summary>
        /// <param name="name">The preference name.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual object GetPreference(string name) => throw new NotSupportedException();

        /// <summary>Reads the context preferences through the CefSharp compatibility interface.</summary>
        /// <param name="includeDefaults">Whether to include preferences with default values.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual IDictionary<string, object> GetAllPreferences(bool includeDefaults) => throw new NotSupportedException();

        /// <summary>Checks whether a named preference is writable through the CefSharp compatibility interface.</summary>
        /// <param name="name">The preference name.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual bool CanSetPreference(string name) => throw new NotSupportedException();

        /// <summary>Sets a named preference through the CefSharp compatibility interface.</summary>
        /// <param name="name">The preference name.</param>
        /// <param name="value">The requested preference value.</param>
        /// <param name="errorMessage">The output slot for an error message.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual bool SetPreference(string name, object value, out string errorMessage) => throw new NotSupportedException();

        /// <summary>Registers for preference changes through the CefSharp compatibility interface.</summary>
        /// <param name="name">The preference name.</param>
        /// <param name="observer">The observer that would receive preference changes.</param>
        /// <returns>No registration is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement request context preferences.</exception>
        public virtual IRegistration AddPreferenceObserver(string name, IPreferenceObserver observer) => throw new NotSupportedException();

        /// <summary>Resolves an origin through the CefSharp compatibility interface.</summary>
        /// <param name="origin">The origin whose host would be resolved.</param>
        /// <returns>No task is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement host resolution through the request context.</exception>
        public virtual Task<ResolveCallbackResult> ResolveHostAsync(Uri origin) => throw new NotSupportedException();

        /// <summary>Reads a website setting through the CefSharp compatibility interface.</summary>
        /// <param name="requestingUrl">The URL of the requesting page.</param>
        /// <param name="topLevelUrl">The URL of the top-level page.</param>
        /// <param name="contentType">The category of setting.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement website settings.</exception>
        public virtual object GetWebsiteSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType) => throw new NotSupportedException();

        /// <summary>Sets a website setting through the CefSharp compatibility interface.</summary>
        /// <param name="requestingUrl">The URL of the requesting page.</param>
        /// <param name="topLevelUrl">The URL of the top-level page.</param>
        /// <param name="contentType">The category of setting.</param>
        /// <param name="value">The requested website setting value.</param>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement website settings.</exception>
        public virtual void SetWebsiteSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType, object value) => throw new NotSupportedException();

        /// <summary>Reads a content setting through the CefSharp compatibility interface.</summary>
        /// <param name="requestingUrl">The URL of the requesting page.</param>
        /// <param name="topLevelUrl">The URL of the top-level page.</param>
        /// <param name="contentType">The category of setting.</param>
        /// <returns>No value is returned.</returns>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement content settings.</exception>
        public virtual ContentSettingValues GetContentSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType) =>
            throw new NotSupportedException();

        /// <summary>Sets a content setting through the CefSharp compatibility interface.</summary>
        /// <param name="requestingUrl">The URL of the requesting page.</param>
        /// <param name="topLevelUrl">The URL of the top-level page.</param>
        /// <param name="contentType">The category of setting.</param>
        /// <param name="value">The requested content setting value.</param>
        /// <exception cref="NotSupportedException">The P/Invoke runtime does not implement content settings.</exception>
        public virtual void SetContentSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType, ContentSettingValues value) =>
            throw new NotSupportedException();

        /// <summary>Releases this wrapper's reference to the CEF request context.</summary>
        public void Dispose()
        {
            Dispose(true);
            System.GC.SuppressFinalize(this);
        }

        /// <summary>Releases resources held by this wrapper.</summary>
        /// <param name="disposing">Whether disposal was explicitly requested.</param>
        protected virtual void Dispose(bool disposing) => references.Release(native);

        private static nint Create(CefContextReferences references, RequestContextSettings settings, IRequestContextHandler? handler)
        {
            if (settings == null) { throw new ArgumentNullException(nameof(settings)); }
            string cachePath = settings.CachePath ?? string.Empty;
            string languageList = settings.AcceptLanguageList ?? string.Empty;
            string schemeList = settings.CookieableSchemesList ?? string.Empty;
            fixed (char* cache = cachePath, languages = languageList, schemes = schemeList)
            {
                var value = new cef_request_context_settings_t
                {
                    size = (nuint)sizeof(cef_request_context_settings_t),
                    cache_path = CefStrings.Borrow(cache, cachePath.Length),
                    accept_language_list = CefStrings.Borrow(languages, languageList.Length),
                    cookieable_schemes_list = CefStrings.Borrow(schemes, schemeList.Length),
                    cookieable_schemes_exclude_defaults = settings.CookieableSchemesExcludeDefaults ? 1 : 0,
                    persist_session_cookies = settings.PersistSessionCookies ? 1 : 0
                };
                return Require(NativeMethods.cef_request_context_create_context((nint)(&value), CreateHandler(references, handler)));
            }
        }

        private static nint CreateShared(CefContextReferences references, IRequestContext other, IRequestContextHandler? handler)
        {
            if (other == null) { throw new ArgumentNullException(nameof(other)); }
            return Unwrap(other).native.Use(self =>
            {
                nint nativeHandler = CreateHandler(references, handler);
                CefReference.AddRef(self);
                return Require(NativeMethods.cef_request_context_cef_create_context_shared(self, nativeHandler));
            });
        }

        private static nint Require(nint context) =>
            context != 0 ? context : throw new InvalidOperationException("CEF could not create the request context.");

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void InitializedCallback(nint self, nint context);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint ResourceCallback(nint self, nint browser, nint frame, nint request, int navigation, int download,
            nint initiator, nint disableDefault);
        private static readonly InitializedCallback Initialized = OnInitialized;
        private static readonly ResourceCallback Resource = SelectResource;

        private sealed class HandlerState(CefContextReferences references, IRequestContextHandler handler)
        {
            internal CefContextReferences References { get; } = references;
            internal IRequestContextHandler Handler { get; } = handler;
        }

        private static nint CreateHandler(CefContextReferences references, IRequestContextHandler? handler)
        {
            if (handler == null) { return 0; }
            nint pointer = CefCallbackObject.Create<cef_request_context_handler_t>(new HandlerState(references, handler));
            var nativeHandler = (cef_request_context_handler_t*)pointer;
            nativeHandler->on_request_context_initialized = Marshal.GetFunctionPointerForDelegate(Initialized);
            nativeHandler->get_resource_request_handler = Marshal.GetFunctionPointerForDelegate(Resource);
            return pointer;
        }

        private static void OnInitialized(nint self, nint context)
        {
            try
            {
                CefCallbackObject.Invoke<HandlerState, int>(self, "on_request_context_initialized", 0, state =>
                {
                    CefReference.AddRef(context);
                    using var initialized = new RequestContext(state.References, context);
                    state.Handler.OnRequestContextInitialized(initialized);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(context); }
        }

        private static nint SelectResource(nint self, nint browser, nint frame, nint request, int navigation, int download,
            nint initiator, nint disableDefault)
        {
            try
            {
                return CefCallbackObject.Invoke<HandlerState, nint>(self, "request_context_resource_handler", browser, state =>
                {
                    using var args = new RequestCallbackArguments(browser, frame, request);
                    bool disable = *(int*)disableDefault != 0;
                    var handler = state.Handler.GetResourceRequestHandler(args.Browser, args.Frame, args.Request,
                        navigation != 0, download != 0, CefStrings.Read((cef_string_utf16_t*)initiator), ref disable);
                    *(int*)disableDefault = disable ? 1 : 0;
                    return RuntimeResourceRequest.Create(null, handler);
                }, 0);
            }
            finally { CefClient.ReleaseRequestArguments(browser, frame, request); }
        }
    }

    /// <summary>Configures storage, cookies and accepted languages for a newly created request context.</summary>
    public sealed class RequestContextSettings
    {
        /// <summary>Gets or sets whether to save session cookies when the context uses a disk cache.</summary>
        public bool PersistSessionCookies { get; set; }

        /// <summary>Gets or sets the disk cache directory. An empty path configures in-memory storage.</summary>
        public string CachePath { get; set; } = string.Empty;

        /// <summary>Gets or sets the comma-separated language tags used in the Accept-Language header.</summary>
        public string AcceptLanguageList { get; set; } = string.Empty;

        /// <summary>Gets or sets the comma-separated URL schemes that can use cookies in this context.</summary>
        public string CookieableSchemesList { get; set; } = string.Empty;

        /// <summary>Gets or sets whether to exclude the default cookieable schemes from the configured list.</summary>
        public bool CookieableSchemesExcludeDefaults { get; set; }
    }
}
