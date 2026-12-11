using Backend.Cef.Interop;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Cef
{
    internal static unsafe class CefThreads
    {
        internal static readonly int ProcessId = GetProcessId();

        internal static ulong ThreadId =>
#if CEF_WINDOWS
            GetCurrentThreadId();
#elif CEF_LINUX
            (ulong)gettid();
#else
            pthread_threadid_np(0, out ulong identifier) == 0 ? identifier : 0;
#endif

        private static int GetProcessId()
        {
            using var process = Process.GetCurrentProcess();
            return process.Id;
        }

        internal static void Require(cef_thread_id_t thread)
        {
            if (NativeMethods.cef_currently_on(thread) == 0)
            {
                throw new InvalidOperationException($"CEF thread {thread} required. PID {ProcessId}, TID {ThreadId}.");
            }
        }

        internal static Task Post(cef_thread_id_t thread, Action action, CancellationToken cancellationToken = default)
        {
            CefLibrary.Export("cef_post_task");
            return Post(thread, action, NativeMethods.cef_post_task, cancellationToken);
        }

        internal static Task Post(cef_thread_id_t thread, Action action, Func<cef_thread_id_t, nint, int> post,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = new Work(action, cancellationToken);
            nint pointer = CefCallbackObject.Create<cef_task_t>(state);
            ((cef_task_t*)pointer)->execute = ExecuteAddress;
            // The C API takes this reference even when it rejects the task.
            if (post(thread, pointer) == 0)
            {
                state.Reject();
            }
            return state.Completion.Task;
        }

        private sealed class Work : IDisposable
        {
            private readonly Action action;
            private readonly CancellationToken token;
            private int state;
            internal readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            internal Work(Action action, CancellationToken token)
            {
                this.action = action ?? throw new ArgumentNullException(nameof(action));
                this.token = token;
            }

            internal void Run()
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                {
                    return;
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    action();
                    Completion.TrySetResult(true);
                }
                catch (OperationCanceledException error) when (error.CancellationToken == token && token.IsCancellationRequested)
                {
                    Completion.TrySetCanceled();
                }
                catch (Exception error)
                {
                    CefCallbackObject.Report("execute", 0, error);
                    Completion.TrySetException(error);
                }
            }

            internal void Reject() => Completion.TrySetException(new InvalidOperationException("CEF rejected a posted task."));

            public void Dispose()
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) == 0)
                {
                    Reject();
                }
            }
        }

        private static void Execute(nint self) => CefCallbackObject.Invoke<Work, int>(self, "execute", 0, work =>
        {
            work.Run();
            return 0;
        }, 0);

#if NET8_0_OR_GREATER
#if CEF_WINDOWS
        private static nint ExecuteAddress => (nint)(delegate* unmanaged[Stdcall]<nint, void>)&ExecuteEntry;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        private static nint ExecuteAddress => (nint)(delegate* unmanaged[Cdecl]<nint, void>)&ExecuteEntry;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
#endif
        private static void ExecuteEntry(nint self) => Execute(self);
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ExecuteCallback(nint self);
        private static readonly ExecuteCallback ExecuteEntry = Execute;
        private static readonly nint ExecuteAddress = Marshal.GetFunctionPointerForDelegate(ExecuteEntry);
#endif

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetCurrentThreadId();

        [DllImport("libc", ExactSpelling = true)]
        private static extern int gettid();

        [DllImport("/usr/lib/libSystem.B.dylib", ExactSpelling = true)]
        private static extern int pthread_threadid_np(nint thread, out ulong identifier);
    }
}
