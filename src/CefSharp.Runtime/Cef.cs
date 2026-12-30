using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using CefSharp.Enums;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;

namespace CefSharp.Core
{
    /// <summary>Manages the CEF runtime, its thread dispatch and its process-wide browser resources.</summary>
    public sealed partial class Cef
    {
        // Pump only shutdown callbacks while the desktop message loop is blocked.
        private sealed class OwnerThread(bool pump)
        {
            private readonly MacMessageLoop? appKit = MacMessageLoop.Current;
            private readonly Thread thread = Thread.CurrentThread;
            private readonly SynchronizationContext? context = SynchronizationContext.Current;
            private readonly BlockingCollection<Action> queue = new();

            internal bool OwnsLoop => pump;
            internal bool LoopExited { get; set; }

            internal void VerifyAccess()
            {
                if (Thread.CurrentThread != thread) { throw new InvalidOperationException("Shutdown must run on the CEF initialization thread."); }
            }

            internal void Post(Action action)
            {
                if (appKit != null)
                {
                    appKit.Dispatch(action);
                    return;
                }
                queue.Add(action);
                context?.Post(_ =>
                {
                    if (Thread.CurrentThread == thread && queue.TryTake(out var pending)) { pending(); }
                }, null);
            }

            internal void Wait(Task stop)
            {
                if (appKit != null)
                {
                    while (!stop.IsCompleted) { appKit.RunNestedLoop(TimeSpan.FromMilliseconds(10)); }
                    stop.GetAwaiter().GetResult();
                    return;
                }
                if (pump)
                {
                    // UI tasks and owner callbacks share this thread until native shutdown.
                    bool stopped = false;
                    while (!stop.IsCompleted)
                    {
                        if (queue.TryTake(out var pending, 1))
                        {
                            pending();
                            stopped = true;
                        }
                        if (!stopped) { NativeMethods.cef_do_message_loop_work(); }
                    }
                    stop.GetAwaiter().GetResult();
                    return;
                }
                _ = stop.ContinueWith(_ => queue.Add(static () => { }), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                while (!stop.IsCompleted) { queue.Take()(); }
                stop.GetAwaiter().GetResult();
            }
        }

        private static readonly object Gate = new();
        private static readonly HashSet<IDisposable> Disposables = new();
        private static OwnerThread? owner;
        private static BrowserSession? session;
        private static IApp? application;
        private static bool stopping;
        private static bool processExecuted;
        private static int hostStarted;
        private static Task? contextNotification;

        internal static int RunHost(Func<bool> initialize, Func<Task> application, Action shutdown)
        {
            if (Thread.CurrentThread.IsThreadPoolThread ||
                (OperatingSystem.IsLinux() && CefThreads.ThreadId != (ulong)Environment.ProcessId))
            {
                throw new InvalidOperationException("Start the OffScreen host on the process main thread.");
            }
            if (Interlocked.Exchange(ref hostStarted, 1) != 0 || owner != null)
            {
                throw new InvalidOperationException("The OffScreen host can only run once per process.");
            }

            int exitCode = 0;
            if (OperatingSystem.IsMacOS())
            {
                MacMessageLoop.Run(loop =>
                {
                    if (!Start()) { return Task.CompletedTask; }
                    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    loop.Dispatch(() => FinishOnOwner(RunApplication(), loop, finished));
                    return finished.Task;
                });
            }
            else if (Start())
            {
                try { owner!.Wait(RunApplication()); }
                finally { shutdown(); }
            }
            return exitCode;

            bool Start()
            {
                if (initialize()) { return true; }
                exitCode = (int)GetExitCode();
                return false;
            }

            Task RunApplication() => Task.Run(async () =>
            {
                await contextNotification!.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await application().ConfigureAwait(false);
            });

            void FinishOnOwner(Task running, MacMessageLoop loop, TaskCompletionSource finished)
            {
                _ = running.ContinueWith(task => loop.Dispatch(() =>
                {
                    try
                    {
                        try { task.GetAwaiter().GetResult(); }
                        finally { shutdown(); }
                        finished.TrySetResult();
                    }
                    catch (Exception error) { finished.TrySetException(error); }
                }), TaskScheduler.Default);
            }
        }

