using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;

namespace Backend.Cef
{
    internal sealed class CefDownloadCallbacks(
        Func<nint, string, string, bool> canDownload,
        Func<nint, nint, string, nint, bool> beforeDownload,
        Action<nint, nint, nint> updated,
        Action<int> closed)
    {
        internal Func<nint, string, string, bool> CanDownload { get; } = canDownload;
        internal Func<nint, nint, string, nint, bool> BeforeDownload { get; } = beforeDownload;
        internal Action<nint, nint, nint> Updated { get; } = updated;
        internal Action<int> Closed { get; } = closed;
    }

    internal static unsafe partial class CefClient
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint DownloadHandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int CanDownloadCallback(nint self, nint browser, nint url, nint method);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int BeforeDownloadCallback(nint self, nint browser, nint item, nint name, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void DownloadUpdatedCallback(nint self, nint browser, nint item, nint callback);

        private static readonly DownloadHandlerGetter GetDownloadHandler = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_download_handler", 0, state => ReturnHandler(state.Download), 0);
        private static readonly nint GetDownloadHandlerAddress = Marshal.GetFunctionPointerForDelegate(GetDownloadHandler);

        private static nint CreateDownloadHandler(CefDownloadCallbacks callbacks)
        {
            nint pointer = CefCallbackObject.Create<cef_download_handler_t>(callbacks);
            var handler = (cef_download_handler_t*)pointer;
            handler->can_download = Marshal.GetFunctionPointerForDelegate(CanDownload);
            handler->on_before_download = Marshal.GetFunctionPointerForDelegate(BeforeDownload);
            handler->on_download_updated = Marshal.GetFunctionPointerForDelegate(DownloadUpdated);
            return pointer;
        }

        private static readonly CanDownloadCallback CanDownload = (self, browser, url, method) =>
        {
            try
            {
                return Invoke(self, browser, "can_download", state =>
                    state.CanDownload(browser, CefStrings.Read((cef_string_utf16_t*)url),
                        CefStrings.Read((cef_string_utf16_t*)method)) ? 1 : 0);
            }
            finally { ReleaseRequestArguments(browser, 0, 0); }
        };

        private static readonly BeforeDownloadCallback BeforeDownload = (self, browser, item, name, callback) =>
        {
            try
            {
                return Invoke(self, browser, "on_before_download", state =>
                    state.BeforeDownload(browser, item, CefStrings.Read((cef_string_utf16_t*)name), callback) ? 1 : 0);
            }
            finally { ReleaseRequestArguments(browser, item, callback); }
        };

        private static readonly DownloadUpdatedCallback DownloadUpdated = (self, browser, item, callback) =>
        {
            try
            {
                Invoke(self, browser, "on_download_updated", state =>
                {
                    state.Updated(browser, item, callback);
                    return 0;
                });
            }
            finally { ReleaseRequestArguments(browser, item, callback); }
        };

        private static int Invoke(nint self, nint browser, string name, Func<CefDownloadCallbacks, int> callback) =>
            CefCallbackObject.Invoke<CefDownloadCallbacks, int>(self, name, browser, state =>
            {
                CefThreads.Require(cef_thread_id_t.TID_UI);
                return callback(state);
            }, 0);
    }
}
