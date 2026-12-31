using CefSharp.RenderProcess;
using System;
using System.Collections.Generic;

namespace CefSharp.BrowserSubprocess
{
    /// <summary>Runs managed CEF child processes for SelfHost and custom renderer callbacks.</summary>
    public sealed class BrowserSubprocessExecutable
    {
        /// <summary>Runs a managed CEF child with the default renderer.</summary>
        public int Main(IEnumerable<string> args) => Main(args, null);

        /// <summary>Runs a managed CEF child with optional renderer callbacks.</summary>
        /// <remarks>CEF reads the child role from the process command line. Pass the helper's original arguments.</remarks>
        public int Main(IEnumerable<string> args, IRenderProcessHandler handler)
        {
            ArgumentNullException.ThrowIfNull(args);
            return Core.RuntimeV8Context.Run(handler);
        }

        /// <summary>Runs the current CEF child process and returns its exit code.</summary>
        public static int MainSelfHost(string[] args)
        {
            // CEF reads the child role from the process command line.
            return Cef.ExecuteProcess();
        }
    }
}
