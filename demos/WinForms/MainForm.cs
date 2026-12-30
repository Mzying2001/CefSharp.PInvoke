using System;
using System.Drawing;
using System.Media;
using System.Threading.Tasks;
using System.Windows.Forms;
using CefSharp.WinForms;

namespace CefSharp.PInvoke.Demos.WinForms
{
    internal sealed class MainForm : Form
    {
        private sealed class BrowserLifetime : CefSharp.Handler.LifeSpanHandler
        {
            internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void OnBeforeClose(IWebBrowser control, IBrowser browser)
            {
                if (!browser.IsPopup) { Closed.TrySetResult(); }
            }
        }

        private readonly BrowserLifetime lifetime = new BrowserLifetime();
        private bool closeRequested;
        private bool readyToClose;
        private readonly ChromiumWebBrowser browser;
        private readonly Button back = new Button { Text = "Back", AutoSize = true, Enabled = false };
        private readonly Button forward = new Button { Text = "Forward", AutoSize = true, Enabled = false };
        private readonly Button reload = new Button { Text = "Reload", AutoSize = true, Enabled = false };
        private readonly Button stop = new Button { Text = "Stop", AutoSize = true, Enabled = false };
        private readonly TextBox address = new TextBox { AccessibleName = "Address", Anchor = AnchorStyles.Left | AnchorStyles.Right, Enabled = false };
        private string currentAddress = BrowserNavigation.HomeAddress;

        internal MainForm()
        {
            Text = "CefSharp.PInvoke - WinForms";
            ClientSize = new Size(1200, 800);
            MinimumSize = new Size(440, 280);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;

            browser = new ChromiumWebBrowser(currentAddress) { Dock = DockStyle.Fill, Margin = Padding.Empty, LifeSpanHandler = lifetime };
            browser.IsBrowserInitializedChanged += OnBrowserInitializedChanged;
            browser.AddressChanged += OnAddressChanged;
            browser.LoadingStateChanged += OnLoadingStateChanged;

            back.Click += (sender, args) => browser.Back();
            forward.Click += (sender, args) => browser.Forward();
            reload.Click += (sender, args) => browser.Reload();
            stop.Click += (sender, args) => browser.Stop();
            address.Text = currentAddress;
            address.KeyDown += OnAddressKeyDown;
            address.LostFocus += (sender, args) => address.Text = currentAddress;

            var layout = new TableLayoutPanel { ColumnCount = 5, RowCount = 2, Dock = DockStyle.Fill };
            for (var i = 0; i < 4; i++)
            {
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            }
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(back, 0, 0);
            layout.Controls.Add(forward, 1, 0);
            layout.Controls.Add(reload, 2, 0);
            layout.Controls.Add(stop, 3, 0);
            layout.Controls.Add(address, 4, 0);
            layout.Controls.Add(browser, 0, 1);
            layout.SetColumnSpan(browser, 5);
            Controls.Add(layout);
        }

        private void OnAddressKeyDown(object sender, KeyEventArgs args)
        {
            if (args.KeyCode != Keys.Enter)
            {
                return;
            }

            args.SuppressKeyPress = true;
            if (!BrowserNavigation.TryGetAddress(address.Text, out var url))
            {
                SystemSounds.Beep.Play();
                return;
            }

            browser.Load(url.AbsoluteUri);
            browser.Focus();
        }

        private void OnBrowserInitializedChanged(object sender, EventArgs args)
        {
            UpdateToolbar(() => reload.Enabled = address.Enabled = browser.IsBrowserInitialized);
        }

        private void OnAddressChanged(object sender, AddressChangedEventArgs args)
        {
            UpdateToolbar(() =>
            {
                currentAddress = args.Address;
                if (!address.Focused)
                {
                    address.Text = currentAddress;
                }
            });
        }

        private void OnLoadingStateChanged(object sender, LoadingStateChangedEventArgs args)
        {
            UpdateToolbar(() =>
            {
                back.Enabled = args.CanGoBack;
                forward.Enabled = args.CanGoForward;
                stop.Enabled = args.IsLoading;
            });
        }

        private void UpdateToolbar(Action update)
        {
            // CEF callbacks can arrive on a different thread, including during disposal.
            if (!IsHandleCreated || IsDisposed)
            {
                return;
            }
            try
            {
                BeginInvoke(update);
            }
            catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed)
            {
            }
        }

        protected override async void OnFormClosing(FormClosingEventArgs args)
        {
            base.OnFormClosing(args);
            if (args.Cancel || readyToClose || !browser.IsBrowserInitialized) { return; }

            // Keep the parent HWND and its message loop alive through the native close callback.
            args.Cancel = true;
            if (closeRequested) { return; }
            closeRequested = true;
            await Task.Yield();
            browser.Dispose();
            await Task.WhenAny(lifetime.Closed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            readyToClose = true;
            if (!IsDisposed) { Close(); }
        }

        protected override void OnFormClosed(FormClosedEventArgs args)
        {
            browser.IsBrowserInitializedChanged -= OnBrowserInitializedChanged;
            browser.AddressChanged -= OnAddressChanged;
            browser.LoadingStateChanged -= OnLoadingStateChanged;
            base.OnFormClosed(args);
        }
    }
}
