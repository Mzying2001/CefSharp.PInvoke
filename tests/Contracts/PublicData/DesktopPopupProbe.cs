#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Threading;
using CefSharp;
using CefSharp.OffScreen;

internal static class DesktopPopupProbe
{
    private const string Origin = "fixture://localhost";
    private const string Title = "Popup fixture";
    private const string ConsoleMessage = "popup console fixture";
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private sealed class Pages : ISchemeHandlerFactory
    {
        public IResourceHandler Create(IBrowser browser, IFrame frame, string scheme, IRequest request)
        {
            var body = request.Url.EndsWith("/popup", StringComparison.Ordinal)
                ? "<title>Popup fixture</title><main id='popup-fixture'>popup</main>"
                : "<title>Parent fixture</title><main>parent</main>";
            return ResourceHandler.FromString("<!doctype html>" + body);
        }
    }

    internal static void Run(string output)
    {
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            try { RunSta(output); }
            catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    private static void RunSta(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        settings.CefCommandLineArgs["disable-popup-blocking"] = "";
        settings.RegisterScheme(new CefCustomScheme { SchemeName = "fixture", IsStandard = true, IsSecure = true, SchemeHandlerFactory = new Pages() });
        Cef.EnableWaitForBrowsersToClose();
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try
        {
            Observe(false, records);
            Observe(true, records);
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void Observe(bool wpf, List<object> records)
    {
        string library = wpf ? "CefSharp.Wpf" : "CefSharp.WinForms";
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll"));
        string handlerNamespace = library + (wpf ? ".Experimental." : ".Handler.");
        var handlerType = assembly.GetType(handlerNamespace + "LifeSpanHandler", true)!;
        var builderType = assembly.GetType(handlerNamespace + "LifeSpanHandlerBuilder", true)!;
        var viewType = assembly.GetType(library + ".ChromiumWebBrowser", true)!;
        var popupType = wpf ? viewType : assembly.GetType(library + ".Host.ChromiumHostControl", true)!;
        void Record(MemberInfo method) => records.Add(new
        {
            type = method.DeclaringType!.FullName, method.Name, id = $"{library}/0x{method.MetadataToken:x8}"
        });
        MethodInfo Get(Type type, string name) => type.GetMethod(name, Declared) ?? throw new MissingMethodException(type.FullName, name);
        object? Call(object target, string name, params object?[] args)
        {
            var method = Get(target as Type ?? target.GetType(), name);
            var value = method.Invoke(target is Type ? null : target, args);
            Record(method);
            return value;
        }
        void Wait(Func<bool> ready, string stage)
        {
            var watch = Stopwatch.StartNew();
            while (!ready())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(library + " " + stage);
                Application.DoEvents();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Thread.Sleep(5);
            }
        }
        T Await<T>(Task<T> task, string stage)
        {
            Wait(() => task.IsCompleted, stage);
            return task.GetAwaiter().GetResult();
        }
        Delegate Bind(Type type, Func<object?[], object?> action)
        {
            var invoke = type.GetMethod("Invoke")!;
            var parameters = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            var args = Expression.NewArrayInit(typeof(object), parameters.Select(p => Expression.Convert(p, typeof(object))));
            var call = Expression.Invoke(Expression.Constant(action), args);
            Expression body = invoke.ReturnType == typeof(void) ? Expression.Block(call, Expression.Empty()) : Expression.Convert(call, invoke.ReturnType);
            return Expression.Lambda(type, body, parameters).Compile();
        }
        var parent = (IWebBrowser)(wpf ? Activator.CreateInstance(viewType, [Origin + "/parent"])! :
            Activator.CreateInstance(viewType, [Origin + "/parent", null])!);
        using var parentLifetime = (IDisposable)parent;
        using var form = wpf ? null : new Form { Left = -5000, Top = -5000, StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        var grid = wpf ? new System.Windows.Controls.Grid() : null;
        var window = wpf ? new System.Windows.Window
        {
            Left = -5000, Top = -5000, Width = 600, Height = 340, ShowInTaskbar = false, ShowActivated = false, Content = grid
        } : null;
        object? popup = null;
        int owner = Environment.CurrentManagedThreadId;
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource<IBrowser>(TaskCreationOptions.RunContinuationsAsynchronously);
        var destroyed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int createdControls = 0;
        var ended = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var title = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var status = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var console = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string missing = new Uri(Path.Combine(AppContext.BaseDirectory, "missing-popup-" + Guid.NewGuid().ToString("N") + ".html")).AbsoluteUri;

        var makeType = Get(handlerType, "Create").GetParameters().Single().ParameterType;
        var make = Bind(makeType, _ =>
        {
            if (Environment.CurrentManagedThreadId != owner) throw new InvalidDataException("Popup constructor thread");
            createdControls++;
            return Activator.CreateInstance(popupType);
        });
        var builder = Call(handlerType, "Create", make)!;
        Record(builderType.GetConstructor([makeType])!);
        var callbacks = new (string Name, Func<Type, Func<object?[], object?>> Create)[]
        {
            ("OnBeforePopupCreated", result => args =>
            {
                var url = (string)args[3]!;
                bool valid = args[0] == parent && args[1] is IBrowser { IsPopup: false } && args[2] is IFrame { IsMain: true } &&
                    Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
                if (url == Origin + "/cancel")
                {
                    cancelled.TrySetResult(valid);
                    return Enum.Parse(result, "Cancel");
                }
                if (!valid || url != Origin + "/popup") throw new InvalidDataException("Unexpected popup request " + url);
                return Enum.Parse(result, "Continue");
            }),
            ("OnPopupCreated", _ => args =>
            {
                if (Environment.CurrentManagedThreadId != owner || (string)args[1]! != Origin + "/popup")
                    throw new InvalidDataException("Popup attachment");
                popup = args[0]!;
                void Attach(string name, Action<object> callback)
                {
                    var evt = popupType.GetEvent(name)!;
                    evt.AddEventHandler(popup, Bind(evt.EventHandlerType!, values => { callback(values[1]!); return null; }));
                }
                Attach("FrameLoadEnd", args =>
                {
                    var frame = (FrameLoadEndEventArgs)args;
                    if (frame.Frame.IsMain && frame.Frame.Url == Origin + "/popup") ended.TrySetResult(frame.HttpStatusCode);
                });
                Attach("TitleChanged", args =>
                {
                    string? value = wpf ? ((System.Windows.DependencyPropertyChangedEventArgs)args).NewValue as string :
                        ((TitleChangedEventArgs)args).Title;
                    if (value == Title) title.TrySetResult(value);
                });
                Attach("AddressChanged", args =>
                {
                    string? url = wpf ? ((System.Windows.DependencyPropertyChangedEventArgs)args).NewValue as string :
                        ((AddressChangedEventArgs)args).Address;
                    if (url == Origin + "/popup") address.TrySetResult(url);
                });
                Attach("LoadingStateChanged", args =>
                {
                    if (((LoadingStateChangedEventArgs)args).IsLoading) loading.TrySetResult(true);
                    else loaded.TrySetResult(true);
                });
                if (wpf) grid!.Children.Add((System.Windows.UIElement)popup);
                else
                {
                    Attach("FrameLoadStart", args =>
                    {
                        var value = (FrameLoadStartEventArgs)args;
                        if (value.Frame.IsMain && value.Browser.IsPopup) frameStarted.TrySetResult(value.Browser.Identifier);
                    });
                    Attach("ConsoleMessage", args =>
                    {
                        var value = (ConsoleMessageEventArgs)args;
                        if (value.Message == ConsoleMessage) console.TrySetResult(value.Browser.Identifier);
                    });
                    Attach("StatusMessage", args =>
                    {
                        var value = (StatusMessageEventArgs)args;
                        if (value.Value == "https://fixture.invalid/status") status.TrySetResult(value.Browser.Identifier);
                    });
                    Attach("LoadError", args =>
                    {
                        var value = (LoadErrorEventArgs)args;
                        if (value.Frame.IsMain && value.FailedUrl == missing && value.ErrorCode == CefErrorCode.FileNotFound)
                            failed.TrySetResult(value.Browser.Identifier);
                    });
                    ((Control)popup).Dock = DockStyle.Fill;
                    form!.Controls.Add((Control)popup);
                }
                return null;
            }),
            ("OnPopupBrowserCreated", _ => args =>
            {
                if (!ReferenceEquals(args[0], popup) || args[1] is not IBrowser { IsPopup: true } child)
                    throw new InvalidDataException("Popup browser association");
                created.TrySetResult(child);
                return null;
            }),
            ("OnPopupDestroyed", _ => args =>
            {
                if (Environment.CurrentManagedThreadId != owner || !ReferenceEquals(args[0], popup))
                    throw new InvalidDataException("Popup destruction");
                destroyed.TrySetResult(((IBrowser)args[1]!).Identifier);
                if (wpf) grid!.Children.Remove((System.Windows.UIElement)popup!);
                else form!.Controls.Remove((Control)popup!);
                return null;
            }),
        };
        var listeners = new Dictionary<string, Delegate>();
        foreach (var (name, makeCallback) in callbacks)
        {
            var type = Get(builderType, name).GetParameters().Single().ParameterType;
            var listener = Bind(type, makeCallback(type.GetMethod("Invoke")!.ReturnType));
            listeners.Add(name, listener);
            if (!ReferenceEquals(Call(builder, name, listener), builder)) throw new InvalidDataException(name + " builder");
        }
        var handler = (ILifeSpanHandler)Call(builder, "Build")!;
        Record(handlerType.GetConstructor([makeType])!);
        foreach (var (name, listener) in listeners)
            if (!ReferenceEquals(Call(handler, name, listener), handler)) throw new InvalidDataException(name + " handler");
        parent.LifeSpanHandler = handler;
        try
        {
            if (wpf)
            {
                grid!.Children.Add((System.Windows.UIElement)parent);
                window!.Show();
            }
            else
            {
                ((Control)parent).Dock = DockStyle.Fill;
                form!.Controls.Add((Control)parent);
                form.Show();
            }
            Wait(() => parent.IsBrowserInitialized && parent.CanExecuteJavascriptInMainFrame, "parent frame");
            var cancel = Await(parent.EvaluateScriptAsync($"window.open('{Origin}/cancel', 'fixture-cancel', 'popup'); true"), "cancel script");
            if (!cancel.Success || !Await(cancelled.Task, "cancelled popup") || createdControls != 0)
                throw new InvalidDataException("Cancelled popup was attached");
            var open = Await(parent.EvaluateScriptAsync($"window.open('{Origin}/popup', 'fixture-popup', 'popup'); true"), "open script");
            if (!open.Success) throw new InvalidDataException(open.Message);
            var browser = Await(created.Task, "created popup");
            int id = browser.Identifier;
            if (createdControls != 1 || id == parent.GetBrowser().Identifier || Await(ended.Task, "popup frame end") != 200 ||
                Await(title.Task, "popup title") != Title || Await(address.Task, "popup address") != Origin + "/popup" ||
                !Await(loading.Task, "popup started loading") || !Await(loaded.Task, "popup stopped loading") ||
                parent.Address != Origin + "/parent")
                throw new InvalidDataException("Popup navigation");
            using (var frame = browser.MainFrame)
            {
                // Load completion can precede renderer context availability for a new popup.
                Wait(() =>
                {
                    var text = Await(frame.EvaluateScriptAsync("document.querySelector('#popup-fixture').textContent"), "child script");
                    if (!text.Success && text.Message == "Unable to Enter Context") return false;
                    if (!text.Success || !Equals(text.Result, "popup")) throw new InvalidDataException(text.Message);
                    return true;
                }, "popup script context");
                if (!wpf)
                {
                    var log = Await(frame.EvaluateScriptAsync($"console.info('{ConsoleMessage}'); true;"), "popup console script");
                    if (!log.Success || Await(frameStarted.Task, "popup frame started") != id ||
                        Await(console.Task, "popup console message") != id)
                        throw new InvalidDataException("Popup callback browser identity");
                    // The pinned explicit interface implementation does not call the protected override.
                    var statusHandler = Get(parent.DisplayHandler.GetType(), "OnStatusMessage");
                    var delivery = Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        var args = new StatusMessageEventArgs(browser, "https://fixture.invalid/status");
                        parent.DisplayHandler.OnStatusMessage(parent, args);
                        if (status.Task.IsCompleted) throw new InvalidDataException("Unexpected interface forwarding");
                        statusHandler.Invoke(parent.DisplayHandler, [parent, args]);
                    });
                    Wait(() => delivery.IsCompleted, "popup status dispatch");
                    delivery.GetAwaiter().GetResult();
                    if (Await(status.Task, "popup status routing") != id) throw new InvalidDataException("Popup status identity");
                    frame.LoadUrl(missing);
                    if (Await(failed.Task, "popup navigation error") != id || parent.Address != Origin + "/parent")
                        throw new InvalidDataException("Popup load error");
                }
            }
            var close = Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().CloseBrowser(false));
            Wait(() => close.IsCompleted, "popup close requested");
            close.GetAwaiter().GetResult();
            if (Await(destroyed.Task, "destroyed popup") != id) throw new InvalidDataException("Popup close identity");
            Wait(() => browser.IsDisposed || !browser.IsValid, "popup released");
            foreach (string name in new[] { "OnBeforePopup", "OnAfterCreated", "DoClose" })
                Record(Get(handlerType, name));
            if (!wpf)
            {
                Record(Get(handlerType, "OnBeforeClose"));
                var display = parent.DisplayHandler.GetType();
                var load = parent.LoadHandler.GetType();
                Record(display.GetConstructor(Type.EmptyTypes)!);
                Record(load.GetConstructor(Type.EmptyTypes)!);
                Record(Get(display, "OnTitleChanged"));
                Record(Get(display, "OnAddressChanged"));
                Record(Get(load, "OnFrameLoadEnd"));
                Record(Get(load, "OnLoadingStateChange"));
                Record(Get(display, "OnConsoleMessage"));
                Record(Get(display, "OnStatusMessage"));
                Record(Get(load, "OnFrameLoadStart"));
                Record(Get(load, "OnLoadError"));
            }
        }
        finally
        {
            (popup as IDisposable)?.Dispose();
            window?.Close();
        }
    }
}
#endif
