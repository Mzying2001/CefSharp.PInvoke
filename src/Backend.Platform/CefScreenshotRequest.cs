using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal readonly record struct ScreenshotClip(double X, double Y, double Width, double Height, double Scale);

    // All native registration operations run on the browser UI thread.
    internal sealed unsafe class CefScreenshotRequest(CancellationToken cancellationToken)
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
                    registration = CefDevTools.Register(host, OnResult, OnDetached);
                    using var arguments = CefReference.Take(NativeMethods.cef_dictionary_value_create());
                    arguments.Use(pointer =>
                    {
                        SetArguments(pointer, format, quality, clip);
                        return 0;
                    });
                    messageId = target.NextDevToolsMessageId();
                    if (CefDevTools.Execute(host, messageId, "Page.captureScreenshot", arguments) != messageId)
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

        private static void SetArguments(nint args, string format, int? quality, ScreenshotClip? clip)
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

        private void Complete(int id, bool success, ReadOnlySpan<byte> payload)
        {
            if (id != messageId || registration == null)
            {
                return;
            }
            try
            {
                // The DevTools callback can run before the posted cancellation reaches the UI thread.
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }
                if (!success)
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

        private void OnResult(int id, bool success, nint payload, int length) =>
            Complete(id, success, new ReadOnlySpan<byte>((void*)payload, length));

        private void OnDetached()
        {
            if (browser?.IsClosing == true)
            {
                Cancel();
            }
            else
            {
                Detach();
                completion.TrySetException(new InvalidOperationException("The DevTools agent detached before the screenshot returned."));
            }
        }
    }
}
