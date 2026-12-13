using System;
using System.Media;
using System.Windows;
using System.Windows.Input;

namespace CefSharp.PInvoke.Demos.Wpf
{
    public partial class MainWindow : Window
    {
        private bool closed;
        private string currentAddress = BrowserNavigation.HomeAddress;

        public MainWindow()
        {
            InitializeComponent();
            AddressBox.Text = currentAddress;
            Browser.Address = currentAddress;
        }

        private void OnBackClick(object sender, RoutedEventArgs args) => Browser.Back();

        private void OnForwardClick(object sender, RoutedEventArgs args) => Browser.Forward();

        private void OnReloadClick(object sender, RoutedEventArgs args) => Browser.Reload();

        private void OnStopClick(object sender, RoutedEventArgs args) => Browser.Stop();

        private void OnAddressKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key != Key.Enter)
            {
                return;
            }

            args.Handled = true;
            if (!BrowserNavigation.TryGetAddress(AddressBox.Text, out var url))
            {
                SystemSounds.Beep.Play();
                return;
            }

            Browser.Load(url.AbsoluteUri);
            Browser.Focus();
        }

        private void OnAddressLostFocus(object sender, KeyboardFocusChangedEventArgs args)
        {
            AddressBox.Text = currentAddress;
        }

        private void OnBrowserInitializedChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            ReloadButton.IsEnabled = AddressBox.IsEnabled = (bool)args.NewValue;
        }

        private void OnAddressChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            currentAddress = (string)args.NewValue;
            if (!AddressBox.IsKeyboardFocusWithin)
            {
                AddressBox.Text = currentAddress;
            }
        }

        private void OnLoadingStateChanged(object sender, LoadingStateChangedEventArgs args)
        {
            // LoadingStateChanged arrives on the CEF UI thread.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!closed)
                {
                    BackButton.IsEnabled = args.CanGoBack;
                    ForwardButton.IsEnabled = args.CanGoForward;
                    StopButton.IsEnabled = args.IsLoading;
                }
            }));
        }

        protected override void OnClosed(EventArgs args)
        {
            closed = true;
            Browser.IsBrowserInitializedChanged -= OnBrowserInitializedChanged;
            Browser.AddressChanged -= OnAddressChanged;
            Browser.LoadingStateChanged -= OnLoadingStateChanged;
            Browser.Dispose();
            base.OnClosed(args);
        }
    }
}