        /// <summary>Gets the compatibility Runtime assembly version.</summary>
        public static string CefSharpVersion => typeof(Cef).Assembly.GetName().Version!.ToString();

        /// <summary>Gets the targeted CEF release version prefixed with <c>r</c>.</summary>
        public static string CefVersion => "r" + NativeMethods.CefVersion;

        /// <summary>Gets the commit hash of the targeted CEF release.</summary>
        public static string CefCommitHash => NativeMethods.CefCommit;

        /// <summary>Gets the CEF C API version used by the interop bindings.</summary>
        public static int ApiVersion => NativeMethods.ApiVersion;

        /// <summary>Gets the platform-specific API hash expected from the CEF library.</summary>
        public static string ApiHashPlatform => NativeMethods.ApiHash;

        /// <summary>Gets the result of CEF initialization, or <see langword="null"/> if initialization has yet to report a result.</summary>
        public static bool? IsInitialized { get; private set; }

        /// <summary>Gets whether CEF shutdown has completed.</summary>
        public static bool IsShutdown { get; private set; }

        /// <summary>Gets a task factory that schedules work on the CEF UI thread.</summary>
        public static TaskFactory UIThreadTaskFactory { get; set; } = null!;

        /// <summary>Gets the CEF IO thread task factory while initialized.</summary>
        public static TaskFactory IOThreadTaskFactory { get; set; } = null!;

        /// <summary>Gets the CEF background file task factory while initialized.</summary>
        public static TaskFactory FileThreadTaskFactory { get; set; } = null!;

        /// <summary>Gets the browser session created during CEF initialization.</summary>
        /// <exception cref="InvalidOperationException">The session has yet to be created or has been cleared during shutdown.</exception>
        internal static BrowserSession Session => session ?? throw new InvalidOperationException("CEF is not initialized.");

        /// <summary>Gets a disposable reference to the process-wide request context.</summary>
        /// <returns>The global context, or <see langword="null"/> if it is unavailable.</returns>
        public static IRequestContext? GetGlobalRequestContext() =>
            session is { } active ? RequestContext.Global(active.ContextReferences) : null;

        /// <summary>Gets the global cookie manager without a completion callback.</summary>
        public static ICookieManager? GetGlobalCookieManager() => GetGlobalCookieManager(null);

        /// <summary>Gets the cookie manager for the global request context.</summary>
        /// <param name="callback">An optional callback invoked when the cookie manager is ready.</param>
        /// <returns>The cookie manager, or <see langword="null"/> if it is unavailable.</returns>
        public static ICookieManager? GetGlobalCookieManager(ICompletionCallback? callback)
        {
            using var context = GetGlobalRequestContext();
            return context?.GetCookieManager(callback);
        }

        /// <summary>Removes all scheme handler factories from the global request context.</summary>
        /// <returns><see langword="true"/> if the global context cleared its factories.</returns>
        public static bool ClearSchemeHandlerFactories()
        {
            using var context = GetGlobalRequestContext();
            return context?.ClearSchemeHandlerFactories() == true;
        }

        /// <summary>Initializes CEF with deployment checks enabled.</summary>
        /// <param name="settings">The settings to apply during CEF initialization.</param>
        /// <returns><see langword="true"/> when initialization succeeds.</returns>
        /// <remarks>Call from the thread that will call <see cref="Shutdown"/>.</remarks>
        public static bool Initialize(CefSettingsBase settings) => Initialize(settings, true);

        /// <summary>Initializes the CEF runtime on the calling thread.</summary>
        /// <param name="settings">The settings to apply during CEF initialization.</param>
        /// <param name="performDependencyCheck">Whether to validate the helper and CEF installation before loading. Sandboxed hosts always perform this check.</param>
        /// <returns><see langword="true"/> when initialization succeeds.</returns>
        /// <remarks>Call once from the thread that owns the host dispatcher, and use that same thread for <see cref="Shutdown"/>.</remarks>
        /// <exception cref="ArgumentNullException">The settings are null.</exception>
        /// <exception cref="NotSupportedException">The message pump settings do not match the host platform.</exception>
        public static bool Initialize(CefSettingsBase settings, bool performDependencyCheck) =>
            Initialize(settings, performDependencyCheck, (IBrowserProcessHandler?)null);

