using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Platform
{
    internal readonly record struct ScreenshotClip(double X, double Y, double Width, double Height, double Scale);

    // All native registration operations run on the browser UI thread.
    internal sealed unsafe class CefScreenshotRequest
    {
        private readonly TaskCompletionSource<byte[]> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CefBrowser? browser;
        private CefReference? registration;
        private int messageId;

        internal Task<byte[]> Result => completion.Task;

        internal void Start(CefBrowser target, string format, int? quality, ScreenshotClip? clip)
        {
            browser = target;
            target.Closed += BrowserClosed;
            try
            {
                target.UseHost(host =>
                {
                    using var observer = CefReference.Take(CefCallbackObject.Create<cef_dev_tools_message_observer_t>(this));
                    registration = observer.Use(pointer =>
                    {
                        var callbacks = (cef_dev_tools_message_observer_t*)pointer;
#if CEF_WINDOWS
                        callbacks->on_dev_tools_method_result =
                            (nint)(delegate* unmanaged[Stdcall]<nint, nint, int, int, nint, nuint, void>)&OnResult;
                        callbacks->on_dev_tools_agent_detached = (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&OnDetached;
#else
                        callbacks->on_dev_tools_method_result =
                            (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, nint, nuint, void>)&OnResult;
                        callbacks->on_dev_tools_agent_detached = (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnDetached;
#endif
                        CefReference.AddRef(pointer);
                        nint registered = ((cef_browser_host_t*)host)->add_dev_tools_message_observer_fn(host, pointer);
                        return registered != 0 ? CefReference.Take(registered) :
                            throw new InvalidOperationException("CEF did not register the screenshot observer.");
                    });
                    using var arguments = CefReference.Take(NativeMethods.cef_dictionary_value_create());
                    messageId = arguments.Use(pointer => Execute(host, pointer, format, quality, clip));
                    if (messageId == 0)
                    {
                        throw new InvalidOperationException("CEF did not submit Page.captureScreenshot.");
                    }
                    return 0;
                });
            }
            catch
            {
                Detach();
                throw;
            }
        }

        private static int Execute(nint host, nint args, string format, int? quality, ScreenshotClip? clip)
        {
            fixed (char* formatText = format)
            {
                var value = CefStrings.Borrow(formatText, format.Length);
                nint address = (nint)(&value);
                Set(args, "format", (dictionary, key) => dictionary->set_string_fn(args, key, address));
            }
            Set(args, "fromSurface", (dictionary, key) => dictionary->set_bool_fn(args, key, 1));
            if (quality is int encodingQuality)
            {
                Set(args, "quality", (dictionary, key) => dictionary->set_int_fn(args, key, encodingQuality));
            }
            if (clip is ScreenshotClip bounds)
            {
                using var clipValue = CefReference.Take(NativeMethods.cef_dictionary_value_create());
                clipValue.Use(pointer =>
                {
                    SetDouble(pointer, "x", bounds.X);
                    SetDouble(pointer, "y", bounds.Y);
                    SetDouble(pointer, "width", bounds.Width);
                    SetDouble(pointer, "height", bounds.Height);
                    SetDouble(pointer, "scale", bounds.Scale);
                    Set(args, "clip", (dictionary, key) =>
                    {
                        CefReference.AddRef(pointer);
                        return dictionary->set_dictionary_fn(args, key, pointer);
                    });
                    return 0;
                });
            }
            const string method = "Page.captureScreenshot";
            fixed (char* text = method)
            {
                var name = CefStrings.Borrow(text, method.Length);
                CefReference.AddRef(args);
                return ((cef_browser_host_t*)host)->execute_dev_tools_method_fn(host, 0, (nint)(&name), args);
            }
        }

        private delegate int WriteArgument(cef_dictionary_value_t* dictionary, nint key);

        private static void Set(nint args, string key, WriteArgument write)
        {
            fixed (char* text = key)
            {
                var name = CefStrings.Borrow(text, key.Length);
                if (write((cef_dictionary_value_t*)args, (nint)(&name)) == 0)
                {
                    throw new InvalidOperationException($"CEF did not set screenshot argument '{key}'.");
                }
            }
        }

        private static void SetDouble(nint args, string key, double value) =>
            Set(args, key, (dictionary, name) => dictionary->set_double_fn(args, name, value));

        private void Detach()
        {
            if (browser != null)
            {
                browser.Closed -= BrowserClosed;
                browser = null;
            }
            registration?.Dispose();
            registration = null;
        }

        internal void Cancel()
        {
            Detach();
            completion.TrySetCanceled();
        }

        private void BrowserClosed() => Cancel();

        private void Complete(int id, int success, ReadOnlySpan<byte> payload)
        {
            if (id != messageId || registration == null)
            {
                return;
            }
            try
            {
                if (success == 0)
                {
                    throw new InvalidOperationException($"Page.captureScreenshot failed: {Encoding.UTF8.GetString(payload)}");
                }
                var reader = new Utf8JsonReader(payload);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("data"u8) && reader.Read())
                    {
                        completion.TrySetResult(reader.GetBytesFromBase64());
                        return;
                    }
                }
                throw new InvalidDataException("The DevTools screenshot response has no data.");
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
            finally
            {
                Detach();
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnResult(nint self, nint browser, int id, int success, nint result, nuint length)
        {
            try
            {
                CefCallbackObject.Invoke<CefScreenshotRequest, int>(self, "on_dev_tools_method_result", id, request =>
                {
                    request.Complete(id, success, new ReadOnlySpan<byte>((void*)result, checked((int)length)));
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnDetached(nint self, nint browser)
        {
            try
            {
                CefCallbackObject.Invoke<CefScreenshotRequest, int>(self, "on_dev_tools_agent_detached", browser, request =>
                {
                    if (request.browser?.IsClosing == true)
                    {
                        request.Cancel();
                    }
                    else
                    {
                        request.Detach();
                        request.completion.TrySetException(new InvalidOperationException("The DevTools agent detached before the screenshot returned."));
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }
    }
}
