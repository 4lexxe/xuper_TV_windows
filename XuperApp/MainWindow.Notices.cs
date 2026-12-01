using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using XuperCore;

namespace XuperApp;

/// <summary>
/// Noticias del portal — equivalente al NoticeTextView (marquee) + panel de
/// la campana del APK. Poll cada 20 min a get_notice; status=="1" muestra el
/// marquee; la campana lista los avisos inner[].
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _noticeTimer;
    private NoticeInfo? _notice;

    private void StartNoticePolling()
    {
        if (_noticeTimer != null) return;
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(20) };
        _noticeTimer.Tick += async (_, _) => await RefreshNoticesAsync();
        _noticeTimer.Start();
        _ = RefreshNoticesAsync();
    }

    private async Task RefreshNoticesAsync()
    {
        try
        {
            var session = ParseSession(File.ReadAllText(SessionPath));
            var domainsPath = Path.Combine(AppContext.BaseDirectory, "domains.json");
            var info = new DomainResolver(domainsPath).Resolve("notice");
            var domains = new[] { info.First, info.Second }
                .Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
            if (domains.Count == 0) domains.AddRange(NoticeClient.DefaultDomains);

            var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            _notice = await NoticeClient.GetAsync(domains, "com.android.mgstxNF", 1,
                session.Sn, session.UserId, language, _lifetime.Token);
            RenderNotice();
        }
        catch { }
    }

    private void RenderNotice()
    {
        var entries = _notice?.ChannelEntries.ToList() ?? [];
        var unread = entries.Count + (_notice is { Active: true, HasText: true } ? 1 : 0);

        NoticeBell.Visibility = _notice == null || unread == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoticeBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoticeBadgeText.Text = unread.ToString();

        if (_notice is { Active: true, HasText: true } notice)
            ShowMarquee(notice.Info);
        else
            HideMarquee();
    }

    private void ShowMarquee(string text)
    {
        NoticeMarquee.Text = text;
        NoticeBar.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() =>
        {
            NoticeMarqueeTransform.BeginAnimation(TranslateTransform.XProperty, null);
            var host = NoticeCanvas.ActualWidth;
            var width = NoticeMarquee.ActualWidth;
            if (host <= 0 || width <= 0) return;
            var travel = host + width;
            var animation = new DoubleAnimation(host, -width,
                    TimeSpan.FromSeconds(Math.Max(6, travel / 70)))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            NoticeMarqueeTransform.BeginAnimation(TranslateTransform.XProperty, animation);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void HideMarquee()
    {
        NoticeMarqueeTransform.BeginAnimation(TranslateTransform.XProperty, null);
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private sealed record NoticeItemVm(string Info, string ChannelHint, Visibility ChannelVisibility);

    private void NoticeBell_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<NoticeItemVm>();
        if (_notice is { HasText: true } sys)
            items.Add(new NoticeItemVm(sys.Info, "", Visibility.Collapsed));
        foreach (var entry in _notice?.ChannelEntries ?? [])
        {
            var hint = entry.Channels.Count > 0 ? $"Canales: {string.Join(", ", entry.Channels)}" : "";
            items.Add(new NoticeItemVm(entry.Info, hint,
                hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed));
        }
        NoticeItems.ItemsSource = items;
        NoticeEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoticePanel.Visibility = Visibility.Visible;
    }

    private void NoticePanel_Close(object sender, RoutedEventArgs e) =>
        NoticePanel.Visibility = Visibility.Collapsed;

    private void NoticePanel_Backdrop(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        NoticePanel.Visibility = Visibility.Collapsed;
}
