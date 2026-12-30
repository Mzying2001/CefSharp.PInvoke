namespace CefSharp.BrowserSubprocess
{
    /// <summary>Provides the reflection entry point expected by SelfHost.Main.</summary>
    public sealed class BrowserSubprocessExecutable
    {
        /// <summary>Runs the current CEF child process and returns its exit code.</summary>
        public static int MainSelfHost(string[] args)
        {
            // CEF reads the child role from the process command line.
            return Cef.ExecuteProcess();
        }
    }
}
