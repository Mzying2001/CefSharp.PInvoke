using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Callback;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeResourceHandler(IResourceHandler resource) : IDisposable
    {
        private readonly IResourceHandler handler = resource;
        private Action? cancelPending;
        private Request? request;
        private int cancelled;

        internal static nint Create(IResourceHandler? handler)
        {
            if (handler == null) { return 0; }
            if (handler.GetType() == typeof(ByteArrayResourceHandler))
            {
                var bytes = (ByteArrayResourceHandler)handler;
                handler = new ResourceHandler(bytes.MimeType, new MemoryStream(bytes.Data, writable: false), autoDisposeStream: true);
            }
            else if (handler.GetType() == typeof(FileResourceHandler))
            {
                var file = (FileResourceHandler)handler;
                try
                {
                    handler = new ResourceHandler(file.MimeType, File.OpenRead(file.FilePath), autoDisposeStream: true);
                }
                catch (IOException error)
                {
                    CefCallbackObject.Report("open_resource_file", 0, error);
                    return 0;
                }
            }
            nint pointer = CefCallbackObject.Create<cef_resource_handler_t>(new RuntimeResourceHandler(handler));
            var native = (cef_resource_handler_t*)pointer;
            native->open = Marshal.GetFunctionPointerForDelegate(Open);
            native->process_request = Marshal.GetFunctionPointerForDelegate(Process);
            native->get_response_headers = Marshal.GetFunctionPointerForDelegate(Headers);
            native->skip = Marshal.GetFunctionPointerForDelegate(Skip);
            native->read = Marshal.GetFunctionPointerForDelegate(Read);
            native->read_response = Marshal.GetFunctionPointerForDelegate(ReadResponse);
            native->cancel = Marshal.GetFunctionPointerForDelegate(Cancel);
            return pointer;
        }

        private bool Track(Action cancel)
        {
            Interlocked.Exchange(ref cancelPending, cancel)?.Invoke();
            if (Volatile.Read(ref cancelled) == 0) { return true; }
            cancel();
            return false;
        }

        private void ReleasePending()
        {
            Interlocked.Exchange(ref cancelPending, null)?.Invoke();
            Interlocked.Exchange(ref request, null)?.Dispose();
        }

        public void Dispose()
        {
            Volatile.Write(ref cancelled, 1);
            ReleasePending();
            handler.Dispose();
        }

        private int OpenRequest(nint nativeRequest, nint handle, nint callback)
        {
            var current = new Request(nativeRequest);
            Interlocked.Exchange(ref request, current)?.Dispose();
            var continuation = new RequestContinuation(callback);
            if (!Track(continuation.Dispose)) { current.Dispose(); return 0; }
            try
            {
                if (handle == 0)
                {
#pragma warning disable CS0618 // CEF still calls ProcessRequest when Open selects the legacy path.
                    if (handler.ProcessRequest(current, continuation)) { return 1; }
#pragma warning restore CS0618
                    continuation.Dispose();
                    return 0;
                }
                bool handled = *(int*)handle != 0;
                bool accepted = handler.Open(current, out handled, continuation);
                *(int*)handle = handled ? 1 : 0;
                if (!accepted || handled) { continuation.Dispose(); }
                return accepted ? 1 : 0;
            }
            catch
            {
                continuation.Dispose();
                if (handle != 0) { *(int*)handle = 1; }
                throw;
            }
        }

        private int ReadData(nint buffer, int capacity, nint actual, nint callback, bool legacy)
        {
            var operation = new ReadOperation(buffer, capacity, callback, legacy);
            if (!Track(operation.Retire)) { return 0; }
            try
            {
#pragma warning disable CS0618 // ReadResponse is the fallback signaled by IResourceHandler.Read.
                bool accepted = legacy ? handler.ReadResponse(operation.Stream, out int bytes, operation) :
                    handler.Read(operation.Stream, out bytes, operation);
#pragma warning restore CS0618
                return operation.Return(accepted, bytes, (int*)actual);
            }
            catch
            {
                operation.Retire();
                *(int*)actual = -2; // ERR_FAILED
                throw;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int OpenCallback(nint self, nint request, nint handle, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ProcessCallback(nint self, nint request, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void HeadersCallback(nint self, nint response, nint length, nint redirect);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int SkipCallback(nint self, long amount, nint skipped, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ReadCallback(nint self, nint data, int capacity, nint bytes, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void CancelCallback(nint self);

        private static readonly OpenCallback Open = OpenResource;
        private static readonly ProcessCallback Process = (self, request, callback) => OpenResource(self, request, 0, callback);

        private static int OpenResource(nint self, nint request, nint handle, nint callback)
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceHandler, int>(self, "open_resource", 0,
                    state => state.OpenRequest(request, handle, callback), 0);
            }
            finally
            {
                CefReference.Release(callback);
                CefReference.Release(request);
            }
        }

        private static readonly HeadersCallback Headers = (self, response, length, redirect) =>
        {
            try
            {
                CefCallbackObject.Invoke<RuntimeResourceHandler, int>(self, "resource_response_headers", 0, state =>
                {
                    using var result = new RuntimeResponse(response);
                    try
                    {
                        state.handler.GetResponseHeaders(result, out long size, out string url);
                        *(long*)length = size;
                        if (!string.IsNullOrEmpty(url)) { CefStrings.CopyTo(url, (cef_string_utf16_t*)redirect); }
                    }
                    catch
                    {
                        result.ErrorCode = (CefErrorCode)(-2);
                        throw;
                    }
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(response); }
        };

        private static readonly SkipCallback Skip = (self, amount, skipped, callback) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceHandler, int>(self, "skip_resource", 0, state =>
                {
                    *(long*)skipped = -2;
                    var next = new SkipOperation(callback, amount);
                    if (!state.Track(next.Dispose)) { return 0; }
                    try
                    {
                        bool accepted = state.handler.Skip(amount, out long bytes, next);
                        if (bytes > amount) { throw new InvalidOperationException("Resource handler skipped more bytes than requested."); }
                        *(long*)skipped = bytes;
                        if (!accepted || bytes != 0) { next.Dispose(); }
                        return accepted ? 1 : 0;
                    }
                    catch
                    {
                        next.Dispose();
                        throw;
                    }
                }, 0);
            }
            finally { CefReference.Release(callback); }
        };

        private static readonly ReadCallback Read = (self, data, capacity, bytes, callback) =>
            ReadResource(self, data, capacity, bytes, callback, legacy: false);
        private static readonly ReadCallback ReadResponse = (self, data, capacity, bytes, callback) =>
            ReadResource(self, data, capacity, bytes, callback, legacy: true);

        private static int ReadResource(nint self, nint data, int capacity, nint bytes, nint callback, bool legacy)
        {
            try
            {
                *(int*)bytes = -2;
                return CefCallbackObject.Invoke<RuntimeResourceHandler, int>(self, "read_resource", 0,
                    state => state.ReadData(data, capacity, bytes, callback, legacy), 0);
            }
            finally { CefReference.Release(callback); }
        }

        private static readonly CancelCallback Cancel = self =>
            CefCallbackObject.Invoke<RuntimeResourceHandler, int>(self, "cancel_resource", 0, state =>
            {
                if (Interlocked.Exchange(ref state.cancelled, 1) == 0)
                {
                    state.ReleasePending();
                    state.handler.Cancel();
                }
                return 0;
            }, 0);

        private sealed class SkipOperation(nint borrowed, long maximum) : IResourceSkipCallback
        {
            private CefReference? native = CefReference.Retain(borrowed);
            public bool IsDisposed => Volatile.Read(ref native) == null;

            public void Continue(long bytesSkipped)
            {
                if (bytesSkipped > maximum) { bytesSkipped = -2; }
                using var reference = Interlocked.Exchange(ref native, null);
                ObjectDisposedException.ThrowIf(reference == null, this);
                reference.Use(pointer =>
                {
                    ((cef_resource_skip_callback_t*)pointer)->cont_fn(pointer, bytesSkipped);
                    return 0;
                });
            }

            public void Dispose() => Interlocked.Exchange(ref native, null)?.Dispose();
        }

        private sealed class ReadOperation : IResourceReadCallback, ICallback
        {
            private readonly object gate = new object();
            private readonly byte[] buffer;
            private readonly nint target;
            private readonly bool legacy;
            private CefReference? native;
            private bool retired;
            private bool deferred;
            private int? queued;

            internal ReadOperation(nint target, int capacity, nint callback, bool legacy)
            {
                this.target = target;
                this.legacy = legacy;
                buffer = new byte[capacity];
                Stream = new MemoryStream(buffer, 0, capacity, writable: true);
                native = CefReference.Retain(callback);
            }

            internal Stream Stream { get; }
            public bool IsDisposed { get { lock (gate) { return native == null || queued.HasValue; } } }
            public void Continue() => Continue(0);
            public void Cancel() => Continue(-3); // ERR_ABORTED

            public void Continue(int bytesRead)
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(queued.HasValue, this);
                    // Cancellation may retire a deferred buffer before its first completion.
                    if (native == null) { return; }
                    queued = bytesRead > buffer.Length ? -2 : bytesRead;
                    if (deferred) { Post(); }
                }
            }

            internal int Return(bool accepted, int bytes, int* actual)
            {
                lock (gate)
                {
                    if (retired)
                    {
                        *actual = -3;
                        return 0;
                    }
                    if (bytes > buffer.Length) { throw new InvalidOperationException("Resource handler exceeded the CEF read buffer."); }
                    *actual = bytes;
                    if (accepted && bytes == 0)
                    {
                        if (native == null)
                        {
                            *actual = -3;
                            Retire();
                            return 0;
                        }
                        deferred = true;
                        if (queued.HasValue) { Post(); }
                        return 1;
                    }
                    if (accepted && bytes > 0) { Marshal.Copy(buffer, 0, target, bytes); }
                    Retire();
                    return accepted ? 1 : 0;
                }
            }

            // CEF cancels on the IO thread. Serialize the deferred copy with cancellation,
            // and let the consumer write only to managed memory while CEF owns the destination.
            private void Post()
            {
                _ = CefThreads.Post(cef_thread_id_t.TID_IO, Complete).ContinueWith(task =>
                {
                    Retire();
                    CefCallbackObject.Report("continue_resource_read", 0, task.Exception!);
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }

            private void Complete()
            {
                CefReference? reference;
                int bytes;
                lock (gate)
                {
                    reference = native;
                    if (reference == null) { return; }
                    bytes = queued!.Value;
                    if (bytes > 0 && !legacy) { Marshal.Copy(buffer, 0, target, bytes); }
                    native = null;
                    retired = true;
                    Stream.Dispose();
                }
                using (reference)
                {
                    reference.Use(pointer =>
                    {
                        if (!legacy) { ((cef_resource_read_callback_t*)pointer)->cont_fn(pointer, bytes); }
                        else if (bytes < 0) { ((cef_callback_t*)pointer)->cancel_fn(pointer); }
                        else { ((cef_callback_t*)pointer)->cont_fn(pointer); }
                        return 0;
                    });
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    // A synchronous handler can dispose its callback while it is still writing.
                    // After Continue, the posted IO task owns the remaining reference.
                    if (queued.HasValue) { return; }
                    native?.Dispose();
                    native = null;
                    if (deferred) { Retire(); }
                }
            }

            internal void Retire()
            {
                lock (gate)
                {
                    retired = true;
                    native?.Dispose();
                    native = null;
                    Stream.Dispose();
                }
            }
        }
    }
}
