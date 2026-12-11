using System;

namespace CefSharp.Core
{
    public static class NativeMethodWrapper
    {
        public static unsafe void MemoryCopy(IntPtr destination, IntPtr source, int numberOfBytes)
        {
            if (numberOfBytes < 0) { throw new ArgumentOutOfRangeException(nameof(numberOfBytes)); }
            Buffer.MemoryCopy((void*)source, (void*)destination, numberOfBytes, numberOfBytes);
        }
    }
}