        /// <summary>Initializes CEF with an optional handler for browser process callbacks on the CEF UI thread.</summary>
        /// <param name="settings">The CEF settings.</param>
        /// <param name="performDependencyCheck">Whether to validate the installation before loading CEF.</param>
        /// <param name="browserProcessHandler">The handler to dispose when initialization fails or CEF shuts down.</param>
        /// <returns>False if CEF requests early exit or fails to initialize. Check <see cref="GetExitCode"/> for the reason.</returns>
        public static bool Initialize(CefSettingsBase settings, bool performDependencyCheck, IBrowserProcessHandler? browserProcessHandler) =>
            InitializeCore(settings, performDependencyCheck, new DefaultApp(browserProcessHandler, settings?.CefCustomSchemes));

        /// <summary>Initializes CEF with application-defined process callbacks.</summary>
        public static bool Initialize(CefSettingsBase settings, bool performDependencyCheck, IApp? cefApp) =>
            InitializeCore(settings, performDependencyCheck, cefApp);

        /// <summary>Runs a child process or returns -1 for the browser process.</summary>
        public static int ExecuteProcess()
        {
            int result = CefProcess.ExecuteProcess(installation: CefSettingsBase.InstallationDirectory);
            processExecuted = result == CefProcess.BrowserProcess;
            return result;
        }

        private static void RequireMessageLoop()
        {
            if (session == null || owner?.OwnsLoop != true || owner.LoopExited)
            {
                throw new InvalidOperationException("An initialized single-threaded CEF message loop is required.");
            }
            owner.VerifyAccess();
        }

        /// <summary>Runs CEF's message loop on the initialization thread until quit.</summary>
        public static void RunMessageLoop()
        {
            RequireMessageLoop();
            NativeMethods.cef_run_message_loop();
            owner!.LoopExited = true;
        }

        /// <summary>Requests that the current CEF message loop exit.</summary>
        public static void QuitMessageLoop()
        {
            RequireMessageLoop();
            NativeMethods.cef_quit_message_loop();
        }

        /// <summary>Processes pending CEF work on the initialization thread.</summary>
        public static void DoMessageLoopWork()
        {
            RequireMessageLoop();
            NativeMethods.cef_do_message_loop_work();
        }

