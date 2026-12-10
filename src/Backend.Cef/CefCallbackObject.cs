using Backend.Cef.Interop;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Backend.Cef
{
    internal static unsafe class CefCallbackObject
    {
        private struct Header
        {
            internal nint Root;
            internal int References;
        }

        private static int liveCount;
        internal static int LiveCount => Volatile.Read(ref liveCount);

        internal static nint Create<T>(object state) where T : unmanaged
        {
            int size = sizeof(T);
            if (size < sizeof(cef_base_ref_counted_t))
            {
                throw new ArgumentException("CEF callbacks require a ref-counted base.");
            }
            nint pointer = Marshal.AllocHGlobal(AlignedSize(size) + sizeof(Header));
            GCHandle root = default;
            try
            {
                *(T*)pointer = default;
                root = GCHandle.Alloc(state);
                var @base = (cef_base_ref_counted_t*)pointer;
                @base->size = (nuint)size;
                @base->add_ref = AddRefAddress;
                @base->release = ReleaseAddress;
                @base->has_one_ref = HasOneAddress;
                @base->has_at_least_one_ref = HasAnyAddress;
                *GetHeader(pointer) = new Header { Root = GCHandle.ToIntPtr(root), References = 1 };
                Interlocked.Increment(ref liveCount);
                return pointer;
            }
            catch
            {
                if (root.IsAllocated)
                {
                    root.Free();
                }
                Marshal.FreeHGlobal(pointer);
                throw;
            }
        }

        // CEF holds a reference on entry. This extra reference keeps the root alive through the call.
        internal static TResult Invoke<TState, TResult>(nint self, string name, long correlationId,
            Func<TState, TResult> action, TResult fallback) where TState : class
        {
            AddRef(self);
            try
            {
                var state = (TState)GCHandle.FromIntPtr(GetHeader(self)->Root).Target!;
                return action(state);
            }
            catch (Exception error)
            {
                Report(name, correlationId, error);
                return fallback;
            }
            finally
            {
                Release(self);
            }
        }

        internal static void Report(string callback, long correlationId, Exception error)
        {
            try
            {
                Trace.TraceError("CEF callback {0} id={1} pid={2} tid={3}: {4}", callback, correlationId,
                    CefThreads.ProcessId, CefThreads.ThreadId, error);
            }
            catch (Exception)
            {
                // A logging listener must never propagate an exception into CEF.
            }
        }

        private static Header* GetHeader(nint self) =>
            (Header*)((byte*)self + AlignedSize(checked((int)((cef_base_ref_counted_t*)self)->size)));

        private static int AlignedSize(int size) => checked((size + IntPtr.Size - 1) & -IntPtr.Size);

        private static void AddRef(nint self) => Interlocked.Increment(ref GetHeader(self)->References);

        private static int Release(nint self)
        {
            Header* header = GetHeader(self);
            if (Interlocked.Decrement(ref header->References) != 0)
            {
                return 0;
            }
            GCHandle root = GCHandle.FromIntPtr(header->Root);
            try
            {
                (root.Target as IDisposable)?.Dispose();
            }
            catch (Exception error)
            {
                Report("release", 0, error);
            }
            finally
            {
                root.Free();
                Marshal.FreeHGlobal(self);
                Interlocked.Decrement(ref liveCount);
            }
            return 1;
        }

        private static int HasOne(nint self) => Volatile.Read(ref GetHeader(self)->References) == 1 ? 1 : 0;
        private static int HasAny(nint self) => Volatile.Read(ref GetHeader(self)->References) > 0 ? 1 : 0;

#if NET8_0_OR_GREATER
#if CEF_WINDOWS
        private static nint AddRefAddress => (nint)(delegate* unmanaged[Stdcall]<nint, void>)&AddRefEntry;
        private static nint ReleaseAddress => (nint)(delegate* unmanaged[Stdcall]<nint, int>)&ReleaseEntry;
        private static nint HasOneAddress => (nint)(delegate* unmanaged[Stdcall]<nint, int>)&HasOneEntry;
        private static nint HasAnyAddress => (nint)(delegate* unmanaged[Stdcall]<nint, int>)&HasAnyEntry;
#else
        private static nint AddRefAddress => (nint)(delegate* unmanaged[Cdecl]<nint, void>)&AddRefEntry;
        private static nint ReleaseAddress => (nint)(delegate* unmanaged[Cdecl]<nint, int>)&ReleaseEntry;
        private static nint HasOneAddress => (nint)(delegate* unmanaged[Cdecl]<nint, int>)&HasOneEntry;
        private static nint HasAnyAddress => (nint)(delegate* unmanaged[Cdecl]<nint, int>)&HasAnyEntry;
#endif
#if CEF_WINDOWS
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
#endif
        private static void AddRefEntry(nint self) => AddRef(self);

#if CEF_WINDOWS
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
#endif
        private static int ReleaseEntry(nint self) => Release(self);

#if CEF_WINDOWS
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
#endif
        private static int HasOneEntry(nint self) => HasOne(self);

#if CEF_WINDOWS
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
#endif
        private static int HasAnyEntry(nint self) => HasAny(self);
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void AddReference(nint self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryReference(nint self);

        private static readonly AddReference AddRefEntry = AddRef;
        private static readonly QueryReference ReleaseEntry = Release;
        private static readonly QueryReference HasOneEntry = HasOne;
        private static readonly QueryReference HasAnyEntry = HasAny;
        private static readonly nint AddRefAddress = Marshal.GetFunctionPointerForDelegate(AddRefEntry);
        private static readonly nint ReleaseAddress = Marshal.GetFunctionPointerForDelegate(ReleaseEntry);
        private static readonly nint HasOneAddress = Marshal.GetFunctionPointerForDelegate(HasOneEntry);
        private static readonly nint HasAnyAddress = Marshal.GetFunctionPointerForDelegate(HasAnyEntry);
#endif
    }
}
