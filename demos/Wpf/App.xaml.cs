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
                using (var settings = new CefSettings())
                {
                    BrowserApplication.Initialize(settings, "Wpf");
                    cefInitialized = true;
                }

                MainWindow = new MainWindow();
                MainWindow.Show();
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