        private static unsafe bool InitializeCore(CefSettingsBase? settings, bool performDependencyCheck, IApp? app)
        {
            var browserProcessHandler = app?.BrowserProcessHandler;
            if (settings == null) { throw new ArgumentNullException(nameof(settings)); }
            bool mac = OperatingSystem.IsMacOS();
            if (mac && MacMessageLoop.Current == null)
            {
                throw new PlatformNotSupportedException("macOS initialization requires the AppKit main loop.");
            }
            if (mac && (settings.MultiThreadedMessageLoop || !settings.ExternalMessagePump))
            {
                throw new NotSupportedException("AppKit requires the external message pump.");
            }
            if (!mac && settings.ExternalMessagePump && (settings.MultiThreadedMessageLoop || browserProcessHandler == null))
            {
                throw new ArgumentException("External pumping requires a single-threaded loop and a browser process handler.", nameof(settings));
            }
            lock (Gate)
            {
                if (owner != null) { throw new InvalidOperationException("CEF initialization has already been attempted."); }
                var dispatcher = new OwnerThread(!mac && !settings.MultiThreadedMessageLoop);
                string installation = CefSettingsBase.InstallationDirectory;
#if CEF_WINDOWS
                nint sandbox = WindowsSandbox.GetInfo();
#else
                nint sandbox = 0;
#endif
                bool noSandbox = OperatingSystem.IsWindows() ? sandbox == 0 :
                    OperatingSystem.IsLinux() && settings.CefCommandLineArgs.ContainsKey("no-sandbox");
                if (!noSandbox && settings.CefCommandLineArgs.ContainsKey("no-sandbox"))
                {
                    throw new InvalidOperationException("The production host requires the CEF sandbox.");
                }
                string helper = mac ? string.Empty : Path.GetFullPath(settings.BrowserSubprocessPath, AppContext.BaseDirectory);
#if CEF_WINDOWS
                if (sandbox != 0)
                {
                    string executable = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
                    if (!string.Equals(helper, executable, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"The Windows sandbox requires '{executable}' as the subprocess, got '{helper}'.");
                    }
                    helper = executable + ".cef";
                }
#endif
                if (performDependencyCheck || !noSandbox)
                {
                    if (mac) { CefDeployment.CheckMacBundle(installation); }
                    else { CefDeployment.Check(installation, helper); }
                }
                owner = dispatcher;
                var native = new cef_settings_t
                {
                    no_sandbox = noSandbox ? 1 : 0,
                    multi_threaded_message_loop = settings.MultiThreadedMessageLoop ? 1 : 0,
                    external_message_pump = settings.ExternalMessagePump ? 1 : 0,
                    windowless_rendering_enabled = settings.WindowlessRenderingEnabled ? 1 : 0,
                    command_line_args_disabled = settings.CommandLineArgsDisabled ? 1 : 0,
                    persist_session_cookies = settings.PersistSessionCookies ? 1 : 0,
                    cookieable_schemes_exclude_defaults = settings.CookieableSchemesExcludeDefaults ? 1 : 0,
                    background_color = settings.BackgroundColor,
                    uncaught_exception_stack_size = settings.UncaughtExceptionStackSize,
                    remote_debugging_port = settings.RemoteDebuggingPort,
                    log_severity = (cef_log_severity_t)settings.LogSeverity
                };
                try
                {
                    CefLibrary.Load(installation);
                    CefDeployment.ConfigurePaths(&native, installation, sandbox == 0 ? helper : null,
                        settings.ResourcesDirPath, settings.LocalesDirPath);
                    Copy(settings.RootCachePath, &native.root_cache_path);
                    Copy(settings.CachePath, &native.cache_path);
                    Copy(settings.LogFile, &native.log_file);
                    Copy(settings.Locale, &native.locale);
                    Copy(settings.JavascriptFlags, &native.javascript_flags);
                    Copy(settings.UserAgentProduct, &native.user_agent_product);
                    Copy(settings.UserAgent, &native.user_agent);
                    Copy(settings.AcceptLanguageList, &native.accept_language_list);
                    Copy(settings.CookieableSchemesList, &native.cookieable_schemes_list);
                    Copy(settings.ChromePolicyId, &native.chrome_policy_id);
                    var schemes = settings.CefCustomSchemes.ToArray();
                    session = BrowserSession.TryInitialize(installation, ref native,
                        new CefHostCallbacks(dispatcher.Post, () => Array.Empty<int>(), 0, 0, null),
                        new Dictionary<string, string?>(settings.CefCommandLineArgs), sandbox,
                        browserProcessHandler == null ? null : browserProcessHandler.OnAlreadyRunningAppRelaunch, MacMessageLoop.Current,
                        register: app == null ? null : (pointer, registered) =>
                        {
                            using var registrar = new SchemeRegistrar(pointer, registered);
                            app.OnRegisterCustomSchemes(registrar);
                        },
                        schedule: settings.ExternalMessagePump && browserProcessHandler != null
                            ? browserProcessHandler.OnScheduleMessagePumpWork : null,
                        processExecuted: processExecuted,
                        mergeFeatures: CefSharpSettings.MergeFeaturesCommandLineArgs ? Internals.CommandLineArgsMerger.MergeFeatures : null);
                    if (session == null)
                    {
                        IsInitialized = false;
                        GlobalContextInitialized.SetResult(false);
                        return false;
                    }
                    application = app;
                    IsInitialized = true;
                    UIThreadTaskFactory = new(new CefTaskScheduler(CefThreadIds.TID_UI));
                    IOThreadTaskFactory = new(new CefTaskScheduler(CefThreadIds.TID_IO));
                    FileThreadTaskFactory = new(new CefTaskScheduler(CefThreadIds.TID_FILE_BACKGROUND));
                    CefThread.Initialize(UIThreadTaskFactory, () => CurrentlyOnThread(CefThreadIds.TID_UI));
                    contextNotification = NotifyContextInitializedAsync(session, schemes);
                    Observe(contextNotification);
                    return true;
                }
                catch
                {
                    IsInitialized = false;
                    throw;
                }
                finally
                {
                    Clear(&native.main_bundle_path);
                    Clear(&native.framework_dir_path);
                    Clear(&native.browser_subprocess_path);
                    Clear(&native.root_cache_path);
                    Clear(&native.cache_path);
                    Clear(&native.log_file);
                    Clear(&native.locale);
                    Clear(&native.javascript_flags);
                    Clear(&native.user_agent_product);
                    Clear(&native.user_agent);
                    Clear(&native.accept_language_list);
                    Clear(&native.cookieable_schemes_list);
                    Clear(&native.chrome_policy_id);
                    Clear(&native.resources_dir_path);
                    Clear(&native.locales_dir_path);
                    if (session == null) { (app as IDisposable)?.Dispose(); }
                }
            }
        }

