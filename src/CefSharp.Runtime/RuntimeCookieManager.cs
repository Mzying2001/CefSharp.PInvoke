using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Enums;
using System;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeCookieManager(CefContextReferences references, nint owned) : ICookieManager
    {
        private readonly CefReference native = references.Own(owned);
        public bool IsDisposed => native.IsDisposed;
        public void Dispose() => references.Release(native);

        public bool SetCookie(string url, Cookie cookie, ISetCookieCallback? callback)
        {
            if (cookie == null) { throw new ArgumentNullException(nameof(cookie)); }
            return native.Use(self =>
            {
                string name = cookie.Name ?? string.Empty, value = cookie.Value ?? string.Empty;
                string domain = cookie.Domain ?? string.Empty, path = cookie.Path ?? string.Empty;
                var expires = cookie.Expires;
                fixed (char* urlText = url, nameText = name, valueText = value, domainText = domain, pathText = path)
                {
                    var nativeUrl = CefStrings.Borrow(urlText, url?.Length ?? 0);
                    var data = new cef_cookie_t
                    {
                        size = (nuint)sizeof(cef_cookie_t),
                        name = CefStrings.Borrow(nameText, name.Length),
                        value = CefStrings.Borrow(valueText, value.Length),
                        domain = CefStrings.Borrow(domainText, domain.Length),
                        path = CefStrings.Borrow(pathText, path.Length),
                        secure = cookie.Secure ? 1 : 0,
                        httponly = cookie.HttpOnly ? 1 : 0,
                        has_expires = expires.HasValue ? 1 : 0,
                        expires = new cef_basetime_t { val = expires?.ToFileTimeUtc() / 10 ?? 0 },
                        same_site = (cef_cookie_same_site_t)cookie.SameSite,
                        priority = (cef_cookie_priority_t)cookie.Priority
                    };
                    nint completion = 0;
                    if (callback != null)
                    {
                        completion = CefCallbackObject.Create<cef_set_cookie_callback_t>(callback);
                        ((cef_set_cookie_callback_t*)completion)->on_complete = Marshal.GetFunctionPointerForDelegate(SetCompleted);
                    }
                    return ((cef_cookie_manager_t*)self)->set_cookie_fn(self, (nint)(&nativeUrl), (nint)(&data), completion) != 0;
                }
            });
        }

        public bool DeleteCookies(string? url, string? name, IDeleteCookiesCallback? callback) => native.Use(self =>
        {
            fixed (char* urlText = url, nameText = name)
            {
                var nativeUrl = CefStrings.Borrow(urlText, url?.Length ?? 0);
                var nativeName = CefStrings.Borrow(nameText, name?.Length ?? 0);
                nint completion = 0;
                if (callback != null)
                {
                    completion = CefCallbackObject.Create<cef_delete_cookies_callback_t>(callback);
                    ((cef_delete_cookies_callback_t*)completion)->on_complete = Marshal.GetFunctionPointerForDelegate(DeleteCompleted);
                }
                return ((cef_cookie_manager_t*)self)->delete_cookies_fn(self, (nint)(&nativeUrl), (nint)(&nativeName), completion) != 0;
            }
        });

        public bool VisitAllCookies(ICookieVisitor visitor) => native.Use(self =>
            ((cef_cookie_manager_t*)self)->visit_all_cookies_fn(self, CreateVisitor(visitor)) != 0);

        public bool VisitUrlCookies(string url, bool includeHttpOnly, ICookieVisitor visitor) => native.Use(self =>
        {
            fixed (char* urlText = url)
            {
                var nativeUrl = CefStrings.Borrow(urlText, url?.Length ?? 0);
                return ((cef_cookie_manager_t*)self)->visit_url_cookies_fn(self, (nint)(&nativeUrl), includeHttpOnly ? 1 : 0,
                    CreateVisitor(visitor)) != 0;
            }
        });

        public bool FlushStore(ICompletionCallback? callback) => native.Use(self =>
            ((cef_cookie_manager_t*)self)->flush_store_fn(self, Completion(callback)) != 0);

        internal static nint Completion(ICompletionCallback? callback)
        {
            if (callback == null) { return 0; }
            nint pointer = CefCallbackObject.Create<cef_completion_callback_t>(callback);
            ((cef_completion_callback_t*)pointer)->on_complete = Marshal.GetFunctionPointerForDelegate(Completed);
            return pointer;
        }

        private static nint CreateVisitor(ICookieVisitor visitor)
        {
            if (visitor == null) { throw new ArgumentNullException(nameof(visitor)); }
            nint pointer = CefCallbackObject.Create<cef_cookie_visitor_t>(visitor);
            ((cef_cookie_visitor_t*)pointer)->visit = Marshal.GetFunctionPointerForDelegate(Visited);
            return pointer;
        }

        internal static Cookie ReadCookie(cef_cookie_t* cookie)
        {
            var value = new Cookie
            {
                Name = CefStrings.Read(&cookie->name),
                Value = CefStrings.Read(&cookie->value),
                Domain = CefStrings.Read(&cookie->domain),
                Path = CefStrings.Read(&cookie->path),
                Secure = cookie->secure != 0,
                HttpOnly = cookie->httponly != 0,
                Expires = cookie->has_expires != 0 ? DateTime.FromFileTimeUtc(checked(cookie->expires.val * 10)) : null,
                SameSite = (CookieSameSite)cookie->same_site,
                Priority = (CookiePriority)cookie->priority
            };
            value.SetCreationDate(cookie->creation.val);
            value.SetLastAccessDate(cookie->last_access.val);
            return value;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void CompletionCallback(nint self);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void CookieOperationCallback(nint self, int result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int VisitCallback(nint self, nint cookie, int count, int total, nint deleteCookie);

        private static readonly CompletionCallback Completed = self =>
            CefCallbackObject.Invoke<ICompletionCallback, int>(self, "cookie_completion", 0, callback =>
            {
                callback.OnComplete();
                return 0;
            }, 0);

        private static readonly CookieOperationCallback SetCompleted = (self, success) =>
            CefCallbackObject.Invoke<ISetCookieCallback, int>(self, "set_cookie", 0, callback =>
            {
                callback.OnComplete(success != 0);
                return 0;
            }, 0);

        private static readonly CookieOperationCallback DeleteCompleted = (self, count) =>
            CefCallbackObject.Invoke<IDeleteCookiesCallback, int>(self, "delete_cookies", 0, callback =>
            {
                callback.OnComplete(count);
                return 0;
            }, 0);

        private static readonly VisitCallback Visited = (self, cookie, count, total, deleteCookie) =>
            CefCallbackObject.Invoke<ICookieVisitor, int>(self, "visit_cookie", 0, visitor =>
            {
                bool delete = *(int*)deleteCookie != 0;
                bool proceed = visitor.Visit(ReadCookie((cef_cookie_t*)cookie), count, total, ref delete);
                *(int*)deleteCookie = delete ? 1 : 0;
                return proceed ? 1 : 0;
            }, 0);
    }
}
