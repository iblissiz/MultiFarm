using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MultiFarm.Core;

namespace MultiFarm;

/// <summary>
/// Nexus page embedded in the launcher (for free accounts). The user logs in once and presses "Slow download";
/// the resulting nxm:// link or file download is captured here instead of leaving the app.
/// </summary>
public class NexusBrowserWindow : Window
{
    private readonly WebView2 _web = new();
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Width = 180, Height = 6, Margin = new Thickness(12, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly string _startUrl;
    private bool _done;

    public NxmLink? Link { get; private set; }
    /// <summary>User chose to stop a batch update.</summary>
    public bool CancelAll { get; private set; }
    private readonly string? _caption;
    public string? DownloadedFile { get; private set; }

    public static string ProfileDir => Path.Combine(Store.DataRoot, "webview");

    public NexusBrowserWindow(int modId, int fileId, string modName, string? caption = null, bool batch = false)
    {
        _caption = caption;
        _startUrl = Nexus.FilesPageUrl(modId, fileId);
        Title = $"Nexus — {modName}";
        Width = 1150;
        Height = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.FindResource("Bg");
        Foreground = (Brush)Application.Current.FindResource("Fg");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;

        var bar = new Border
        {
            Background = (Brush)Application.Current.FindResource("Panel"),
            BorderBrush = (Brush)Application.Current.FindResource("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10)
        };
        var dock = new DockPanel();
        if (batch)
        {
            var stop = new Button { Content = "Tümünü durdur", Margin = new Thickness(8, 0, 0, 0) };
            stop.Click += (_, _) => { CancelAll = true; Close(); };
            DockPanel.SetDock(stop, Dock.Right);
            dock.Children.Add(stop);
        }
        var close = new Button { Content = batch ? "Bu modu atla" : "Kapat", Margin = new Thickness(12, 0, 0, 0) };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(_progress, Dock.Right);
        dock.Children.Add(close);
        dock.Children.Add(_progress);
        dock.Children.Add(_status);
        bar.Child = dock;

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_web);
        Content = root;

        SetHint();
        Loaded += async (_, _) => await Init();
    }

    private void SetHint() =>
        _status.Text = (_caption != null ? _caption + "\n" : "") + "Nexus hesabınıza giriş yapın (ilk seferde), sonra yeşil çerçeveli \"Slow download\" düğmesine basın — " +
                       "dosya otomatik olarak indirilip kurulacak. Tarayıcıya çıkmanız gerekmez.";

    private async Task Init()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, ProfileDir);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            _status.Text = "Gömülü tarayıcı açılamadı (WebView2): " + ex.Message;
            return;
        }

        var core = _web.CoreWebView2;
        core.NavigationStarting += (_, e) =>
        {
            if (IsNxm(e.Uri)) { e.Cancel = true; Capture(e.Uri); }
        };
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            if (IsNxm(e.Uri)) { e.Cancel = true; Capture(e.Uri); }
        };
        core.NewWindowRequested += (_, e) =>
        {
            // keep popups (login etc.) inside this view
            if (IsNxm(e.Uri)) Capture(e.Uri);
            else core.Navigate(e.Uri);
            e.Handled = true;
        };
        core.DownloadStarting += OnDownloadStarting;
        core.NavigationCompleted += async (_, _) =>
        {
            try { await core.ExecuteScriptAsync(HighlightScript); } catch { }
        };
        core.Navigate(_startUrl);
    }

    /// <summary>
    /// Scrolls the "Slow download" button into view and outlines it so the user can find it at once.
    /// It never clicks — Nexus requires free users to start the download themselves.
    /// </summary>
    private const string HighlightScript = """
        (function () {
          if (window.__mfHighlight) return; window.__mfHighlight = true;
          var css = document.createElement('style');
          css.textContent = '@keyframes mfPulse{0%,100%{box-shadow:0 0 0 4px #5DAE48,0 0 18px 6px rgba(93,174,72,.8)}50%{box-shadow:0 0 0 4px #5DAE48,0 0 4px 1px rgba(93,174,72,.3)}}' +
                            '.mf-target{animation:mfPulse 1.2s ease-in-out infinite!important;border-radius:6px!important;position:relative;z-index:9999}';
          document.head.appendChild(css);
          var tries = 0;
          var timer = setInterval(function () {
            tries++;
            var els = Array.from(document.querySelectorAll('button, a, span'));
            var btn = els.find(function (e) { return /slow\s*download/i.test(e.textContent || '') && e.offsetParent !== null; });
            if (btn) {
              var target = btn.closest('button, a') || btn;
              target.classList.add('mf-target');
              target.scrollIntoView({ block: 'center', behavior: 'smooth' });
              clearInterval(timer);
            } else if (tries > 40) clearInterval(timer);
          }, 250);
        })();
        """;

    private static bool IsNxm(string? uri) => uri?.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase) == true;

    private void Capture(string uri)
    {
        if (_done) return;
        var link = NxmLink.TryParse(uri);
        if (link == null) return;
        _done = true;
        Link = link;
        Dispatcher.BeginInvoke(Close);
    }

    /// <summary>A direct file download (e.g. "Manual download") is saved to temp and handed back for install.</summary>
    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var dir = Path.Combine(Path.GetTempPath(), "MultiFarm_dl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(e.ResultFilePath);
        e.ResultFilePath = Path.Combine(dir, string.IsNullOrWhiteSpace(name) ? "mod.zip" : name);
        e.Handled = true; // hide Edge's download bubble

        var op = e.DownloadOperation;
        _progress.Visibility = Visibility.Visible;
        _status.Text = "İndiriliyor: " + name;
        op.BytesReceivedChanged += (_, _) =>
        {
            if (op.TotalBytesToReceive is { } total && total > 0)
                _progress.Value = op.BytesReceived * 100.0 / total;
        };
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.Completed && !_done)
            {
                _done = true;
                DownloadedFile = op.ResultFilePath;
                Close();
            }
            else if (op.State == CoreWebView2DownloadState.Interrupted)
            {
                _progress.Visibility = Visibility.Collapsed;
                _status.Text = "İndirme yarıda kesildi: " + op.InterruptReason;
            }
        };
    }
}
