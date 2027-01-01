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
            var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.Core.dll"));
            var type = assembly.GetType("CefSharp.BrowserSubprocess.BrowserSubprocessExecutable", true)!;
            // Only the managed implementation supports the expired-context safety probe.
            var probe = new RenderProcessProbe(File.Exists(Path.Combine(AppContext.BaseDirectory, "Backend.Platform.dll")));
            return (int)type.GetMethod("Main", new[] { typeof(IEnumerable<string>), typeof(CefSharp.RenderProcess.IRenderProcessHandler) })!
                .Invoke(Activator.CreateInstance(type), new object[] { args, probe })!;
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