        /// <summary>Returns the CEF exit code on the initializing thread after <see cref="Initialize(CefSettingsBase)"/> returns.</summary>
        public static ResultCode GetExitCode() => (ResultCode)NativeMethods.cef_get_exit_code();

        /// <summary>Checks whether the caller is running on the specified CEF thread.</summary>
        /// <param name="threadId">The CEF thread to check.</param>
        /// <returns><see langword="true"/> if CEF is active and the caller is on that thread.</returns>
        public static bool CurrentlyOnThread(CefThreadIds threadId) =>
            IsInitialized == true && !IsShutdown && NativeMethods.cef_currently_on((cef_thread_id_t)threadId) != 0;

        /// <summary>Queues an action on a CEF thread after the specified delay in milliseconds.</summary>
        public static bool PostDelayedAction(CefThreadIds threadId, Action action, int delayInMs)
        {
            if (IsInitialized != true || stopping || IsShutdown) { return false; }
            var posted = CefThreads.Post((cef_thread_id_t)threadId, action,
                (thread, task) => NativeMethods.cef_post_delayed_task(thread, task, delayInMs));
            Observe(posted);
            return !posted.IsFaulted;
        }

        /// <summary>Queues an action on the specified CEF thread.</summary>
        /// <param name="threadId">The destination CEF thread.</param>
        /// <param name="action">The action to run.</param>
        /// <returns><see langword="true"/> if the action was posted without an immediate failure.</returns>
        public static bool PostAction(CefThreadIds threadId, Action action)
        {
            if (IsInitialized != true || IsShutdown) { return false; }
            var posted = CefThreads.Post((cef_thread_id_t)threadId, action);
            Observe(posted);
            return !posted.IsFaulted;
        }

        /// <summary>Registers an object for disposal during <see cref="PreShutdown"/>.</summary>
        /// <param name="item">The object to register.</param>
        public static void AddDisposable(IDisposable item)
        {
            lock (Gate) { Disposables.Add(item); }
        }

        /// <summary>Removes an object from the shutdown disposal list.</summary>
        /// <param name="item">The registered object to remove.</param>
        public static void RemoveDisposable(IDisposable item)
        {
            lock (Gate) { Disposables.Remove(item); }
        }

        /// <summary>Enables browser lifetime tracking for <see cref="WaitForBrowsersToClose()"/>.</summary>
        /// <remarks>Call before initializing CEF.</remarks>
        /// <exception cref="InvalidOperationException">CEF initialization has already started.</exception>
        public static void EnableWaitForBrowsersToClose()
        {
            lock (Gate)
            {
                if (owner != null) { throw new InvalidOperationException("Enable browser tracking before Cef.Initialize."); }
                if (!(BrowserRefCounter.Instance is BrowserRefCounter)) { BrowserRefCounter.Instance = new BrowserRefCounter(); }
            }
        }

