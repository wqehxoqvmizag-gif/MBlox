using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private const string WardrobeUrl = "https://www.roblox.com/my/avatar";
    private static string WardrobeHint => Words.T("Выберите вещь, чтобы надеть или снять её. Roblox сохраняет изменения сразу.");
    // Only the appearance and the preview mode are adjusted. Roblox owns the item controls.
    private const string EditorLayout = """
        (() => {
          if (location.origin !== 'https://www.roblox.com' || !location.pathname.replace(/\/$/,'').endsWith('/my/avatar')) return;
          const style = document.createElement('style');
          style.textContent = `
            html,body,main,.content,.section-content {background:#101116!important;color:#edf0f5!important}
            body {margin:0!important;padding:0!important;scrollbar-color:#454858 #101116}
            .rbx-header,main > .left-nav,.avatar-editor-header,.rbx-left-col,footer,.footer-container,#chat-container {display:none!important}
            .left-nav-offset,.content.seven-column {margin:0!important;padding:0!important;width:100%!important;max-width:none!important}
            .left-wrapper,.right-wrapper {top:0!important}
            .left-wrapper .text-label,.redraw-avatar,.breadcrumb-container li,.breadcrumb-container a {color:#bfc5d6!important}
            .redraw-link,.redraw-link * {color:#c6b6ff!important}
            .right-wrapper, .tab-wrapper, .avatar-tabs-scroller, .avatar-tabs-scroller .nav-tabs,
            .avatar-tabs-scroller .rbx-tab,.avatar-tabs-scroller .rbx-tab>a,.right-wrapper [class*="dropdown"],
            .right-panel [class*="sub-menu"],.right-panel [class*="submenu"] {background-color:#222431!important}
            .right-wrapper :is(a,button,li,span,div),.right-panel [class*="menu"] * {color:#edf0f5!important}
            .right-wrapper :is(a,button):hover,.avatar-tabs-scroller .rbx-tab.active>a {color:#c6b6ff!important;background-color:#39304e!important}
            .right-panel .item-card-thumb {background:#232534!important;border-radius:12px!important}
            .right-panel .item-card-name {color:#edf0f5!important}
            .right-panel .item-card-thumb-container:hover {outline:2px solid #b6a1ff;border-radius:12px}
            .right-panel .item-card-thumb img {object-fit:contain}
            .avatar-tabs-scroller {scrollbar-width:thin}
            .right-wrapper-placeholder,.right-wrapper {max-width:100%!important}
            .right-wrapper button {background-color:#34364a!important}
            .right-wrapper svg {fill:currentColor}
            .right-wrapper [class*="chevron"],.right-wrapper [class*="arrow"] {color:#b6a1ff!important;background-color:#252834!important}
            .avatar-tabs-scroller .rbx-tab.active {box-shadow:inset 0 -3px #b6a1ff}
            .right-panel .item-card-thumb-container:focus-visible {outline:3px solid #b6a1ff}
            .toggle-three-dee {background:#322554!important;color:white!important}
          `;
          document.head.append(style);
          let attempts = 0;
          const timer = setInterval(() => {
            if (++attempts >= 80) clearInterval(timer);
            if (!document.body) return;
            document.body.classList.replace('light-theme','dark-theme');
            document.body.classList.replace('color-mode-light','color-mode-dark');
            const preview = document.querySelector('.avatar-thumbnail button.toggle-three-dee');
            if (!preview || preview.disabled) return;
            clearInterval(timer);
            if (preview.textContent.trim() === '3D') preview.click();
          }, 250);
        })()
        """;

    private WebView2? _wardrobe;
    private long _wardrobeUser;
    private bool _showOutfit;

    private void HideWardrobe()
    {
        AvatarPanel.Visibility = Visibility.Collapsed;
        BrowserHost.Visibility = Visibility.Visible;
        if (_wardrobe != null && _page == 2 && !_showOutfit) _session?.RefreshAvatar();
    }

    private void DisposeWardrobe()
    {
        if (_wardrobe == null) return;
        var old = _wardrobe;
        _wardrobe = null;
        _wardrobeUser = 0;
        HideWardrobe();
        AvatarHost.Children.Remove(old);
        old.Dispose();
    }

    private void ShowOutfit(object sender, RoutedEventArgs e)
    {
        _showOutfit = true;
        _session?.RefreshAvatar();
        HideWardrobe();
        RefreshSession();
    }

    private async void ReloadWardrobe(object sender, RoutedEventArgs e)
    {
        DisposeWardrobe();
        await OpenWardrobeAsync();
    }

    private static bool IsWardrobe(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host != "www.roblox.com" || !uri.IsDefaultPort) return false;
        return uri.AbsolutePath.TrimEnd('/').EndsWith("/my/avatar", StringComparison.OrdinalIgnoreCase);
    }

    private async Task OpenWardrobeAsync()
    {
        if (_closed || _page != 2 || _sessionData is not { Avatar: > 0 } data || _session == null) return;
        if (_wardrobeUser != data.Avatar) DisposeWardrobe();
        BrowserHost.Visibility = Visibility.Collapsed;
        AvatarPanel.Visibility = Visibility.Visible;
        if (_wardrobe != null) return;

        var browser = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(16, 17, 22) };
        _wardrobe = browser;
        _wardrobeUser = data.Avatar;
        AvatarMessage.Text = Words.T("Загружаем ваш инвентарь…");
        AvatarHost.Children.Add(browser);
        try
        {
            await _session.InitializeSiteAsync(browser);
            if (_wardrobe != browser || _closed) return;
            var web = browser.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsZoomControlEnabled = false;
            void FitEditor() => browser.ZoomFactor = Math.Clamp(browser.ActualWidth / 1090, .68, 1);
            browser.SizeChanged += (_, _) => { if (_wardrobe == browser) FitEditor(); };
            FitEditor();
            web.NavigationStarting += (_, e) =>
            {
                if (IsWardrobe(e.Uri)) return;
                e.Cancel = true;
                if (e.IsRedirected && _wardrobe == browser)
                    AvatarMessage.Text = Words.T("Редактор недоступен. Проверьте вход через меню профиля.");
            };
            web.DOMContentLoaded += async (_, _) =>
            {
                if (_wardrobe != browser || _closed || !IsWardrobe(web.Source)) return;
                try { await web.ExecuteScriptAsync(EditorLayout); }
                catch (Exception ex) { RobloxSession.Trace($"Editor layout {ex.GetType().Name}"); }
            };
            web.NavigationCompleted += (_, e) =>
            {
                if (_wardrobe != browser || _closed) return;
                if (!e.IsSuccess || e.HttpStatusCode >= 400)
                {
                    if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                        AvatarMessage.Text = Words.T($"Редактор недоступен · {(e.HttpStatusCode >= 400 ? "HTTP " + e.HttpStatusCode : e.WebErrorStatus.ToString())}");
                    return;
                }
                AvatarMessage.Text = WardrobeHint;
            };
            web.WebResourceResponseReceived += (_, e) =>
            {
                if (_wardrobe != browser || _closed || e.Request.Method is not ("PATCH" or "POST" or "PUT") ||
                    !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) || uri.Host != "avatar.roblox.com" ||
                    !(uri.AbsolutePath == "/v4/avatar" || uri.AbsolutePath.Contains("/avatar/set-"))) return;
                var code = e.Response.StatusCode;
                AvatarMessage.Text = code is >= 200 and < 300 ? Words.T("Roblox принял изменения образа.")
                    : Words.T($"Roblox не подтвердил изменения · HTTP {code}. Проверьте образ.");
                _session?.RefreshAvatar();
            };
            web.ProcessFailed += (_, _) =>
            {
                if (_wardrobe == browser) AvatarMessage.Text = Words.T("Редактор остановлен. Нажмите ↻ для перезагрузки.");
            };
            web.Navigate(WardrobeUrl);
        }
        catch (Exception ex)
        {
            if (_closed || _wardrobe != browser) return;
            RobloxSession.Trace($"Avatar editor {ex.GetType().Name}");
            AvatarMessage.Text = Words.T("Не удалось загрузить инвентарь. Нажмите ↻ для повтора.");
        }
    }
}
