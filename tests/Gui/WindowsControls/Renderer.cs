using CefSharp;
using SharedOffScreen;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static int RunRenderer(string[] args)
        {
            // The two backends expose different managed helper entry points.
            string official = Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.Core.dll");
            if (File.Exists(official) && !File.Exists(Path.Combine(AppContext.BaseDirectory, "CefSharp.PInvoke.Hosting.dll")))
            {
                var type = Assembly.LoadFrom(official).GetType("CefSharp.BrowserSubprocess.BrowserSubprocessExecutable", true)!;
                return (int)type.GetMethod("Main", new[] { typeof(IEnumerable<string>), typeof(CefSharp.RenderProcess.IRenderProcessHandler) })!
                    .Invoke(Activator.CreateInstance(type), new object[] { args, new RenderProcessProbe(false) })!;
            }
            var host = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.PInvoke.Hosting.dll"));
            return (int)host.GetType("CefSharp.PInvoke.Hosting.RendererProcess", true)!.GetMethod("Run")!
                .Invoke(null, new object[] { new RenderProcessProbe(true) })!;
        }

        private static async Task VerifyRendererAsync(Window window, string url, IDictionary<string, object> report)
        {
            using var wpf = new CefSharp.Wpf.ChromiumWebBrowser("about:blank");
            var ready = wpf.WaitForInitialLoadAsync();
            window.Content = wpf;
            await Within(ready, "WPF renderer");
            report["WPF"] = await RenderProcessProbe.VerifyAsync(wpf, url);
            using var form = new Forms.Form();
            using var forms = new CefSharp.WinForms.ChromiumWebBrowser("about:blank") { Dock = Forms.DockStyle.Fill };
            ready = forms.WaitForInitialLoadAsync();
            form.Controls.Add(forms);
            form.Show();
            await Within(ready, "WinForms renderer");
            report["WinForms"] = await RenderProcessProbe.VerifyAsync(forms, url);
            using var offscreen = new CefSharp.OffScreen.ChromiumWebBrowser("about:blank");
            await Within(offscreen.WaitForInitialLoadAsync(), "OffScreen renderer");
            report["Desktop OffScreen"] = await RenderProcessProbe.VerifyAsync(offscreen, url);
        }
    }
}
