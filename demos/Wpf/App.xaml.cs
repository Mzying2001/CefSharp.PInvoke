using System;
using System.Windows;
using CefSharp.Wpf;

namespace CefSharp.PInvoke.Demos.Wpf
{
    public partial class App : Application
    {
        private bool cefInitialized;

        protected override void OnStartup(StartupEventArgs args)
        {
            base.OnStartup(args);
            try
            {
                var app = new BrowserApplication();
                using (var settings = new CefSettings())
                {
                    cefInitialized = app.Initialize(settings, "Wpf");
                    if (!cefInitialized)
                    {
                        Shutdown(0);
                        return;
                    }
                }

                var window = new MainWindow();
                MainWindow = window;
                window.Show();
                app.WindowShown(() =>
                {
                    if (!window.IsVisible) { return; }
                    if (window.WindowState == WindowState.Minimized) { window.WindowState = WindowState.Normal; }
                    window.Activate();
                });
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "CefSharp.PInvoke WPF Demo", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs args)
        {
            try
            {
                if (cefInitialized)
                {
                    BrowserApplication.Shutdown();
                }
            }
            finally
            {
                base.OnExit(args);
            }
        }
    }
}
