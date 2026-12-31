using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record ModuleChoice(string Key, string Name, string Detail, bool Enabled);
    private sealed record ModuleReview(string Message, Dictionary<string, bool> Targets);
    private static readonly string[] Presets = ["自定义", "完整体验", "智能互联", "仅小米互传"];

    private static bool InPreset(int preset, string key) => preset switch
    {
        1 => true,
        2 => key is "connection" or "deviceInfo" or "devicePin" or "miDrop" or "handoff"
            or "smartDesktop" or "padMirrorClone" or "padMirrorExtend" or "padShare" or "clipboardSync"
            or "lowPowerNotification" or "powerSavingMode" or "netCollab",
        3 => key == "miDrop",
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };

    private async Task<ModuleChoice[]> ReadModuleChoices()
    {
        var catalog = await manager.InvokeAsync("featureSettings.getAll", new { });
        return catalog.GetProperty("features").EnumerateArray().Select(item => new ModuleChoice(
            item.GetProperty("key").GetString()!, item.GetProperty("name").GetString()!,
            item.GetProperty("description").GetString()!, item.GetProperty("enabled").GetBoolean())).ToArray();
    }

    private async Task RequireModuleStart(string tool)
    {
        var modules = await ReadModuleChoices();
        if (!ModuleAccess.CanStart(tool, key => modules.Any(item => item.Key == key && item.Enabled)))
            throw new InvalidOperationException("所需功能已关闭或当前不可用，请在「设置 → 功能管理」中核对。");
    }

    private async void ChoosePreset(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        var modules = await ReadModuleChoices();
        var updates = await PreviewModules(modules);
        if (updates is { Length: > 0 }) await ApplyModules(updates);
    });

    private async Task<ModuleChoice[]?> PreviewModules(ModuleChoice[] modules, ModuleReview? review = null)
    {
        var preset = new ComboBox
        {
            ItemsSource = Presets,
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(preset, "功能预设");
        var summary = new TextBlock { Style = (Style)Root.Resources["Detail"] };
        var dependencies = new TextBlock { Style = (Style)Root.Resources["Detail"] };
        var list = new StackPanel();
        var body = new StackPanel { Spacing = 4, MinWidth = 316, Children =
        {
            preset, summary,
            new ScrollViewer { Content = list, MaxHeight = 288, Padding = new Thickness(0, 0, 14, 0) },
            dependencies
        } };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = review == null ? "功能预设" : "核对未完成的更改",
            Content = body, PrimaryButtonText = Configuring ? "确认并继续" : "应用更改", CloseButtonText = "取消",
            PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"], IsPrimaryButtonEnabled = false
        };
        if (review != null)
        {
            body.Children.Insert(0, new TextBlock { Text = review.Message, TextWrapping = TextWrapping.Wrap });
            dialog.CloseButtonText = "保留现状";
        }
        var choices = new Dictionary<ModuleChoice, (CheckBox Check, TextBlock Change)>();
        void Preview()
        {
            int enable = 0, disable = 0;
            foreach (var (module, (check, change)) in choices)
            {
                bool enabled = check.IsChecked == true;
                bool applied = review != null && review.Targets.TryGetValue(module.Key, out bool target) && module.Enabled == target;
                change.Text = enabled != module.Enabled ? (enabled ? "将开启" : "将关闭") : applied ? "已生效" : "";
                if (enabled && !module.Enabled) enable++;
                if (!enabled && module.Enabled) disable++;
            }
            var selected = choices.Where(pair => pair.Value.Check.IsChecked == true).Select(pair => pair.Key.Key).ToArray();
            summary.Text = $"已选 {selected.Length} / {choices.Count} 项    ·    开启 {enable} 项，关闭 {disable} 项";
            dependencies.Text = DriverSummary(key => selected.Contains(key)) + "这里只调整模块开关，不安装或移除驱动。登录和剪贴板同步需单独设置。";
            dialog.IsPrimaryButtonEnabled = Configuring || enable + disable > 0;
        }
        foreach (var module in modules.OrderByDescending(item => review?.Targets.ContainsKey(item.Key) == true)
            .ThenByDescending(item => item.Key == "miDrop"))
        {
            bool selected = review != null && review.Targets.TryGetValue(module.Key, out bool target) ? target : module.Enabled;
            var check = ModuleCheck(module.Key, module.Name, selected);
            check.Click += (_, _) => { preset.SelectedIndex = 0; Preview(); };
            var change = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Style = (Style)Root.Resources["Detail"] };
            choices.Add(module, (check, change));
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(change, 1);
            row.Children.Add(check);
            row.Children.Add(change);
            list.Children.Add(row);
        }
        preset.SelectionChanged += (_, _) =>
        {
            if (preset.SelectedIndex <= 0) return;
            foreach (var (module, row) in choices)
                row.Check.IsChecked = InPreset(preset.SelectedIndex, module.Key);
            Preview();
        };
        if (Configuring && review == null)
        {
            preset.SelectedIndex = setup.Preset;
            foreach (var (module, row) in choices)
                row.Check.IsChecked = setup.Planned(module.Key) ?? module.Enabled;
            var unavailable = SetupModules.Where(item => setup.Planned(item.Key) == true && !modules.Any(module => module.Key == item.Key));
            string missing = string.Join("、", unavailable.Select(item => item.Name));
            if (missing.Length > 0)
                body.Children.Add(new TextBlock { Text = $"当前宿主未提供：{missing}。不更改这些模块。", TextWrapping = TextWrapping.Wrap });
        }
        Preview();
        Busy.Visibility = Visibility.Collapsed;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            if (Configuring)
            {
                setup.Preset = preset.SelectedIndex;
                setup.Choices.Clear();
                setup.Selection = choices.Where(pair => pair.Value.Check.IsChecked == true).Select(pair => pair.Key.Key).ToArray();
                SaveSetup();
            }
            return choices.Where(pair => pair.Key.Enabled != pair.Value.Check.IsChecked).Select(pair => pair.Key).ToArray();
        }
        finally { Busy.Visibility = Visibility.Visible; }
    }

    private async Task CheckModuleBatch(ModuleChoice[] updates)
    {
        foreach (var module in updates.Where(module => module.Enabled)) CheckModuleDisable(module.Key);
        if (updates.Any(module => module.Enabled))
        {
            await LoadTasks();
            if (creatingSend != null || requests.Count != 0 || taskDetails.Count != 0 || manager.ClipboardBusy)
                throw new InvalidOperationException("仍有传输任务或待接收请求，结束后再关闭模块。");
        }
        var current = (await ReadModuleChoices()).ToDictionary(module => module.Key);
        if (updates.Any(module => current.GetValueOrDefault(module.Key) != module))
        {
            await ReadFeatures();
            throw new InvalidOperationException("模块状态已变化，未应用预设。请重新选择。");
        }
    }

    private async Task<bool> ApplyModules(ModuleChoice[] updates)
    {
        while (updates.Length > 0)
        {
            await CheckModuleBatch(updates);
            int attempted = 0;
            string issue = "";
            foreach (var module in updates)
            {
                attempted++;
                try { await SetModule(module.Key, !module.Enabled); }
                catch (Exception error) when (IsOperationError(error))
                {
                    string reason = error is OperationCanceledException ? "互联响应超时" : error.Message;
                    issue = $"「{module.Name}」：{reason}。";
                    if (attempted < updates.Length) issue += $"后续 {updates.Length - attempted} 项未执行。";
                    break;
                }
            }
            ModuleChoice[] result;
            try { result = await ReadFeatures(); }
            catch (Exception error) when (IsOperationError(error))
            {
                HomeFeatures.Text = "";
                throw new InvalidOperationException($"{issue}无法核对已尝试的 {attempted} 项，请重新读取模块状态。{error.Message}", error);
            }
            var targets = updates.ToDictionary(module => module.Key, module => !module.Enabled);
            if (targets.ContainsKey("powerSavingMode") && result.FirstOrDefault(module => module.Key == "powerSavingMode") is { } power)
                SetSharePreference(power.Enabled);
            int applied = result.Count(module => targets.TryGetValue(module.Key, out bool target) && module.Enabled == target);
            try { await RefreshQuickModules(targets.Keys); }
            catch (Exception error) when (IsOperationError(error))
            {
                issue += $"控制中心刷新失败：{error.Message}。";
            }
            if (applied == updates.Length)
            {
                Show($"{issue}已核对 {applied} 项更改均生效。", issue.Length == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                return true;
            }
            var missing = updates.Where(module => !result.Any(item => item.Key == module.Key)).Select(module => module.Name).ToArray();
            if (missing.Length > 0) issue += $"未返回：{string.Join("、", missing)}。";
            if (result.Length == 0) throw new InvalidOperationException($"{issue}未能核对模块状态，请检查互联服务。");
            var review = new ModuleReview($"已生效 {applied} / {updates.Length} 项。{issue}只会提交下方标有变更的项目。", targets);
            var remaining = await PreviewModules(result, review);
            if (remaining == null) return false;
            updates = remaining;
        }
        return true;
    }

    private async Task RefreshQuickModules(IEnumerable<string> keys)
    {
        if (quickWindow == null) return;
        if (quickFiles != null)
        {
            if (quickSend == null && keys.Contains("miDrop")) await LoadTargets();
            return;
        }
        if (IsDevicePicker(quickPage) && keys.Contains("connection"))
        {
            await LoadQuickSettings(quickPage);
            return;
        }
        if (quickPage == "share" && keys.Contains("miDrop") || keys.Any(key => quickPage == key || quickPage == "connection" && key is "powerSavingMode" or "lowPowerNotification" or "telephoneCooperation" or "earphoneQuickConnect"))
            await LoadQuickSettings(quickPage);
    }
}
