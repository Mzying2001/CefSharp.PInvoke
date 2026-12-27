using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Cef.Tests
{
    internal static unsafe partial class Program
    {
        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern nint probe_create_browser();

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int probe_total_browser_refs();

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void probe_invalidate_frame();

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int probe_close_requests();

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void probe_before_close(nint client);

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void probe_paint(nint renderHandler, int invalid, nint buffer = 0);

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int probe_run_task(cef_thread_id_t thread, nint task);

        private static void CheckLifetime()
        {
            nint browser = probe_create_browser();
            using (var owned = CefBrowser.Retain(browser))
            {
                using var frame = owned.GetMainFrame() ?? throw new InvalidOperationException("Missing fixture frame.");
                probe_invalidate_frame();
                Require(!frame.TryGetIdentifier(out _), "An invalidated frame stayed operable.");
                frame.Dispose();
                owned.Dispose();
            }
            Require(probe_total_browser_refs() == 3, "Browser or frame reference was released the wrong number of times.");

            using var opened = new ManualResetEventSlim();
            using var leave = new ManualResetEventSlim();
            CefPaintFrame? paintFrame = null;
            int paintCount = 0;
            int initialRoots = CefCallbackObject.LiveCount;
            using var client = CefClient.Create(_ => { }, _ => { }, 1, 1, frame =>
            {
                paintFrame = frame;
                Interlocked.Increment(ref paintCount);
                opened.Set();
                Require(leave.Wait(TimeSpan.FromSeconds(10)), "Timed out releasing the in-flight paint.");
                throw new InvalidOperationException("Expected test handler failure.");
            });

            nint render = client.Use(pointer =>
            {
                var table = (cef_client_t*)pointer;
                Require(table->@base.size == (nuint)sizeof(cef_client_t), "Wrong CEF client base size.");
                return table->get_render_handler_fn(pointer);
            });

            probe_paint(render, 1);
            Require(paintCount == 0, "An invalid buffer was delivered to the handler.");
            var running = Task.Run(() => probe_paint(render, 0));
            try
            {
                Require(opened.Wait(TimeSpan.FromSeconds(10)), "Native code did not enter the paint callback.");
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                client.Dispose();
                CefReference.Release(render);
                Require(CefCallbackObject.LiveCount == initialRoots + 1, "The callback did not hold its own live root.");
            }
            finally
            {
                leave.Set();
            }
            running.GetAwaiter().GetResult();
            Require(CefCallbackObject.LiveCount == initialRoots, "CEF callback roots leaked after the final release.");
            Require(paintFrame != null && paintFrame.Pixels.SequenceEqual(new byte[] { 1, 2, 3, 4 }) &&
                paintFrame.DirtyRects.Length == 1 && paintFrame.DirtyRects[0].width == 1,
                "Paint data did not survive the callback.");
            Require(probe_total_browser_refs() == 3, "The paint callback did not consume its browser reference.");

            CheckBorrowedPaint();
#if CEF_WINDOWS
            CheckTexture();
#endif
            CheckShutdown(browser);
            CheckTaskDispatch();
        }

#if CEF_WINDOWS
        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void probe_texture(nint renderHandler, nint texture);

        private static void CheckTexture()
        {
            int roots = CefCallbackObject.LiveCount;
            int delivered = 0;
            var callbacks = new CefPageCallbacks
            {
                AcceleratedPaint = (id, popup, dirty, handle, format) =>
                {
                    if (id == 73 && popup && dirty.Length == 1 && dirty[0].x == 2 && dirty[0].height == 5 &&
                        handle == 123 && format == 1) { delivered++; }
                }
            };
            using (var client = CefClient.Create(_ => { }, _ => { }, 1, 1, scaleFactor: 1, page: callbacks))
            {
                nint render = client.Use(pointer => ((cef_client_t*)pointer)->get_render_handler_fn(pointer));
                try { probe_texture(render, 123); }
                finally { CefReference.Release(render); }
            }
            Require(delivered == 1 && probe_total_browser_refs() == 3 && CefCallbackObject.LiveCount == roots,
                "Accelerated paint lost the borrowed handle or leaked the browser.");
        }
#endif

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern void probe_keyboard(nint renderHandler);

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int probe_ime_range(nint renderHandler);

        private static void CheckBorrowedPaint()
        {
            int roots = CefCallbackObject.LiveCount;
            int calls = 0;
            byte* storage = stackalloc byte[4];
            nint buffer = (nint)storage;
            bool matched = false;
            bool keyboard = false;
            cef_rect_t[]? composition = null;
            var page = new CefPageCallbacks
            {
                VirtualKeyboard = (id, mode) => keyboard = id == 73 && mode == cef_text_input_mode_t.CEF_TEXT_INPUT_MODE_EMAIL
            };
            using (var client = CefClient.Create(_ => { }, _ => { }, 1, 1, borrowedPaint: (browserId, popup, dirty, pixels, width, height) =>
            {
                calls++;
                matched = browserId == 73 && pixels == buffer && !popup && width == 1 && height == 1 &&
                    dirty.Length == 1 && dirty[0].width == 1 && Marshal.ReadByte(pixels) == 1;
            }, imeRangeChanged: (browserId, start, end, bounds) =>
            {
                if (browserId == 73 && start == 3 && end == 5) { composition = bounds; }
            }, page: page))
            {
                nint render = client.Use(pointer => ((cef_client_t*)pointer)->get_render_handler_fn(pointer));
                try
                {
                    Require(probe_ime_range(render) == 1 && composition is { Length: 2 } &&
                        composition[0].x == 2 && composition[1].width == 8, "IME range or copied bounds mismatch.");
                    probe_keyboard(render);
                    Require(keyboard, "Virtual keyboard browser or input mode mismatch.");
                    probe_paint(render, 1, buffer);
                    probe_paint(render, 0, buffer);
                }
                finally { CefReference.Release(render); }
            }
            Require(calls == 1 && matched && Marshal.ReadByte(buffer) == 0, "Expected the fixture browser ID and original buffer during valid paint only.");
            Require(probe_total_browser_refs() == 3 && CefCallbackObject.LiveCount == roots, "Borrowed paint leaked a reference.");
        }

        private static void CheckTaskDispatch()
        {
            int calls = 0;
            int initialRoots = CefCallbackObject.LiveCount;
            CefThreads.Post(cef_thread_id_t.TID_RENDERER, () => calls++, probe_run_task).GetAwaiter().GetResult();
            using var cancellation = new CancellationTokenSource();
            var canceled = CefThreads.Post(cef_thread_id_t.TID_RENDERER, () => calls++, (thread, task) =>
            {
                cancellation.Cancel();
                return probe_run_task(thread, task);
            }, cancellation.Token);
            var rejected = CefThreads.Post(cef_thread_id_t.TID_IO, () => calls++, probe_run_task);
            Require(calls == 1 && canceled.IsCanceled && rejected.IsFaulted && rejected.Exception != null &&
                CefCallbackObject.LiveCount == initialRoots, "Task posting did not complete once or release the task root.");
        }

        private static void CheckShutdown(nint browser)
        {
            using var dispatcher = new BlockingCollection<Action>();
            CefReference? client = null;
            var order = new ConcurrentQueue<string>();
            ulong owner = CefThreads.ThreadId;
            int initialRoots = CefCallbackObject.LiveCount;
            var shutdown = new CefShutdown(action => Task.Run(action), action => dispatcher.Add(action),
                () =>
                {
                    client!.Dispose();
                    order.Enqueue("release");
                },
                () =>
                {
                    Require(CefThreads.ThreadId == owner, "Shutdown ran on the wrong OS thread.");
                    order.Enqueue("shutdown");
                }, () => new[] { 4242 });
            client = CefClient.Create(shutdown.BrowserOpened, shutdown.BrowserClosed, 1, 1);
            using (client)
            {
                shutdown.BrowserOpened(browser);
                Task stopping = Task.Run(() => shutdown.StopAsync(TimeSpan.FromSeconds(10)));
                Require(SpinWait.SpinUntil(() => probe_close_requests() == 1, TimeSpan.FromSeconds(5)),
                    "Shutdown did not request browser closure.");
                try
                {
                    shutdown.StopAsync(TimeSpan.FromMilliseconds(20)).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Shutdown completed before OnBeforeClose.");
                }
                catch (TimeoutException error)
                {
                    Require(error.Message.Contains("browsers 1") && error.Message.Contains("4242"),
                        "Timeout diagnostic omitted the active browser or helper PID.");
                }
                Require(probe_close_requests() == 1 && dispatcher.Count == 0, "Shutdown did not wait for the close callback.");
                order.Enqueue("close");
                client.Use(pointer =>
                {
                    probe_before_close(pointer);
                    return 0;
                });
                Require(dispatcher.TryTake(out var finish, TimeSpan.FromSeconds(10)), "Shutdown was not dispatched.");
                finish!();
                stopping.GetAwaiter().GetResult();
            }
            Require(order.SequenceEqual(new[] { "close", "release", "shutdown" }) &&
                CefCallbackObject.LiveCount == initialRoots && probe_total_browser_refs() == 3,
                "Shutdown did not balance references or preserve the callback order.");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
