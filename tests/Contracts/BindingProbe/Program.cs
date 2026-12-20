using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CefSharp.PInvoke.BindingProbe
{
    internal static class Program
    {
        public static int Main(string[] args)
        {
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                string path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            Console.OutputEncoding = new UTF8Encoding(false);
            var report = new Dictionary<string, object>
            {
                ["processId"] = System.Diagnostics.Process.GetCurrentProcess().Id,
                ["is64BitProcess"] = Environment.Is64BitProcess,
                ["consumer"] = DescribeAssembly(Assembly.GetExecutingAssembly()),
            };

            int exitCode = 0;
            try
            {
                switch (args[0])
                {
                    case "dispatch":
                        report["getter"] = GetVersion();
                        report["handler"] = CallRequestContext();
                        report["references"] = ResolveReferences(JsonSerializer.Deserialize<ReferenceSet[]>(
                            File.ReadAllText("references.json")));
                        break;
                    case "getter":
                        report["getter"] = GetVersion();
                        break;
                    case "resolve":
                        report["getter"] = GetVersion();
                        var core = Assembly.Load("CefSharp.Core");
                        report["coreTypes"] = core.GetTypes().Length;
                        report["derivedTypes"] = VerifyDerivedTypes(core);
                        VerifyDirectRuntime();
                        VerifyDataContracts();
                        VerifyHostDefaults();
                        if (OperatingSystem.IsWindows())
                        {
                            report["designDependency"] = VerifyDesignerIsolation();
                            foreach (string control in new[] { "Wpf", "WinForms", "OffScreen" })
                            {
                                var type = Assembly.Load("CefSharp." + control).GetType("CefSharp." + control + ".CefSettings", true);
                                using var settings = (IDisposable)Activator.CreateInstance(type);
                                report[control] = type.FullName;
                            }
                        }
                        report["references"] = ResolveReferences(JsonSerializer.Deserialize<ReferenceSet[]>(File.ReadAllText("references.json")));
                        break;
                    default:
                        throw new ArgumentException("Expected dispatch, getter or resolve.");
                }
            }
            catch (Exception error)
            {
                report["error"] = error.GetType().FullName;
                report["message"] = error.ToString();
                exitCode = 1;
            }

            report["assemblies"] = AppDomain.CurrentDomain.GetAssemblies()
                .Where(assembly => assembly.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal))
                .OrderBy(assembly => assembly.FullName)
                .Select(DescribeAssembly)
                .ToArray();
            Console.WriteLine(JsonSerializer.Serialize(report));
            return exitCode;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string GetVersion() => Cef.CefSharpVersion;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object CallRequestContext()
        {
            var handler = new Handler();
            var wrapper = new RequestContext(handler);
            if (handler.Calls != 1 || handler.Marker != "binding-test-runtime")
            {
                throw new InvalidOperationException("The supplied handler did not receive the expected test callback.");
            }

            return new
            {
                wrapper = wrapper.GetType().AssemblyQualifiedName,
                callback = nameof(IRequestContextHandler.GetResourceRequestHandler),
                handler.Calls,
                handler.Marker,
            };
        }

        private static void VerifyHostDefaults()
        {
            var runtime = Assembly.Load("CefSharp.Core.Runtime");
            var type = runtime.GetType("CefSharp.Core.CefSettingsBase", true);
            var settings = Activator.CreateInstance(type);
            bool mac = OperatingSystem.IsMacOS();
            if ((bool)type.GetProperty("ExternalMessagePump").GetValue(settings) != mac ||
                (bool)type.GetProperty("MultiThreadedMessageLoop").GetValue(settings) == mac)
            {
                throw new InvalidOperationException("Unexpected CEF message loop defaults.");
            }
            if (OperatingSystem.IsWindows()) { return; }

            string path = (string)type.GetProperty("BrowserSubprocessPath").GetValue(settings);
            if (path != (mac ? string.Empty : Path.Combine(AppContext.BaseDirectory, "Backend.Subprocess")))
            {
                throw new InvalidOperationException($"Unexpected helper path '{path}'.");
            }
            using var window = new WindowInfo();
            window.SetAsWindowless(IntPtr.Zero);
            if (!window.WindowlessRenderingEnabled) { throw new InvalidOperationException("Windowless mode was ignored."); }
            try { window.SetAsChild(IntPtr.Zero); }
            catch (PlatformNotSupportedException) { return; }
            throw new InvalidOperationException("A non-Windows host accepted a child window.");
        }

        private static void VerifyDataContracts()
        {
            var rect = new Structs.Rect(-7, 8, 320, 240);
            var values = new[] { -7, 8, 320, 240 };
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref rect, 1));
            if (!bytes.SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan())))
            {
                throw new InvalidOperationException("Unexpected Rect layout.");
            }
            var json = JsonSerializer.SerializeToElement(rect);
            var names = new[] { "X", "Y", "Width", "Height" };
            if (json.EnumerateObject().Count() != names.Length ||
                !names.Select(name => json.GetProperty(name).GetInt32()).SequenceEqual(values))
            {
                throw new InvalidOperationException("Unexpected Rect JSON.");
            }
            foreach (var flag in Enum.GetValues<UrlRequestFlags>())
            {
                if (JsonSerializer.Deserialize<UrlRequestFlags>(JsonSerializer.Serialize(flag)) != flag)
                {
                    throw new InvalidOperationException($"Cannot round-trip {flag}.");
                }
            }
        }

        private sealed class DerivedRequest : Core.Request
        {
            internal bool Released => _disposed;
        }

        private sealed class DerivedSettings : Core.RequestContextSettings
        {
            internal bool Released { get; private set; }

            protected override void Dispose(bool disposing)
            {
                Released = disposing;
                base.Dispose(disposing);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void VerifyDirectRuntime()
        {
            var request = (DerivedRequest)RuntimeHelpers.GetUninitializedObject(typeof(DerivedRequest));
            request.Dispose();
            if (!request.Released || !request.IsDisposed) { throw new InvalidOperationException("Disposed state was lost."); }
            _ = new Core.Cef();
            _ = new Core.NativeMethodWrapper();
            using var settings = new Core.CefSettingsBase();
            Core.RequestContextSettings context = new DerivedSettings();
            context.Dispose();
            if (!((DerivedSettings)context).Released) { throw new InvalidOperationException("Dispose did not dispatch."); }

            Func<ICookieManager> cookies = Core.Cef.GetGlobalCookieManager;
            Func<IRequestContext, IRequestContextHandler, IRequestContext> share = Core.RequestContext.CreateContext;
            foreach (var type in new[] { typeof(Core.DragData), typeof(Core.PostData), typeof(Core.PostDataElement),
                typeof(Core.Request), typeof(Core.RequestContext), typeof(Core.UrlRequest) })
            {
                if (type.BaseType != typeof(Internals.CefWrapper)) { throw new TypeLoadException(type.FullName); }
            }
            if (!typeof(IPopupFeatures).IsAssignableFrom(typeof(Core.PopupFeatures)))
            {
                throw new TypeLoadException(nameof(Core.PopupFeatures));
            }
            GC.KeepAlive(cookies);
            GC.KeepAlive(share);
        }

        private static string[] VerifyDerivedTypes(Assembly core)
        {
            string[] names = { "BrowserSettings", "PostData", "PostDataElement", "Request", "RequestContext", "UrlRequest", "WindowInfo" };
            foreach (string name in names)
            {
                var parent = core.GetType("CefSharp." + name, true).BaseType;
                var dispose = parent.GetMethod("Dispose", BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                if (parent.FullName != "CefSharp.Core." + name || parent.Assembly.GetName().Name != "CefSharp.Core.Runtime" ||
                    parent.IsSealed || dispose is not { IsFamily: true, IsVirtual: true, IsFinal: false })
                {
                    throw new TypeLoadException("Invalid Runtime base or disposal contract for " + name);
                }
            }
            using var settings = new BrowserSettings();
            settings.BackgroundColor = 0xff123456;
            if (settings.BackgroundColor != 0xff123456) { throw new InvalidOperationException("Browser setting did not round trip."); }
            settings.Dispose();
            if (!settings.IsDisposed) { throw new InvalidOperationException("Browser settings were not disposed."); }
            return names;
        }

        private static string VerifyDesignerIsolation()
        {
            var forms = Assembly.Load("CefSharp.WinForms");
            const string server = "Microsoft.DotNet.DesignTools.Server";
            var designer = forms.GetReferencedAssemblies().Single(item => item.Name == server);
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, server + ".dll")))
            {
                throw new InvalidOperationException("Design-time server deployed to the runtime fixture.");
            }
            try { forms.GetTypes(); }
            catch (ReflectionTypeLoadException error)
            {
                foreach (var cause in error.LoaderExceptions)
                {
                    if (cause is not FileNotFoundException missing || new AssemblyName(missing.FileName).Name != server) { throw; }
                }
            }
            return designer.FullName;
        }

        private static object[] ResolveReferences(IEnumerable<ReferenceSet> sets)
        {
            return sets.Select(set =>
            {
                var module = Assembly.Load(set.assembly).ManifestModule;
                return new
                {
                    set.assembly,
                    references = set.references.Select(reference => ResolveReference(module, reference)).ToArray(),
                };
            }).ToArray();
        }

        private static object ResolveReference(Module module, Reference reference)
        {
            string target = null;
            string errorType = null;
            string message = null;
            try
            {
                int token = Convert.ToInt32(reference.token, 16);
                var resolved = module.ResolveMember(token);
                target = $"{resolved.Module.Assembly.GetName().Name}: {resolved}";
            }
            catch (Exception error) when (error is TypeLoadException || error is MissingMemberException ||
                                          error is ArgumentException || error is FileLoadException ||
                                          error is FileNotFoundException || error is BadImageFormatException)
            {
                errorType = error.GetType().FullName;
                message = error.Message;
            }

            return new { reference.token, reference.signature, target, errorType, message };
        }

        private static object DescribeAssembly(Assembly assembly)
        {
            using (var sha256 = SHA256.Create())
            using (var stream = File.OpenRead(assembly.Location))
            {
                return new
                {
                    path = assembly.Location,
                    identity = assembly.FullName,
                    sha256 = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "").ToLowerInvariant(),
                };
            }
        }

        private sealed class ReferenceSet
        {
            public string assembly { get; set; }
            public Reference[] references { get; set; }
        }

        private sealed class Reference
        {
            public string token { get; set; }
            public string signature { get; set; }
        }

        private sealed class Handler : IRequestContextHandler
        {
            public int Calls { get; private set; }
            public string Marker { get; private set; }

            public void OnRequestContextInitialized(IRequestContext requestContext)
            {
                throw new InvalidOperationException("Unexpected initialization callback.");
            }

            public IResourceRequestHandler GetResourceRequestHandler(IBrowser browser, IFrame frame, IRequest request,
                bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            {
                if (!isNavigation || isDownload)
                {
                    throw new InvalidOperationException("Unexpected handler arguments.");
                }

                Calls++;
                Marker = requestInitiator;
                disableDefaultHandling = true;
                return null;
            }
        }
    }
}
