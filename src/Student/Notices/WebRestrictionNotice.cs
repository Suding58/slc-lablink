using System.Diagnostics;
using Classroom.Client;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Classroom.Student;

internal sealed class WebRestrictionNotice(string cache) : IDisposable
{
    private WebNoticeWindow? banner;
    private AccessSettings? displayed;
    private string? displayedDomain;
    private nint browser;
    private long releaseAt;

    public void Update(nint window, string? process, AccessSettings settings, BrowserAddress? address)
    {
        var mode = settings.Web;
        if (mode == AccessMode.Open) { Dispose(); return; }
        // A WebView click can briefly focus the notice itself.
        if (banner is { Visible: true } && banner.Handle == window && displayed == settings &&
            ForegroundEvents.VisibleWindow(browser)) return;
        if (!BrowserDomains.BlockAllTarget(process) ||
            mode != AccessMode.BlockAll && (address is null || !address.IsRestricted(settings)))
        {
            Hide();
            return;
        }

        var bounds = ForegroundEvents.BrowserContent(window);
        if (bounds.IsEmpty) { Hide(); return; }
        var domain = mode == AccessMode.BlockAll ? null : address?.Domain;
        if (banner is not { IsDisposed: false } || displayed != settings || domain != displayedDomain)
        {
            Dispose();
            displayed = settings;
            displayedDomain = domain;
            banner = new WebNoticeWindow(new WebBlockPage(settings, domain), bounds, cache);
        }
        browser = window;
        if (banner.Bounds != bounds) banner.Bounds = bounds;
        if (!banner.Visible) banner.Show();
    }

    public void Hide()
    {
        if (banner is null) return;
        if (banner.Visible)
        {
            banner.Hide();
            releaseAt = Environment.TickCount64 + 15_000;
        }
        else if (Environment.TickCount64 >= releaseAt) Dispose();
    }

    public void Dispose()
    {
        banner?.Dispose();
        banner = null;
        displayed = null;
        displayedDomain = null;
        browser = 0;
    }

    // Paint the native notice synchronously, even on the first WebView2 cold start.
    private sealed class WebNoticeWindow : RestrictionNotice
    {
        private readonly WebBlockPage page;
        private readonly string cache;
        private WebView2? view;

        public WebNoticeWindow(WebBlockPage page, Rectangle bounds, string cache)
            : base(page.Title, "เปลี่ยนแท็บหรือติดต่อผู้ดูแลหากต้องการเข้าเว็บไซต์นี้",
                ["global", "lock-keyhole"], bounds, fullScreen: true, warning: true)
        {
            this.page = page;
            this.cache = cache;
            var loading = false;
            VisibleChanged += async (_, _) =>
            {
                // The native cover is already visible. Avoid starting WebView2
                // when the browser can display the real notice in the tab.
                if (!Visible || loading || view != null) return;
                loading = true;
                await Task.Delay(450);
                if (!IsDisposed && Visible) await LoadPage();
                loading = false;
            };
        }

        private async Task LoadPage()
        {
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: cache);
                if (IsDisposed) return;
                view = new WebView2 { Visible = false, Dock = DockStyle.Fill, TabStop = false,
                    AllowExternalDrop = false, DefaultBackgroundColor = BackColor };
                Controls.Add(view);
                await view.EnsureCoreWebView2Async(environment);
                if (IsDisposed) return;
                var core = view.CoreWebView2;
                core.Settings.IsScriptEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.NewWindowRequested += (_, e) => e.Handled = true;
                var loadingNotice = true;
                core.NavigationStarting += (_, e) =>
                {
                    // NavigateToString is reported as a data URI by current runtimes.
                    if (loadingNotice && !e.IsUserInitiated && (e.Uri == "about:blank" ||
                        e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
                    {
                        loadingNotice = false;
                        return;
                    }
                    e.Cancel = true;
                    if (Visible && e.IsUserInitiated && page.Destination(e.Uri) is { } destination)
                        OpenApproved(destination);
                };
                core.NavigationCompleted += (_, e) =>
                {
                    if (!IsDisposed && e.IsSuccess) view.Visible = true;
                };
                core.ProcessFailed += (_, _) => { if (!IsDisposed) view.Visible = false; };
                core.NavigateToString(page.Html);
            }
            catch (Exception error)
            {
                if (!IsDisposed) Program.Journal.Write("web_notice_failed", error: error);
            }
        }

        private static void OpenApproved(Uri destination)
        {
            try
            {
                using var opened = Process.Start(new ProcessStartInfo(destination.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Program.Journal.Write("web_notice_link_failed", error: error);
            }
        }
    }
}
