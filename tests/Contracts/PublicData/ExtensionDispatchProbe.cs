#if LIVE_PROTOCOL
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Internals;

public class ExtensionDispatchProbe : DispatchProxy
{
    private Func<string, object?[], object?> dispatch = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args) => dispatch(method!.Name, args ?? []);

    private static T Proxy<T>(Func<string, object?[], object?> dispatch) where T : class
    {
        T result = Create<T, ExtensionDispatchProbe>();
        ((ExtensionDispatchProbe)(object)result).dispatch = dispatch;
        return result;
    }

    internal static void Run(string output)
    {
        var records = new List<object>();
        var calls = new List<(string Name, object?[] Args)>();
        var operations = typeof(WebBrowserExtensions);
        object? Call(string name, Type[] signature, params object?[] args)
        {
            var method = operations.GetMethod(name, signature) ?? throw new MissingMethodException(operations.FullName, name);
            records.Add(new { type = operations.FullName, method.Name, id = $"CefSharp/0x{method.MetadataToken:x8}" });
            try { return method.Invoke(null, args); }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
        void Expect(object? actual, object? expected)
        {
            if (!Equals(actual, expected))
                throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }
        void Trace(params string[] expected)
        {
            if (!calls.Select(c => c.Name).SequenceEqual(expected))
                throw new InvalidDataException($"Expected {string.Join(", ", expected)}, observed {string.Join(", ", calls.Select(c => c.Name))}");
            calls.Clear();
        }
        void Reject<T>(Action action, string message) where T : Exception
        {
            try { action(); }
            catch (T e) when (e.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
            throw new InvalidDataException($"Expected {typeof(T).Name} mentioning {message}");
        }

        var element = Proxy<IPostDataElement>((name, args) => { calls.Add(("element." + name, args)); return null; });
        var data = Proxy<IPostData>((name, args) =>
        {
            calls.Add(("data." + name, args));
            return name == "CreatePostDataElement" ? element : true;
        });
        var request = Proxy<IRequest>((name, args) =>
        {
            calls.Add(("request." + name, args));
            return name == "get_PostData" ? data : null;
        });
        var frame = Proxy<IFrame>((name, args) =>
        {
            calls.Add(("frame." + name, args));
            return name == "CreateRequest" ? request : null;
        });
        var host = Proxy<IBrowserHost>((name, args) => { calls.Add(("host." + name, args)); return null; });
        var browser = Proxy<IBrowser>((name, args) =>
        {
            calls.Add(("browser." + name, args));
            return name switch { "get_FocusedFrame" or "get_MainFrame" => frame, "GetHost" => host, _ => null };
        });
        bool disposed = false;
        bool hasParent = false;
        IResourceRequestHandlerFactory? resources = null;
        IDisposable? devToolsContext = null;
        var control = Proxy<IWebBrowserInternal>((name, args) =>
        {
            switch (name)
            {
                case "get_IsDisposed": return disposed;
                case "get_BrowserCore": return browser;
                case "get_ResourceRequestHandlerFactory": return resources;
                case "set_ResourceRequestHandlerFactory": resources = (IResourceRequestHandlerFactory?)args[0]; return null;
                case "set_HasParent": hasParent = (bool)args[0]!; return null;
                case "get_DevToolsContext": return devToolsContext;
                case "set_DevToolsContext": devToolsContext = (IDisposable?)args[0]; return null;
                default: calls.Add(("control." + name, args)); return null;
            }
        });
        Type controlType = typeof(IChromiumWebBrowserBase);
        Type browserType = typeof(IBrowser);
        Type hostType = typeof(IBrowserHost);
        foreach (var name in new[] { "Undo", "Redo", "Cut", "Copy", "Paste", "Delete", "SelectAll", "ViewSource" })
        {
            foreach (var (kind, receiver) in new (Type, object)[] { (browserType, browser), (controlType, control) })
            {
                Call(name, [kind], receiver);
                Trace(name == "ViewSource" ? "browser.get_MainFrame" : "browser.get_FocusedFrame", "frame." + name, "frame.Dispose");
            }
        }

        void Forward(string name, string target, Type[] parameters, object?[] args)
        {
            foreach (var (kind, receiver) in new (Type, object)[] { (browserType, browser), (controlType, control) })
            {
                Call(name, [kind, .. parameters], [receiver, .. args]);
                if (!calls[^1].Args.SequenceEqual(args)) throw new InvalidDataException(name + " arguments");
                Trace(target.StartsWith("host.", StringComparison.Ordinal) ? ["browser.GetHost", target] : [target]);
            }
        }
        const string url = "https://fixture.invalid/page";
        Forward("Stop", "browser.StopLoad", [], []);
        Forward("Back", "browser.GoBack", [], []);
        Forward("Forward", "browser.GoForward", [], []);
        Forward("Reload", "browser.Reload", [typeof(bool)], [true]);
        Call("Reload", [controlType], control);
        Expect(calls.Single().Args.Single(), false);
        Trace("browser.Reload");
        Forward("StartDownload", "host.StartDownload", [typeof(string)], [url]);
        Forward("Find", "host.Find", [typeof(string), typeof(bool), typeof(bool), typeof(bool)], ["needle", false, true, false]);
        Forward("StopFinding", "host.StopFinding", [typeof(bool)], [true]);
        Forward("Print", "host.Print", [], []);
        Forward("ShowDevTools", "host.ShowDevTools", [typeof(IWindowInfo), typeof(int), typeof(int)], [null, 17, 31]);
        Forward("CloseDevTools", "host.CloseDevTools", [], []);
        Forward("ReplaceMisspelling", "host.ReplaceMisspelling", [typeof(string)], ["fixture"]);
        Forward("AddWordToDictionary", "host.AddWordToDictionary", [typeof(string)], ["fixture"]);
        Forward("ExecuteChromeCommand", "host.ExecuteChromeCommand",
            [typeof(int), typeof(WindowOpenDisposition)], [13, WindowOpenDisposition.NewForegroundTab]);

        byte[] payload = [1, 3, 7, 11];
        foreach (var (kind, receiver, mimeType) in new (Type, object, string?)[]
        {
            (controlType, control, "application/octet-stream"),
            (browserType, browser, null)
        })
        {
            Call("LoadUrlWithPostData", [kind, typeof(string), typeof(byte[]), typeof(string)], receiver, url, payload, mimeType);
            object? Sent(string name) => calls.Single(c => c.Name == name).Args.Single();
            Expect(Sent("frame.CreateRequest"), true);
            Expect(Sent("request.set_Url"), url);
            Expect(Sent("request.set_Method"), "POST");
            Expect(Sent("request.set_Flags"), UrlRequestFlags.AllowStoredCredentials);
            Expect(Sent("element.set_Bytes"), payload);
            Expect(Sent("data.AddElement"), element);
            Expect(Sent("frame.LoadRequest"), request);
            string[] header = [];
            if (mimeType != null)
            {
                Expect(((NameValueCollection)Sent("request.set_Headers")!)["Content-Type"], mimeType);
                header = ["request.set_Headers"];
            }
            Trace(["browser.get_MainFrame", "frame.CreateRequest", "request.set_Url", "request.set_Method", "request.set_Flags",
                "request.get_PostData", "data.CreatePostDataElement", "element.set_Bytes", "data.AddElement",
                .. header, "frame.LoadRequest", "frame.Dispose"]);
        }

        const CefEventFlags modifiers = CefEventFlags.ShiftDown | CefEventFlags.ControlDown;
        void Mouse(string name, Type kind, object receiver, Type[] types, object?[] args, object?[] expected)
        {
            Call(name, [kind, typeof(int), typeof(int), .. types, typeof(CefEventFlags)], [receiver, 17, 31, .. args, modifiers]);
            var forwarded = calls[^1].Args;
            if (forwarded[0] is not MouseEvent input || input.X != 17 || input.Y != 31 || input.Modifiers != modifiers ||
                !forwarded.Skip(1).SequenceEqual(expected))
                throw new InvalidDataException(name + " arguments");
            Trace(kind == hostType ? ["host." + name] : ["browser.GetHost", "host." + name]);
        }
        Mouse("SendMouseWheelEvent", controlType, control, [typeof(int), typeof(int)], [-120, 240], [-120, 240]);
        Mouse("SendMouseWheelEvent", browserType, browser, [typeof(int), typeof(int)], [-120, 240], [-120, 240]);
        Mouse("SendMouseWheelEvent", hostType, host, [typeof(int), typeof(int)], [-120, 240], [-120, 240]);
        Mouse("SendMouseClickEvent", hostType, host, [typeof(MouseButtonType), typeof(bool), typeof(int)],
            [MouseButtonType.Right, true, 2], [MouseButtonType.Right, true, 2]);
        Mouse("SendMouseMoveEvent", hostType, host, [typeof(bool)], [true], [true]);

        const string html = "<p>literal &amp; Café</p>";
        foreach (var (kind, receiver, operation) in new (Type, object, string)[]
        {
            (controlType, control, "control.LoadUrl"),
            (typeof(IFrame), frame, "frame.LoadUrl")
        })
        {
            Call("LoadHtml", [kind, typeof(string), typeof(bool)], receiver, html, true);
            var value = (string)calls.Single().Args.Single()!;
            if (!value.StartsWith("data:text/html", StringComparison.Ordinal) ||
                !value[..value.IndexOf(',')].EndsWith(";base64", StringComparison.Ordinal))
                throw new InvalidDataException("HTML data URI");
            Expect(Encoding.UTF8.GetString(Convert.FromBase64String(value[(value.IndexOf(',') + 1)..])), html);
            Trace(operation);
        }

        Type webType = typeof(IWebBrowser);
        void Registered(string address, byte[] bytes, string mimeType, bool oneTime)
        {
            var handler = ((ResourceRequestHandlerFactory)resources!).Handlers[address];
            if (!handler.Data.SequenceEqual(bytes)) throw new InvalidDataException("Resource bytes");
            Expect(handler.MimeType, mimeType);
            Expect(handler.OneTimeUse, oneTime);
        }
        Expect(Call("LoadHtml", [webType, typeof(string), typeof(string)], control, html, url), true);
        static byte[] Encode(string text, Encoding encoding) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        var htmlBytes = Encode(html, Encoding.UTF8);
        Registered(url, htmlBytes, ResourceHandler.DefaultMimeType, false);
        Expect(calls.Single().Args.Single(), url);
        Trace("control.Load");
        Expect(Call("LoadHtml", [webType, typeof(string), typeof(string), typeof(Encoding), typeof(bool)], control, html, url, Encoding.Unicode, true), true);
        Registered(url, Encode(html, Encoding.Unicode), ResourceHandler.DefaultMimeType, true);
        Expect(calls.Single().Args.Single(), url);
        Trace("control.Load");
        using var stream = new MemoryStream(payload);
        Call("RegisterResourceHandler", [webType, typeof(string), typeof(Stream), typeof(string), typeof(bool)], control, url, stream, "text/plain", true);
        Registered(url, payload, "text/plain", true);
        Call("UnRegisterResourceHandler", [webType, typeof(string)], control, url);
        Expect(((ResourceRequestHandlerFactory)resources!).Handlers.ContainsKey(url), false);
        Call("SetAsPopup", [webType], control);
        Expect(hasParent, true);
        var context = new System.IO.MemoryStream();
        devToolsContext = context;
        Call("FreeDevToolsContext", [typeof(IWebBrowserInternal)], control);
        Expect(devToolsContext, null);
        Expect(context.CanWrite, true);
        devToolsContext = context;
        Call("DisposeDevToolsContext", [typeof(IWebBrowserInternal)], control);
        Expect(devToolsContext, null);
        Expect(context.CanWrite, false);
        Call("DisposeDevToolsContext", [typeof(IWebBrowserInternal)], control);
        foreach (string name in new[] { "RegisterJsObject", "RegisterAsyncJsObject" })
            Reject<NotImplementedException>(() => Call(name, [webType, typeof(string), typeof(object), typeof(BindingOptions)], control, "fixture", new object(), null), "removed");

        Call("ThrowExceptionIfChromiumWebBrowserDisposed", [controlType], control);
        Reject<ArgumentNullException>(() => Call("ThrowExceptionIfChromiumWebBrowserDisposed", [controlType], [null]), "browser");
        disposed = true;
        Reject<ObjectDisposedException>(() => Call("ThrowExceptionIfChromiumWebBrowserDisposed", [controlType], control), control.GetType().Name);
        Reject<ObjectDisposedException>(() => Call("Undo", [controlType], control), control.GetType().Name);
        Trace();
        foreach (var (name, kind, receiver, message) in new (string, Type, object, string)[]
        {
            ("ThrowExceptionIfBrowserNull", browserType, browser, "browser"),
            ("ThrowExceptionIfBrowserHostNull", hostType, host, "host"),
            ("ThrowExceptionIfFrameNull", typeof(IFrame), frame, "frame")
        })
        {
            Call(name, [kind], receiver);
            Reject<Exception>(() => Call(name, [kind], [null]), message);
        }
        Reject<Exception>(() => Call("ThrowExceptionIfCanExecuteJavascriptInMainFrameFalse", []), "V8Context");
        var encode = (Func<string, string>)Call("get_EncodeScriptParam", [])!;
        try
        {
            Call("set_EncodeScriptParam", [typeof(Func<string, string>)], (Func<string, string>)(text => text.ToUpperInvariant()));
            Expect(Call("GetScriptForJavascriptMethodWithArgs", [typeof(string), typeof(object[])], "fixture.invoke", new object?[] { null, 3.5m, false, "quoted" }),
                "fixture.invoke(null, 3.5, false, 'QUOTED');");
            Expect(Call("GetScriptForJavascriptMethodWithArgs", [typeof(string), typeof(object[])], "fixture.invoke", Array.Empty<object>()), "fixture.invoke();");
        }
        finally { Call("set_EncodeScriptParam", [typeof(Func<string, string>)], encode); }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
#endif
