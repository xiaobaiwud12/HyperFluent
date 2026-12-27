using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record XiaomiProfile(bool LoggedIn, string? Id, string? Name, Uri? Avatar)
    {
        internal static XiaomiProfile Parse(JsonElement data)
        {
            var state = data.GetProperty("is_login").ToString();
            if (state is "0" or "False") return new(false, null, null, null);
            if (state is not ("1" or "True")) throw new InvalidDataException("小米账号返回了未知的登录状态。");
            string? Field(string key) => data.TryGetProperty(key, out var item) &&
                item.ValueKind is JsonValueKind.String or JsonValueKind.Number && !string.IsNullOrWhiteSpace(item.ToString())
                ? item.ToString() : null;
            var url = Field("user_icon") ?? Field("icon");
            var avatar = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.EndsWith(".mi-img.com", StringComparison.OrdinalIgnoreCase)
                ? uri : null;
            return new(true, Field("user_id"), Field("user_name"), avatar);
        }
    }

    private XiaomiProfile? profile;
    private Task? profileRead;
    private string? profileError;
    private BitmapImage? avatarImage;

    private FrameworkElement AccountAvatar(double size) => profile is { LoggedIn: true }
        ? new PersonPicture { Width = size, Height = size, DisplayName = profile.Name ?? "小米账号", ProfilePicture = avatarImage }
        : Art.Icon("account", size);

    private void SetProfile(XiaomiProfile? value)
    {
        if (quitting || profile == value) return;
        profile = value;
        avatarImage = value?.Avatar is { } uri ? new BitmapImage(uri) : null;
        HomeAccount.Content = AccountAvatar(34);
        string action = profile?.LoggedIn == false ? "登录小米账号" : "账号设置";
        AutomationProperties.SetName(HomeAccount, action);
        ToolTipService.SetToolTip(HomeAccount, action);
        if (Configuring && setup.Step == SetupStep.Account) SetupCards.Children[0] = AccountPanel();
    }

    private async Task LoadRunningProfile(ContentControl? avatar = null)
    {
        if (profile == null && profileError == null && manager.ProcessStatus("XiaomiHost") == "运行中")
            await LoadProfileForDisplay();
        if (!quitting && avatar != null && avatar.IsLoaded) avatar.Content = AccountAvatar(22);
    }

    private async Task LoadProfileForDisplay()
    {
        try { await RefreshProfile(); }
        catch (Exception error) when (IsOperationError(error))
        {
            profileError = error.Message;
        }
        if (quitting) return;
        if (Configuring && setup.Step == SetupStep.Account) SetupCards.Children[0] = AccountPanel();
        else if (Configuring && setup.Step == SetupStep.Finish && !LocalSetup) SetupCards.Children[1] = SetupAccountSummary();
        else if (!localView && Settings.Visibility == Visibility.Visible)
            AccountCard.Content = AccountPanel();
    }

    private async Task RefreshProfile()
    {
        if (profileRead != null)
        {
            await profileRead;
            return;
        }
        profileError = null;
        try { await (profileRead = ReadProfile()); }
        finally { profileRead = null; }
    }

    private async Task ReadProfile()
    {
        if (!manager.Ready || !ConsentGiven || AccountServiceUnavailable)
        {
            SetProfile(null);
            return;
        }
        XiaomiProfile? current = null;
        try { current = XiaomiProfile.Parse(await manager.BusinessAsync("get_login_info", new { })); }
        catch (OperationCanceledException)
        {
            profileError = "小米账号状态查询超时。请刷新账号状态，若刚启用账号服务仍超时，请重启电脑后重试。";
            throw new TimeoutException(profileError);
        }
        finally { SetProfile(current); }
    }

    private Grid AccountPanel()
    {
        var card = new Grid { Style = (Style)Root.Resources["Panel"], ColumnSpacing = 12 };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition());
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.Children.Add(AccountAvatar(40));
        string detail = profile?.LoggedIn switch
        {
            true when signedIn == false => "账号已登录，互联尚未就绪。",
            true => "已登录小米账号。",
            false => "尚未登录小米账号。",
            _ when !manager.Ready => "请先连接小米电脑管家运行时。",
            _ when AccountServiceUnavailable => "登录前需启用小米账号服务。仅互传可跳过。",
            _ when !ConsentGiven => "请先在原版管家确认隐私政策。",
            _ when profileError != null => profileError,
            _ when profileRead != null => "正在查询小米账号状态…",
            _ => "尚未确认小米账号状态。"
        };
        var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = profile?.Name ?? "小米账号", TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = detail, Style = (Style)Root.Resources["Detail"] });
        Grid.SetColumn(info, 1);
        card.Children.Add(info);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var menu = new MenuFlyout();
        void Option(string text, Symbol icon, Func<Task> command)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new SymbolIcon(icon) };
            item.Click += async (_, _) => await Execute(command);
            menu.Items.Add(item);
        }
        if (profile is { LoggedIn: true })
        {
            Option("管理小米账号", Symbol.Contact, async () =>
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(new Uri("https://account.xiaomi.com/")))
                    throw new InvalidOperationException("无法打开小米账号管理页面。");
            });
        }
        else
        {
            var login = new Button { Content = AccountServiceUnavailable ? "启用并登录" : "登录", IsEnabled = manager.Ready };
            login.Click += async (_, _) => await Execute(LoginAccount);
            actions.Children.Add(login);
        }
        Option("刷新账号状态", Symbol.Refresh, RefreshProfile);
        Option("原版授权与设置", Symbol.Setting, () => SwitchToManager("--settings"));
        if (profile is { LoggedIn: true } current)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Option("退出登录", Symbol.LeaveChat, () => LogoutAccount(current));
        }
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu, IsEnabled = manager.Ready,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        AutomationProperties.SetName(more, "更多账号操作");
        ToolTipService.SetToolTip(more, "更多");
        actions.Children.Add(more);
        Grid.SetColumn(actions, 2);
        card.Children.Add(actions);
        return card;
    }

    private async void OpenHomeAccount(object sender, RoutedEventArgs args)
    {
        if (profile?.LoggedIn == false) await Execute(LoginAccount);
        else ViewAccount(sender, args);
    }

    private async Task LoginAccount()
    {
        if (!await EnsureAccount() || !await AllowShare()) return;
        await RefreshProfile();
        if (profile is not { LoggedIn: false }) return;
        Show("请在小米官方窗口完成登录。可关闭该窗口取消。");
        DiagnosticHistory.Record(DiagnosticStep.Login, DiagnosticResult.Started);
        try { await manager.RequestLoginAsync(); }
        catch (OperationCanceledException)
        {
            DiagnosticHistory.Record(DiagnosticStep.Login, DiagnosticResult.Timeout);
            Show("等待小米登录超时，请刷新账号状态后再试。", InfoBarSeverity.Warning);
            return;
        }
        catch (Exception error)
        {
            DiagnosticHistory.Failure(DiagnosticStep.Login, error);
            throw;
        }
        await RefreshProfile();
        DiagnosticHistory.Record(DiagnosticStep.Login, profile?.LoggedIn switch
        {
            true => DiagnosticResult.Confirmed,
            false => DiagnosticResult.NotConfirmed,
            null => DiagnosticResult.Unknown
        });
        if (profile?.LoggedIn != true)
        {
            Show("尚未完成登录。可重试或在「更多」中打开原版授权与设置。");
            return;
        }
        Show("已登录小米账号。", InfoBarSeverity.Success);
        if (manager.Listening) await ReadAccountDevices();
    }

    private async Task LogoutAccount(XiaomiProfile account)
    {
        if (!await Confirm("退出小米账号", "这会退出本机小米电脑管家的账号，影响同账号设备和互联功能。", "退出登录")) return;
        await RefreshProfile();
        if (account.Id == null || profile?.Id != account.Id)
            throw new InvalidOperationException("无法确认仍为同一账号，未退出。请核对账号信息。");
        if (manager.Listening) await RequireIdleShare();
        else if (manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") != "未运行")
            throw new InvalidOperationException("互联由其他客户端管理，请在原版管家中退出登录。");
        await manager.RequestLogoutAsync();
        await RefreshProfile();
        if (profile?.LoggedIn != false) throw new InvalidOperationException("未能确认退出，请刷新账号状态。");
        livePins = null;
        ApplyAccountDevices(null);
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        Show("已退出小米账号。", InfoBarSeverity.Success);
    }
}
