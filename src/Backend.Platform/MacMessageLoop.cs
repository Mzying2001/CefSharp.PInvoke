using Backend.Cef.Interop;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed unsafe partial class MacMessageLoop : IDisposable
    {
        private const string AppKit = "Backend.AppKit";
        private const int FallbackMilliseconds = 33;
        private readonly object gate = new();
        private readonly ConcurrentQueue<Action> actions = new();
        private readonly GCHandle root;
        private readonly Timer timer;
        private nint source;
        private long deadline = long.MaxValue;
        private bool active;
        private bool pumping;
        private bool reentrant;
        [ThreadStatic]
        private static MacMessageLoop? current;
        internal static MacMessageLoop? Current => current;
        internal int WorkCalls { get; private set; }

        private MacMessageLoop()
        {
            timer = new Timer(_ => Wake());
            root = GCHandle.Alloc(this);
            try
            {
                source = CreateSource(&Tick, GCHandle.ToIntPtr(root));
                if (source == 0)
                {
                    throw new InvalidOperationException("The macOS CEF host requires a CefAppProtocol application on the AppKit main thread.");
                }
            }
            catch
            {
                root.Free();
                timer.Dispose();
                throw;
            }
        }

        internal static MacMessageLoop Create()
        {
            if (current != null) { throw new InvalidOperationException("The AppKit loop is already running."); }
            return current = new MacMessageLoop();
        }

        internal static void Run(Func<MacMessageLoop, Task> application)
        {
            using var loop = Create();
            Task run = application(loop);
            _ = run.ContinueWith(_ => loop.Quit(), TaskScheduler.Default);
            loop.Run();
            run.GetAwaiter().GetResult();
        }

        internal void Run() => RunApplication();

        internal void Quit() => Dispatch(StopApplication);

        internal void DoWork()
        {
            if (pumping) { return; }
            lock (gate) { deadline = Environment.TickCount64; }
            Perform();
        }

        internal void Dispatch(Action action)
        {
            actions.Enqueue(action);
            Wake();
        }

        internal void Start()
        {
            active = true;
            Schedule(0);
        }

        internal void Pause() => active = false;

        internal void RunNestedLoop(TimeSpan duration) => RunModalMode(duration.TotalSeconds);

        internal void Schedule(long delay)
        {
            long due = Environment.TickCount64 + Math.Clamp(delay, 0, FallbackMilliseconds);
            lock (gate)
            {
                if (source != 0 && due < deadline)
                {
                    deadline = due;
                    WakeSource(source);
                }
            }
        }

        private void Wake()
        {
            lock (gate)
            {
                if (source != 0) { WakeSource(source); }
            }
        }

        private void Perform()
        {
            // A nested AppKit loop can invoke this callback during CEF work. Wake the source again after CEF returns.
            if (pumping)
            {
                reentrant = true;
                return;
            }
            int scheduled = actions.Count;
            while (scheduled-- > 0 && actions.TryDequeue(out Action? action)) { action(); }
            if (!active) { return; }

            bool workDue;
            lock (gate)
            {
                workDue = deadline <= Environment.TickCount64;
                if (workDue) { deadline = long.MaxValue; }
            }
            try
            {
                if (workDue)
                {
                    pumping = true;
                    WorkCalls++;
                    NativeMethods.cef_do_message_loop_work();
                }
            }
            finally
            {
                pumping = false;
                if (reentrant)
                {
                    reentrant = false;
                    Wake();
                }
            }

            lock (gate)
            {
                long now = Environment.TickCount64;
                deadline = Math.Min(deadline, now + FallbackMilliseconds);
                timer.Change(Math.Max(1, deadline - now), Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            current = null;
            timer.Dispose();
            lock (gate)
            {
                ReleaseSource(source);
                source = 0;
            }
            root.Free();
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void Tick(nint info)
        {
            try
            {
                ((MacMessageLoop)GCHandle.FromIntPtr(info).Target!).Perform();
            }
            catch (Exception error)
            {
                Trace.TraceError("AppKit message loop failed. {0}", error);
                Environment.FailFast("AppKit message loop failed.", error);
            }
        }

        [LibraryImport(AppKit, EntryPoint = "CefSharpShowSource", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void ShowSource(string source, int length);

        [LibraryImport(AppKit, EntryPoint = "CefSharpCreateRunLoopSource")]
        private static partial nint CreateSource(delegate* unmanaged[Cdecl]<nint, void> callback, nint info);
        [LibraryImport(AppKit, EntryPoint = "CefSharpWakeRunLoop")]
        private static partial void WakeSource(nint source);
        [LibraryImport(AppKit, EntryPoint = "CefSharpReleaseRunLoopSource")]
        private static partial void ReleaseSource(nint source);
        [LibraryImport(AppKit, EntryPoint = "CefSharpRunApplication")]
        private static partial void RunApplication();
        [LibraryImport(AppKit, EntryPoint = "CefSharpStopApplication")]
        private static partial void StopApplication();
        [LibraryImport(AppKit, EntryPoint = "CefSharpRunModalMode")]
        private static partial void RunModalMode(double seconds);
    }
}