        /// <summary>Disposes registered objects and waits up to 500 milliseconds for tracked browsers to close, followed by a short cleanup interval.</summary>
        public static void WaitForBrowsersToClose() => WaitForBrowsersToClose(500);

        /// <summary>Disposes registered objects and waits for tracked browsers to close.</summary>
        /// <param name="timeoutInMiliseconds">The timeout for the browser-close wait, in milliseconds.</param>
        /// <remarks>Enable browser lifetime tracking before initialization. A short cleanup interval follows the wait.</remarks>
        public static void WaitForBrowsersToClose(int timeoutInMiliseconds)
        {
            PreShutdown();
            BrowserRefCounter.Instance.WaitForBrowsersToClose(timeoutInMiliseconds);
            // The facade allows CEF a final cleanup interval after the last close callback.
            Thread.Sleep(50);
        }

        /// <summary>Disposes objects currently registered for shutdown.</summary>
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

        /// <summary>Closes the browser session and shuts down CEF. Call on the thread that initialized CEF.</summary>
        public static void Shutdown()
        {
            if (session == null || IsShutdown || stopping) { return; }
            var dispatcher = owner!;
            dispatcher.VerifyAccess();
            stopping = true;
            try
            {
                PreShutdown();
                if (dispatcher.LoopExited)
                {
                    session.StopAfterLoop();
                }
                else
                {
                    var stop = session.StopAsync(TimeSpan.FromSeconds(30));
                    dispatcher.Wait(stop);
                }
                IsInitialized = false;
                IsShutdown = true;
                Trace.TraceInformation("Stopping CefSharp task dispatch.");
                CefThread.Shutdown();
                UIThreadTaskFactory = IOThreadTaskFactory = FileThreadTaskFactory = null!;
                session = null;
                contextNotification = null;
                var app = application;
                application = null;
                (app as IDisposable)?.Dispose();
                Trace.TraceInformation("CEF Shutdown on native thread {0}; callback roots: {1}.", CefThreads.ThreadId, CefCallbackObject.LiveCount);
            }
            finally { stopping = false; }
        }

        /// <summary>Shuts down CEF through the same path as <see cref="Shutdown"/>.</summary>
        public static void ShutdownWithoutChecks() => Shutdown();

        internal static void Observe(Task task) => _ = task.ContinueWith(
            completed => Trace.TraceError("CEF operation failed: {0}", completed.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        private static async Task NotifyContextInitializedAsync(BrowserSession started, CefCustomScheme[] schemes)
        {
            await started.Ready.ConfigureAwait(false);
            await started.Post(() =>
            {
                foreach (var scheme in schemes)
                {
                    if (scheme.SchemeHandlerFactory == null) { continue; }
                    using var context = GetGlobalRequestContext();
                    context?.RegisterSchemeHandlerFactory(scheme.SchemeName, scheme.DomainName ?? string.Empty, scheme.SchemeHandlerFactory);
                }
                GlobalContextInitialized.SetResult(true);
                application?.BrowserProcessHandler?.OnContextInitialized();
            }).ConfigureAwait(false);
        }

        private static unsafe void Copy(string value, cef_string_utf16_t* output)
        {
            if (!string.IsNullOrEmpty(value)) { CefStrings.CopyTo(value, output); }
        }

        private static unsafe void Clear(cef_string_utf16_t* value)
        {
            if (value->str != 0) { NativeMethods.cef_string_utf16_clear((nint)value); }
        }

        private sealed class CefTaskScheduler(CefThreadIds thread) : TaskScheduler, ITaskScheduler
        {
            protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
            public void ExecuteTask(Task task) => TryExecuteTask(task);

            protected override void QueueTask(Task task)
            {
                if (IsShutdown || IsInitialized != true) { throw new ObjectDisposedException(nameof(CefTaskScheduler)); }
                Observe(CefThreads.Post((cef_thread_id_t)thread, () => ExecuteTask(task)));
            }

            protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
                CurrentlyOnThread(thread) && TryExecuteTask(task);
        }
    }
}
