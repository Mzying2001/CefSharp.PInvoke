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
#if NETFRAMEWORK
    public
#else
    internal
#endif
    sealed unsafe partial class RequestContext : IRequestContext
    {
        private readonly CefContextReferences references;
        private readonly CefReference native;

#if NETFRAMEWORK
        public RequestContext() : this(new RequestContextSettings(), null) { }
        public RequestContext(IRequestContextHandler handler) : this(new RequestContextSettings(), handler) { }
        public RequestContext(RequestContextSettings settings) : this(settings, null) { }
        public RequestContext(RequestContextSettings settings, IRequestContextHandler? handler)
            : this(Cef.Session.ContextReferences, settings, handler) { }
        public RequestContext(IRequestContext other) : this(other, null) { }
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

        public IRequestContext UnWrap() => this;
        public bool IsDisposed => native.IsDisposed;
        public bool IsGlobal => native.Use(self => ((cef_request_context_t*)self)->is_global_fn(self) != 0);
        public string CachePath => native.Use(self => CefStrings.TakeUserFree(((cef_request_context_t*)self)->get_cache_path_fn(self)) ?? string.Empty);
        public bool IsSame(IRequestContext that) => Compare(that, sharing: false);
        public bool IsSharingWith(IRequestContext that) => Compare(that, sharing: true);

        private bool Compare(IRequestContext that, bool sharing) => native.Use(self =>
            Unwrap(that).native.Use(other =>
            {
                CefReference.AddRef(other);
                return (sharing ? ((cef_request_context_t*)self)->is_sharing_with_fn(self, other)
                    : ((cef_request_context_t*)self)->is_same_fn(self, other)) != 0;
            }));

        public ICookieManager? GetCookieManager(ICompletionCallback? callback) => native.Use(self =>
        {
            nint manager = ((cef_request_context_t*)self)->get_cookie_manager_fn(self, RuntimeCookieManager.Completion(callback));
            return manager != 0 ? new RuntimeCookieManager(references, manager) : null;
        });

        public bool ClearSchemeHandlerFactories() =>
            native.Use(self => ((cef_request_context_t*)self)->clear_scheme_handler_factories_fn(self) != 0);

        public void ClearCertificateExceptions(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_certificate_exceptions_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        public void ClearHttpAuthCredentials(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_http_auth_credentials_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        public void ClearHttpCache(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->clear_http_cache_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        public void CloseAllConnections(ICompletionCallback? callback) => native.Use(self =>
        {
            ((cef_request_context_t*)self)->close_all_connections_fn(self, RuntimeCookieManager.Completion(callback));
            return 0;
        });

        public bool RegisterSchemeHandlerFactory(string schemeName, string domainName, ISchemeHandlerFactory? factory) =>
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
        public bool HasPreference(string name) => throw new NotSupportedException();
        public object GetPreference(string name) => throw new NotSupportedException();
        public IDictionary<string, object> GetAllPreferences(bool includeDefaults) => throw new NotSupportedException();
        public bool CanSetPreference(string name) => throw new NotSupportedException();
        public bool SetPreference(string name, object value, out string errorMessage) => throw new NotSupportedException();
        public IRegistration AddPreferenceObserver(string name, IPreferenceObserver observer) => throw new NotSupportedException();
        public Task<ResolveCallbackResult> ResolveHostAsync(Uri origin) => throw new NotSupportedException();
        public object GetWebsiteSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType) => throw new NotSupportedException();
        public void SetWebsiteSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType, object value) => throw new NotSupportedException();
        public ContentSettingValues GetContentSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType) =>
            throw new NotSupportedException();
        public void SetContentSetting(string requestingUrl, string topLevelUrl, ContentSettingTypes contentType, ContentSettingValues value) =>
            throw new NotSupportedException();
        public void Dispose() => references.Release(native);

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

    public sealed class RequestContextSettings
    {
        public bool PersistSessionCookies { get; set; }
        public string CachePath { get; set; } = string.Empty;
        public string AcceptLanguageList { get; set; } = string.Empty;
        public string CookieableSchemesList { get; set; } = string.Empty;
        public bool CookieableSchemesExcludeDefaults { get; set; }
    }
}
