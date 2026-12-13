using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace CefSharp.Core
{
    public static class Cef
    {
        private static readonly object Gate = new();
        private static readonly HashSet<IDisposable> Disposables = new();
        private static Dispatcher? owner;
        private static WindowsBrowserSession? session;
        private static bool stopping;

        public static string CefSharpVersion => typeof(Cef).Assembly.GetName().Version.ToString();
        public static string CefVersion => "r" + NativeMethods.CefVersion;
        public static string CefCommitHash => NativeMethods.CefCommit;
        public static int ApiVersion => NativeMethods.ApiVersion;
        public static string ApiHashPlatform => NativeMethods.ApiHash;
        public static bool? IsInitialized { get; private set; }
        public static bool IsShutdown { get; private set; }
        public static TaskFactory UIThreadTaskFactory { get; } = new(new CefTaskScheduler());
        internal static WindowsBrowserSession Session => session ?? throw new InvalidOperationException("CEF is not initialized.");

        public static IRequestContext? GetGlobalRequestContext() =>
            session is { } active ? RequestContext.Global(active.ContextReferences) : null;

        public static ICookieManager? GetGlobalCookieManager(ICompletionCallback? callback)
        {
            using var context = GetGlobalRequestContext();
            return context?.GetCookieManager(callback);
        }

        public static bool ClearSchemeHandlerFactories()
        {
            using var context = GetGlobalRequestContext();
            return context?.ClearSchemeHandlerFactories() == true;
        }

        public static bool Initialize(CefSettingsBase settings) => Initialize(settings, true);

        public static unsafe bool Initialize(CefSettingsBase settings, bool performDependencyCheck)
        {
            if (settings == null) { throw new ArgumentNullException(nameof(settings)); }
            if (!settings.MultiThreadedMessageLoop || settings.ExternalMessagePump)
            {
                throw new NotSupportedException("The Windows Runtime requires CEF's multithreaded message loop.");
            }
            lock (Gate)
            {
                if (owner != null) { throw new InvalidOperationException("CEF initialization has already been attempted."); }
                var dispatcher = Dispatcher.CurrentDispatcher;
                string installation = CefSettingsBase.InstallationDirectory;
                nint sandbox = WindowsSandbox.GetInfo();
                if (sandbox != 0 && settings.CefCommandLineArgs.ContainsKey("no-sandbox"))
                {
                    throw new InvalidOperationException("The production host requires the CEF sandbox.");
                }
                string helper = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, settings.BrowserSubprocessPath));
                if (sandbox != 0)
                {
                    string executable = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
                    if (!string.Equals(helper, executable, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"The Windows sandbox requires '{executable}' as the subprocess, got '{helper}'.");
                    }
                    helper = executable + ".cef";
                }
                if (performDependencyCheck || sandbox != 0)
                {
                    CefDeployment.Check(installation, helper);
                }
                owner = dispatcher;
                var native = new cef_settings_t
                {
                    no_sandbox = sandbox == 0 ? 1 : 0, multi_threaded_message_loop = 1,
                    windowless_rendering_enabled = settings.WindowlessRenderingEnabled ? 1 : 0,
                    command_line_args_disabled = settings.CommandLineArgsDisabled ? 1 : 0,
                    persist_session_cookies = settings.PersistSessionCookies ? 1 : 0,
                    background_color = settings.BackgroundColor,
                    uncaught_exception_stack_size = settings.UncaughtExceptionStackSize,
                    remote_debugging_port = settings.RemoteDebuggingPort,
                    log_severity = (cef_log_severity_t)settings.LogSeverity
                };
                try
                {
                    CefLibrary.Load(installation);
                    if (sandbox == 0) { Copy(helper, &native.browser_subprocess_path); }
                    Copy(settings.RootCachePath, &native.root_cache_path);
                    Copy(settings.CachePath, &native.cache_path);
                    Copy(settings.LogFile, &native.log_file);
                    Copy(settings.Locale, &native.locale);
                    Copy(ResolveDirectory(installation, settings.ResourcesDirPath), &native.resources_dir_path);
                    Copy(ResolveDirectory(installation, settings.LocalesDirPath, "locales"), &native.locales_dir_path);
                    session = WindowsBrowserSession.Initialize(installation, ref native,
                        action => dispatcher.BeginInvoke(DispatcherPriority.Send, action), new Dictionary<string, string?>(settings.CefCommandLineArgs), sandbox);
                    IsInitialized = true;
                    CefThread.Initialize(UIThreadTaskFactory, () => CurrentlyOnThread(CefThreadIds.TID_UI));
                    Observe(NotifyContextInitializedAsync(session));
                    return true;
                }
                catch
                {
                    IsInitialized = false;
                    throw;
                }
                finally
                {
                    Clear(&native.browser_subprocess_path);
                    Clear(&native.root_cache_path);
                    Clear(&native.cache_path);
                    Clear(&native.log_file);
                    Clear(&native.locale);
                    Clear(&native.resources_dir_path);
                    Clear(&native.locales_dir_path);
                }
            }
        }

        public static bool CurrentlyOnThread(CefThreadIds threadId) =>
            IsInitialized == true && !IsShutdown && NativeMethods.cef_currently_on((cef_thread_id_t)threadId) != 0;

        public static bool PostAction(CefThreadIds threadId, Action action)
        {
            if (IsInitialized != true || IsShutdown) { return false; }
            var posted = CefThreads.Post((cef_thread_id_t)threadId, action);
            Observe(posted);
            return !posted.IsFaulted;
        }

        public static void AddDisposable(IDisposable item)
        {
            lock (Gate) { Disposables.Add(item); }
        }

        public static void RemoveDisposable(IDisposable item)
        {
            lock (Gate) { Disposables.Remove(item); }
        }

        public static void EnableWaitForBrowsersToClose()
        {
            lock (Gate)
            {
                if (owner != null) { throw new InvalidOperationException("Enable browser tracking before Cef.Initialize."); }
                if (!(BrowserRefCounter.Instance is BrowserRefCounter)) { BrowserRefCounter.Instance = new BrowserRefCounter(); }
            }
        }

        public static void WaitForBrowsersToClose() => WaitForBrowsersToClose(500);

        public static void WaitForBrowsersToClose(int timeoutInMiliseconds)
        {
            PreShutdown();
            BrowserRefCounter.Instance.WaitForBrowsersToClose(timeoutInMiliseconds);
            // The facade allows CEF a final cleanup interval after the last close callback.
            Thread.Sleep(50);
        }

        public static void PreShutdown()
        {
            IDisposable[] items;
            lock (Gate)
            {
                items = new IDisposable[Disposables.Count];
                Disposables.CopyTo(items);
            }
            foreach (var item in items) { item.Dispose(); }
        }

        public static void Shutdown()
        {
            if (session == null || IsShutdown || stopping) { return; }
            var dispatcher = owner!;
            dispatcher.VerifyAccess();
            stopping = true;
            try
            {
                PreShutdown();
                var stop = session.StopAsync(TimeSpan.FromSeconds(30));
                if (!stop.IsCompleted)
                {
                    var frame = new DispatcherFrame();
                    _ = stop.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                }
                stop.GetAwaiter().GetResult();
                IsShutdown = true;
                Trace.TraceInformation("Stopping CefSharp task dispatch.");
                CefThread.Shutdown();
                session = null;
                Trace.TraceInformation("CEF Shutdown on native thread {0}; callback roots: {1}.", CefThreads.ThreadId, CefCallbackObject.LiveCount);
            }
            finally { stopping = false; }
        }

        public static void ShutdownWithoutChecks() => Shutdown();

        internal static void Observe(Task task) => _ = task.ContinueWith(
            completed => Trace.TraceError("CEF operation failed: {0}", completed.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        private static async Task NotifyContextInitializedAsync(WindowsBrowserSession started)
        {
            await started.Ready.ConfigureAwait(false);
            await started.Post(() => GlobalContextInitialized.SetResult(true)).ConfigureAwait(false);
        }

        private static string ResolveDirectory(string root, string value, string fallback = "") =>
            Path.GetFullPath(Path.Combine(root, string.IsNullOrWhiteSpace(value) ? fallback : value));

        private static unsafe void Copy(string value, cef_string_utf16_t* output)
        {
            if (!string.IsNullOrEmpty(value)) { CefStrings.CopyTo(value, output); }
        }

        private static unsafe void Clear(cef_string_utf16_t* value)
        {
            if (value->str != 0) { NativeMethods.cef_string_utf16_clear((nint)value); }
        }

        private sealed class CefTaskScheduler : TaskScheduler
        {
            protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
            protected override void QueueTask(Task task) => Observe(CefThreads.Post(cef_thread_id_t.TID_UI, () => TryExecuteTask(task)));
            protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
                !taskWasPreviouslyQueued && CurrentlyOnThread(CefThreadIds.TID_UI) && TryExecuteTask(task);
        }
    }
}
