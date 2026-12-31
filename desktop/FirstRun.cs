using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string LocalMode = DesktopLaunch.LocalMode;
    private const string StandaloneMode = DesktopLaunch.StandaloneMode;
    private const string TakeoverMode = DesktopLaunch.TakeoverMode;
    private const string CoexistMode = DesktopLaunch.CoexistMode;
    private enum SetupStep { Environment, Mode, Source, Features, Plan, Account, Finish }
    private static readonly (string Title, string Icon)[] SetupPages =
    [
        ("环境检测", "laptop"), ("运行方式", "connection"), ("运行时来源", "receive"),
        ("功能选择", "modules"), ("安装确认", "plan"), ("账号与授权", "account"), ("完成配置", "success")
    ];
    private sealed class SetupDraft
    {
        public SetupStep Step { get; set; }
        public string Mode { get; set; } = "";
        public string? Source { get; set; }
        public string Version { get; set; } = ManagerRuntime.Version;
        public int Preset { get; set; }
        public bool? InstallAccount { get; set; }
        public bool InstallDeviceService { get; set; } = true;
        public Dictionary<string, bool> Choices { get; set; } = [];
        public string[]? Selection { get; set; }
        public string[] PendingDriverGroups { get; set; } = [];

        public bool? Planned(string key)
        {
            if (Selection != null) return Selection.Contains(key);
            if (Preset != 0) return InPreset(Preset, key);
            return Choices.TryGetValue(key, out bool enabled) ? enabled : null;
        }
    }

    private SetupDraft setup = new();
    private InstallerPackage? setupPackage;
    private string? setupDeviceModel;
    private string[] setupArguments = [];
    private string setupHardware = "";
    private bool setupDetected;
    private bool localView;
    private bool Configuring => SetupView.Visibility == Visibility.Visible;
    private static string? ConfiguredMode => Registry.GetValue(Preferences, "SetupMode", null) as string;
    private static bool RuntimePresent => ManagerRuntime.HasOfficialClient || Directory.Exists(ManagerRuntime.Managed);
    private bool LocalSetup => setup.Mode == LocalMode;
    private bool OfficialSetup => setup.Mode is TakeoverMode or CoexistMode;
    private bool DefaultToTray => setup.Mode is StandaloneMode or TakeoverMode && ConfiguredMode == null &&
        Registry.GetValue(Preferences, "KeepRunning", null) == null;
    private bool ServicesReady => ManagerRuntime.Interconnect.All(name => manager.Services[name] == "running");
    private bool InstallAccount => setup.InstallAccount ?? (setup.Preset != 3);
    private string[] ConflictingServices() => ManagerRuntime.Interconnect.Where(name =>
        manager.Services[name] == "external" || !RuntimePresent && manager.Services[name] != "missing").ToArray();
    private void SaveSetup() => Registry.SetValue(Preferences, "SetupDraft", JsonSerializer.Serialize(setup));

    private void SetLocalView(bool local)
    {
        localView = local;
        if (local) DeviceServiceLink.Visibility = Visibility.Collapsed;
        var visibility = local ? Visibility.Collapsed : Visibility.Visible;
        HomeNav.Visibility = ComputerNav.Visibility = DevicesNav.Visibility = FeaturesNav.Visibility = RuntimeNav.Visibility = visibility;
        AccountHeading.Visibility = AccountCard.Visibility = FeatureManagement.Visibility = visibility;
        IntegrationHeading.Visibility = ExtensionRow.Visibility = SendToRow.Visibility = visibility;
        StartupSettings.Visibility = local && !HasStartupTransfer ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowSetup(string[] arguments)
    {
        DeviceOffer.IsOpen = false;
        checkDeviceUpgrade = false;
        deviceReviewRequested = false;
        setupArguments = arguments;
        Nav.Visibility = Visibility.Collapsed;
        SetupView.Visibility = Visibility.Visible;
        SetupHeading.Text = "正在检测本机…";
        SetupBack.Visibility = Visibility.Collapsed;
        SetupNext.Content = "重新检测";
        setupDetected = false;
    }

    private async void RestartSetup(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        if (toolClient != null) throw new InvalidOperationException("请先从小米电脑管家托盘退出，等待独立互联恢复后再配置。");
        if (quickWindow != null) throw new InvalidOperationException("请先关闭控制中心或发送窗口后再配置。");
        if (loginWait.IsEnabled) throw new InvalidOperationException("正在等待互联服务启动，请稍后再配置。");
        if (manager.OwnsHost)
        {
            if (!await Confirm("停止互联并重新配置？", "将断开设备连接、关闭剪贴板窗口，并重新核对 HyperFluent 托管的互联服务。官方管家服务不会被停止。如有传输或设备协作，将取消本次操作。", "停止并继续")) return;
            await RequireIdleShare();
            await manager.StopShareAsync();
        }
        await manager.PrepareReconfigurationAsync();
        ShowSetup(pendingFiles is { } selection ? ["--send", .. selection.Paths] : []);
        pendingFiles = null;
        await BeginSetup(null);
    });

    private async Task BeginSetup(string? draft)
    {
        var saved = draft == null ? null : JsonSerializer.Deserialize<SetupDraft>(draft);
        if (!RuntimePresent && ManagerRuntime.Versions.FirstOrDefault(ManagerRuntime.Installed) is { } installed)
            manager.SelectVersion(installed);
        if (!RuntimePresent && saved != null) manager.SelectVersion(saved.Version);
        bool official = ManagerRuntime.HasOfficialClient;
        var initial = new SetupDraft
        {
            Mode = ConfiguredMode switch
            {
                LocalMode => LocalMode,
                CoexistMode when official => CoexistMode,
                TakeoverMode when official => TakeoverMode,
                _ => official ? TakeoverMode : StandaloneMode
            },
            Preset = RuntimePresent ? 0 : 2
        };
        setup = initial;
        if (draft != null)
        {
            if (saved == null || !Enum.IsDefined(saved.Step) || saved.Preset < 0 || saved.Preset >= Presets.Length
                || saved.Mode is not (LocalMode or StandaloneMode or CoexistMode or TakeoverMode))
                throw new InvalidDataException("无法识别上次配置。选择重新检测可从头开始。");
            if (saved.Version == ManagerRuntime.Version) setup = saved;
            else Show("已安装的版本与草稿不同，请重新确认运行时。", InfoBarSeverity.Warning);
        }
        await manager.RefreshServicesAsync();
        var plugins = await ReadHardware();
        setupHardware = string.Join("、", plugins.Select(item => item.Plugin.Name + (item.Error == null ? "" : "（当前不可用）")));
        if (!LocalSetup && OfficialSetup != official)
        {
            setup = initial;
            Show("本机安装情况已经变化，请重新选择运行方式。", InfoBarSeverity.Warning);
        }
        if (!LocalSetup && setup.Step >= SetupStep.Source)
        {
            if (!RuntimePresent && (setup.Source == null || !File.Exists(setup.Source))) setup.Step = SetupStep.Source;
            if (setup.Step > SetupStep.Plan && (!RuntimePresent || !official && !ServicesReady)) setup.Step = SetupStep.Plan;
            if (setup.Step == SetupStep.Finish) setup.Step = SetupStep.Account;
            if (setup.Step >= SetupStep.Plan && RuntimePresent)
            {
                try { await manager.ConnectAsync(); }
                finally
                {
                    if (!manager.Ready)
                    {
                        setupDetected = true;
                        await DrawSetup(SetupStep.Source);
                    }
                }
            }
        }
        setupDetected = true;
        await DrawSetup(setup.Step);
        if (setup.Step == SetupStep.Account) _ = LoadProfileForDisplay();
    }

    private async Task DrawSetup(SetupStep step)
    {
        setup.Step = step;
        SaveSetup();
        SetupHeading.Text = SetupPages[(int)step].Title;
        SetupSteps.Children.Clear();
        driverOptions.Clear();
        setupDeviceModel = null;
        SetupCards.Children.Clear();
        SetupScroll.ChangeView(null, 0, null, true);
        SetupBack.Visibility = step == SetupStep.Environment ? Visibility.Collapsed : Visibility.Visible;
        SetupNext.Content = step switch
        {
            SetupStep.Plan => LocalSetup ? "确认配置" : "确认并继续",
            SetupStep.Account => "核对模块",
            SetupStep.Finish => LocalSetup ? "进入本地功能" : "进入首页",
            _ => "下一步"
        };
        var steps = Enum.GetValues<SetupStep>().Where(item => !LocalSetup || item is not (SetupStep.Source or SetupStep.Features or SetupStep.Account)).ToList();
        SetupIndex.Text = $"第 {steps.IndexOf(step) + 1} 步，共 {steps.Count} 步";
        foreach (var item in steps)
        {
            var (title, icon) = SetupPages[(int)item];
            var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(12, 9, 12, 9),
                Children = { Art.Icon(icon, 20), label }
            };
            if (item == step)
            {
                label.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
                SetupSteps.Children.Add(new Grid { Style = (Style)Root.Resources["Panel"], Padding = new Thickness(0), Children = { row } });
            }
            else SetupSteps.Children.Add(row);
        }
        void Card(string icon, string title, string detail) => SetupCards.Children.Add(Row(title, detail, new TextBlock(), out _, icon));
        void Note(string text) => SetupCards.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) });
        void Action(string label, Func<Task> action)
        {
            var button = new Button { Content = label };
            button.Click += async (_, _) => await Execute(action);
            SetupCards.Children.Add(button);
        }
        string runtime = ManagerRuntime.HasOfficialClient ? "原版小米电脑管家" : RuntimePresent ? "HyperFluent 托管运行时" : "未检测到适配版本";
        switch (step)
        {
            case SetupStep.Environment:
                Card("laptop", Computer.Text, setupHardware.Length == 0 ? "未检测到本地硬件插件，仍可配置互联。" : $"本地硬件控制：{setupHardware}");
                Card("runtime", runtime, $"适配版本 {ManagerRuntime.Version} · 托管互联服务运行中 {ManagedInterconnect("running").Length} / {ManagerRuntime.Interconnect.Length}");
                Card("share", "资源管理器集成", ShareExtensionSummary() ?? "未发现已知的小米互传右键扩展。");
                if (manager.MipcLanRecord is { } record)
                    Card("warning", "局域网启动顺序", $"{ManagerRuntime.MipcLanHint}{Environment.NewLine}{record}");
                Note("关闭窗口会保存当前步骤，下次打开时继续。确认之前不会安装组件或更改服务。");
                break;
            case SetupStep.Mode:
                void Option(string mode, string description, bool enabled)
                {
                    var choice = new RadioButton { Content = mode, IsChecked = mode == setup.Mode, IsEnabled = enabled, GroupName = "SetupMode" };
                    choice.Checked += (_, _) =>
                    {
                        setup.Mode = mode;
                        SaveSetup();
                    };
                    SetupCards.Children.Add(new Grid { Style = (Style)Root.Resources["Panel"], Children =
                    {
                        new StackPanel { Spacing = 4, Children = { choice, new TextBlock { Text = description, Style = (Style)Root.Resources["Detail"] } } }
                    } });
                }
                Option(TakeoverMode, "复用原版组件。请先退出原版管家，改由 HyperFluent 启动互联和接收通知。完成配置时可选择接管原版开机自启动。", ManagerRuntime.HasOfficialClient);
                if (ManagerRuntime.HasOfficialClient)
                {
                    var coexist = new RadioButton
                    {
                        Content = "保留原版入口（高级）",
                        IsChecked = setup.Mode == CoexistMode,
                        GroupName = "SetupMode"
                    };
                    coexist.Checked += (_, _) =>
                    {
                        setup.Mode = CoexistMode;
                        SaveSetup();
                    };
                    SetupCards.Children.Add(new Expander
                    {
                        Header = "继续由原版管家运行互联",
                        Content = new StackPanel
                        {
                            Spacing = 4,
                            Children =
                            {
                                coexist,
                                new TextBlock
                                {
                                    Text = "保留原版入口和通知，由原版管家负责互联。HyperFluent 只提供本地界面与设置。",
                                    Style = (Style)Root.Resources["Detail"],
                                    TextWrapping = TextWrapping.Wrap
                                }
                            }
                        },
                        IsExpanded = setup.Mode == CoexistMode,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch
                    });
                }
                Option(StandaloneMode, "由 HyperFluent 管理小米运行时和互联服务。有同版本原版管家时不重复安装。", !ManagerRuntime.HasOfficialClient);
                Option(LocalMode, "使用本地硬件控制，不安装、移除或启动小米组件。以后可在设置中重新配置。", true);
                break;
            case SetupStep.Source:
                if (RuntimePresent)
                {
                    Card("runtime", $"复用 · {runtime} · {ManagerRuntime.Version}", "继续时检查小米签名和版本。不同版本共用服务名，不同时部署。更换版本前请先卸载当前运行时。");
                    Action("检查与修复", CheckRuntime);
                }
                else
                {
                    var versions = new ComboBox { Header = "小米电脑管家版本", ItemsSource = ManagerRuntime.Versions,
                        SelectedItem = ManagerRuntime.Version, HorizontalAlignment = HorizontalAlignment.Stretch };
                    versions.SelectionChanged += async (_, _) =>
                    {
                        manager.SelectVersion((string)versions.SelectedItem);
                        setup.Version = ManagerRuntime.Version;
                        setupPackage?.Dispose();
                        setupPackage = null;
                        setup.Source = null;
                        setup.Choices.Clear();
                        setup.Selection = null;
                        await DrawSetup(SetupStep.Source);
                    };
                    SetupCards.Children.Add(versions);
                    if (ManagerRuntime.Version == ManagerRuntime.DefaultVersion)
                        Note("此版本已验证安装包和组件，全新扫码登录和跨设备互联尚未完整实测。");
                    Card("receive", setupPackage == null ? "选择小米电脑管家安装包" : $"{setupPackage.Publisher} · {setupPackage.Version}",
                        setup.Source ?? "可从小米官网下载、复用下载缓存或导入本地 EXE、ZIP。仅接受通过签名和版本检查的安装包。");
                    Action(setup.Source == null ? "选择来源" : "更换安装包", SelectSetupPackage);
                }
                if (setup.Mode is StandaloneMode or TakeoverMode)
                {
                    Card("modules", "MIPCPlus（可选）", MipcPlusCli == null
                        ? "可自动下载或选择本地目录，用于音频流转和互联地区修复。可跳过，稍后在设置中配置。"
                        : $"已连接：{MipcPlusDirectory}。不会自动应用补丁。");
                    Action(MipcPlusCli == null ? "选择 MIPCPlus 来源" : "更换 MIPCPlus 来源", ChooseMipcPlusDirectory);
                }
                break;
            case SetupStep.Features:
                AddSetupModules();
                Card("services", "共享依赖", OfficialSetup ? "使用原版互联服务，不更改服务注册。" : string.Join("、", ManagerRuntime.Interconnect));
                Card("share", "资源管理器集成", ShareExtensionPlan());
                Note("键鼠共享、镜像、扩展和摄像头协同共用虚拟总线。" + (OfficialSetup ? "沿用原版驱动。" : "下一步可检查驱动。") + "登录和剪贴板同步仍需单独设置。");
                break;
            case SetupStep.Plan:
                Card("settings", setup.Mode, LocalSetup ? "保留已有安装和系统设置。" : $"{Presets[setup.Preset]} · {ModulePlanSummary()}。连接后核对实际模块。");
                if (!LocalSetup)
                {
                    Card("runtime", RuntimePresent ? $"复用 · {runtime}" : "新增小米运行时", RuntimePresent ? manager.DirectoryPath : $"{setup.Source} → {ManagerRuntime.Managed}");
                    if (manager.MipcLanRecord != null) Note(ManagerRuntime.MipcLanHint);
                    if (!OfficialSetup)
                    {
                        var conflicts = ConflictingServices();
                        if (conflicts.Length > 0)
                        {
                            Card("warning", "互联服务冲突", $"已存在其他安装的服务：{string.Join("、", conflicts)}。请先通过原安装程序处理，或返回选择仅本地功能。");
                            SetupNext.Content = "重新检查";
                        }
                        else
                        {
                            var pending = ManagerRuntime.Interconnect.Where(name => manager.Services[name] != "running").ToArray();
                            Card("services", pending.Length == 0 ? "复用已运行的服务" : "注册或启动互联服务", pending.Length == 0 ? "无需更改服务。" : $"需要管理员权限：{string.Join("、", pending)}");
                            if (manager.ManagedRuntime && manager.PendingHandoffPid is uint pid)
                                Action("修复应用接力", () => RepairHandoff(pid));
                            if (!RuntimePresent && manager.Services["MiService"] == "missing")
                            {
                                var account = new CheckBox { Content = "安装小米账号服务（MiService）", IsChecked = InstallAccount };
                                account.Click += (_, _) => { setup.InstallAccount = account.IsChecked; SaveSetup(); };
                                SetupCards.Children.Add(account);
                                Note("账号服务随系统启动，可能恢复已有的小米登录状态。仅使用互传可不安装，之后可在设置中启用。");
                            }
                            if (manager.Services["MiDeviceService"] == "missing" && XiaomiModes.DetectModel() is { } model)
                            {
                                if (RuntimePresent)
                                    Note(RuntimeProfile.For(ManagerRuntime.Version).SupportsModel(model)
                                        ? "如需性能档位和原厂热键提示，可在「组件 → 系统服务」中补装小米设备服务，无需重新部署。"
                                        : $"此版本未列出 {model}，不安装小米设备服务。");
                                else
                                {
                                    setupPackage ??= await PrepareInstaller(setup.Source, this);
                                    if (setupPackage == null)
                                    {
                                        await DrawSetup(SetupStep.Source);
                                        return;
                                    }
                                    if (setupPackage.SupportsModel(model))
                                    {
                                        setupDeviceModel = model;
                                        var device = new CheckBox { Content = "安装小米设备服务（MiDeviceService）", IsChecked = setup.InstallDeviceService };
                                        device.Click += (_, _) => { setup.InstallDeviceService = device.IsChecked == true; SaveSetup(); };
                                        SetupCards.Children.Add(device);
                                        Note($"用于 {model} 的性能档位、原厂热键和屏幕提示，随系统启动，无需安装账号服务。");
                                    }
                                    else Note($"此版本未列出 {model}，不安装小米设备服务。");
                                }
                            }
                        }
                    }
                    if (OfficialSetup || ConflictingServices().Length == 0) await AddDriverPlan(canInstall: true);
                    Note(ShareExtensionPlan());
                }
                AddRuntimeSources(SetupCards);
                if (HasStartupTransfer && setup.Mode != TakeoverMode)
                    SetupCards.Children.Add(StartupTransferRow(true));
                else if (setup.Mode == TakeoverMode && !HasStartupTransfer)
                    Note("进入最后一步后，可单独确认是否沿用原版的开机自启动。原版已关闭时不会开启。");
                if (DefaultToTray) Note("首次配置默认在关闭主窗口后保持互联，可在最后一步关闭。需要完全退出时，请使用托盘菜单。");
                Note("不会自动修改启动项或重启。重新进入此页会按功能选择重新检查驱动，不撤销已完成的变更。");
                break;
            case SetupStep.Account:
                SetupCards.Children.Add(AccountPanel());
                Note("首次使用请通过「更多 → 原版授权与设置」阅读并确认官方隐私政策。登录可跳过，之后可在设置中登录。");
                Note(setup.Mode == CoexistMode ? "核对模块时会连接原版管家。" : "如打开了原版管家，请先退出再核对模块。独立互联将由 HyperFluent 启动。");
                break;
            case SetupStep.Finish:
                Card("success", setup.Mode, LocalSetup ? "本地功能配置已保存，未配置互联。" : $"已核对 {setup.Selection!.Length} 项启用模块。{(manager.Listening ? "独立互联正在监听。" : "互联由原版管家负责。")}");
                if (!LocalSetup)
                {
                    SetupCards.Children.Add(SetupAccountSummary());
                    await AddDriverPlan(canInstall: false);
                }
                if (setup.Mode == TakeoverMode)
                {
                    SetupCards.Children.Add(StartupTransferRow(HasStartupTransfer));
                    SetupCards.Children.Add(KeepRunningRow());
                }
                if (setup.Mode == StandaloneMode)
                {
                    var startup = new Expander
                    {
                        Header = "启动与后台", Content = new StackPanel { Spacing = 6 },
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };
                    startup.Expanding += ExpandStartup;
                    SetupCards.Children.Add(startup);
                }
                Note("以后可从「设置 → 功能管理」调整配置。");
                break;
        }
    }

    private Grid SetupAccountSummary() => Row(profile?.LoggedIn switch
    {
        true => "小米账号已登录",
        false => "尚未登录小米账号",
        _ when profileRead != null => "正在查询小米账号状态…",
        _ => "尚未确认账号登录"
    }, profileError ?? "模块开启不代表设备已连接，仍需核对账号和各项业务设置。", new TextBlock(), out _, "account");

    private async Task SelectSetupPackage()
    {
        var package = await ChooseInstaller();
        if (package == null) return;
        setupPackage?.Dispose();
        setupPackage = package;
        setup.Source = package.SourcePath;
        await DrawSetup(SetupStep.Source);
    }

    private async void PreviousSetup(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        SetupNotice.IsOpen = false;
        await DrawSetup(setup.Step switch
        {
            SetupStep.Plan when LocalSetup => SetupStep.Mode,
            SetupStep.Finish when LocalSetup => SetupStep.Plan,
            _ => setup.Step - 1
        });
    });

    private async void NextSetup(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        if (!setupDetected)
        {
            await BeginSetup(null);
            return;
        }
        switch (setup.Step)
        {
            case SetupStep.Mode:
                if (LocalSetup && manager.OwnsHost)
                    throw new InvalidOperationException("独立互联已启动，请先完成配置并从组件页停止互联，或关闭窗口后重新选择。");
                await DrawSetup(LocalSetup ? SetupStep.Plan : SetupStep.Source);
                return;
            case SetupStep.Source:
                if (RuntimePresent) await ConnectWithConfirmation();
                else if (setupPackage == null)
                {
                    if (setup.Source == null) await SelectSetupPackage();
                    else setupPackage = await PrepareInstaller(setup.Source, this);
                    if (setupPackage == null) return;
                }
                break;
            case SetupStep.Features:
                if (RuntimePresent) await manager.ConnectAsync();
                else await manager.RefreshServicesAsync();
                break;
            case SetupStep.Plan:
                if (LocalSetup)
                {
                    await DrawSetup(SetupStep.Finish);
                    return;
                }
                if (!OfficialSetup && ConflictingServices().Length > 0)
                {
                    await manager.RefreshServicesAsync();
                    await DrawSetup(SetupStep.Plan);
                    return;
                }
                var drivers = driverOptions.Where(item => item.Option.IsChecked == true).Select(item => item.Driver).ToArray();
                if (drivers.Length != 0)
                {
                    if (OfficialSetup || DriverHostBusy)
                    {
                        await DrawSetup(SetupStep.Plan);
                        throw new InvalidOperationException("请先退出原版管家并停止互联，再检查驱动。也可以不勾选驱动，稍后补装。");
                    }
                    if (RuntimePresent && setupPackage == null)
                    {
                        setupPackage = await ChooseInstaller();
                        if (setupPackage == null) return;
                    }
                }
                SetupDriverResult? driverResult = null;
                try
                {
                    foreach (var item in driverOptions)
                    {
                        var decision = item.Option.IsChecked != true ? DiagnosticResult.Skip :
                            item.State == "missing" ? DiagnosticResult.Install : DiagnosticResult.Supplement;
                        DiagnosticHistory.Record(DiagnosticHistory.Driver(item.Driver.Group), decision);
                    }
                    bool restartRequested = await PrepareSetupRuntime(drivers.Select(driver => driver.Group).ToArray());
                    if (drivers.Length != 0)
                    {
                        var checkedStates = new List<(string Group, string Name, string State)>();
                        int checkedDrivers = 0;
                        foreach (var driver in drivers)
                        {
                            ShowSetupStep(++checkedDrivers, drivers.Length, $"验证驱动 · {driver.Name}");
                            string state = await ManagerRuntime.PadDriverStatusAsync(driver.Group);
                            checkedStates.Add((driver.Group, driver.Name, state));
                        }
                        driverResult = SetupDriverResult.Create(checkedStates, restartRequested);
                        if (driverResult.NeedsRestart || setup.PendingDriverGroups.Length > 0)
                        {
                            setup.PendingDriverGroups = setup.PendingDriverGroups.Except(drivers.Select(item => item.Group))
                                .Union(driverResult.ReviewGroups).ToArray();
                            SaveSetup();
                        }
                        foreach (var group in driverResult.Groups)
                        {
                            var result = group.Outcome == SetupDriverOutcome.RestartRequired
                                ? DiagnosticResult.Restart
                                : DiagnosticHistory.DriverVerification(group.Group, group.State);
                            DiagnosticHistory.Record(DiagnosticHistory.Driver(group.Group), result);
                        }
                    }
                }
                catch when ((drivers.Length != 0 || manager.PendingHandoffPid != null) && setup.Step == SetupStep.Plan)
                {
                    await DrawSetup(SetupStep.Plan);
                    throw;
                }
                if (driverResult is { HasFailures: true })
                {
                    await DrawSetup(SetupStep.Plan);
                    throw new InvalidOperationException(driverResult.FailureSummary());
                }
                if (driverResult is { NeedsRestart: true } && !await ConfirmSetupDriverRestart(driverResult))
                {
                    await DrawSetup(SetupStep.Plan);
                    return;
                }
                if (manager.Listening || manager.UseOfficialHost && manager.ProcessStatus("XiaomiPCManager") == "运行中")
                    await ReadAccountDevices();
                break;
            case SetupStep.Account:
                ShowSetupStep(1, 4, "连接小米互联宿主并读取模块清单");
                if (!manager.Ready) await manager.ConnectAsync();
                manager.UseOfficialHost = setup.Mode == CoexistMode;
                if (!manager.UseOfficialHost && manager.ProcessStatus("XiaomiPCManager") == "运行中")
                    throw new InvalidOperationException("请先退出原版管家，避免同时接收互联通知。");
                var modules = await ReadModuleChoices();
                if (!manager.UseOfficialHost && !manager.Listening)
                    throw new InvalidOperationException("互联宿主仍由其他程序使用，退出后重试。");
                if (modules.Length == 0) throw new InvalidOperationException("原厂宿主未返回模块，请检查互联服务。");
                if (setup.Preset == 0 && setup.Choices.Count == 0 && setup.Selection == null)
                {
                    setup.Selection = modules.Where(module => module.Enabled).Select(module => module.Key).ToArray();
                    ShowSetupStep(2, 4, $"沿用宿主现有开关，已启用 {setup.Selection.Length} / {modules.Length} 项");
                    SaveSetup();
                }
                else
                {
                    var updates = await PreviewModules(modules);
                    if (updates == null) return;
                    ShowSetupStep(2, 4, $"应用 {updates.Length} 项模块变更");
                    if (updates.Length > 0 && !await ApplyModules(updates)) return;
                }
                ShowSetupStep(3, 4, "刷新小米账号下的设备列表");
                await ReadAccountDevices();
                if (profile == null && profileError == null && profileRead == null) _ = LoadProfileForDisplay();
                ShowSetupStep(4, 4, "注册「使用小米互传发送」和系统分享入口");
                try { await RegisterDefaultExtension(); }
                catch (Exception error) when (IsOperationError(error))
                {
                    if (!await Confirm("未能注册互传右键菜单",
                        $"Windows 未完成扩展注册。可以先完成互联配置，稍后在设置中启用右键菜单或「发送到」。\n\n{error.Message}",
                        "暂不启用并继续")) return;
                    Registry.SetValue(Preferences, "MiDropExt", 0);
                }
                break;
            case SetupStep.Finish:
                await FinishSetup();
                return;
        }
        await DrawSetup(setup.Step + 1);
        if (setup.Step == SetupStep.Account) _ = LoadProfileForDisplay();
    });

    private void ShowSetupStep(int step, int total, string operation)
    {
        SetupProgress.IsIndeterminate = false;
        SetupProgress.Maximum = total;
        SetupProgress.Value = step - 1;
        SetupStatus.Text = $"{step}/{total} · {operation}";
    }

    private async Task<bool> PrepareSetupRuntime(string[] driverGroups)
    {
        bool restartRequested = false;
        if (OfficialSetup != ManagerRuntime.HasOfficialClient || !RuntimePresent && setup.Source == null)
        {
            await DrawSetup(SetupStep.Environment);
            throw new InvalidOperationException("安装环境已变化，请重新核对运行方式和来源。");
        }
        manager.UseOfficialHost = setup.Mode == CoexistMode;
        if (RuntimePresent)
        {
            SetupStatus.Text = "正在验证已有运行时和互联服务…";
            await manager.ConnectAsync();
            if (manager.ManagedRuntime && !ServicesReady)
            {
                string[] pending = ManagerRuntime.Interconnect.Where(name => manager.Services[name] != "running").ToArray();
                if (pending.Any(name => manager.Services[name] == "external"))
                    throw new InvalidOperationException("互联服务属于其他安装，请先处理冲突或选择仅本地功能。");
                SetupStatus.Text = "正在注册并启动互联服务…";
                await manager.ManageAsync("start", pending);
            }
            if (driverGroups.Length > 0)
            {
                if (!manager.ManagedRuntime) throw new InvalidOperationException("不能更改原版驱动。");
                SetupStatus.Text = "正在安装所选互联驱动…";
                restartRequested = await manager.InstallSetupDriversAsync(setupPackage!.FilePath, driverGroups);
            }
        }
        else
        {
            bool withAccount = InstallAccount && manager.Services["MiService"] == "missing";
            string? deviceModel = setup.InstallDeviceService ? setupDeviceModel : null;
            await manager.RefreshServicesAsync();
            if (ConflictingServices().Length > 0 || withAccount && manager.Services["MiService"] != "missing"
                || deviceModel != null && manager.Services["MiDeviceService"] != "missing")
            {
                await DrawSetup(SetupStep.Plan);
                throw new InvalidOperationException("互联服务状态已变化，未安装任何组件。");
            }
            setupPackage ??= await PrepareInstaller(setup.Source, this);
            if (setupPackage == null) throw new InvalidOperationException("已取消检查。可以重试或返回更换安装包。");
            SetupStatus.Text = $"等待管理员授权 · 安装小米 {ManagerRuntime.Version} 和 {driverGroups.Length} 组驱动";
            restartRequested = await manager.DeployAsync(setupPackage.FilePath, driverGroups, withAccount, deviceModel);
        }
        if (manager.ManagedRuntime && !ServicesReady)
            throw new InvalidOperationException("互联服务尚未全部就绪，请检查后重试。");
        return restartRequested;
    }

    private async Task FinishSetup()
    {
        if (!LocalSetup)
        {
            await manager.RefreshServicesAsync();
            if (manager.ManagedRuntime && !ServicesReady)
            {
                await DrawSetup(SetupStep.Plan);
                throw new InvalidOperationException("互联服务状态已变化，请重新确认。");
            }
            if (!manager.UseOfficialHost && !manager.Listening || manager.UseOfficialHost && manager.ProcessStatus("XiaomiPCManager") != "运行中")
            {
                await DrawSetup(SetupStep.Account);
                throw new InvalidOperationException("互联已退出，请重新连接并核对模块。");
            }
            var current = await ReadModuleChoices();
            if (!current.Where(module => module.Enabled).Select(module => module.Key).ToHashSet().SetEquals(setup.Selection!))
            {
                await DrawSetup(SetupStep.Account);
                throw new InvalidOperationException("模块状态已经改变，请重新核对。");
            }
        }
        if (DefaultToTray)
        {
            Registry.SetValue(Preferences, "KeepRunning", 1);
            background = true;
        }
        CompleteDeviceGuide();
        Registry.SetValue(Preferences, "SetupMode", setup.Mode);
        if (!LocalSetup) Registry.SetValue(Preferences, "RuntimeVersion", ManagerRuntime.Version);
        using var preferences = Registry.CurrentUser.OpenSubKey(PreferencesPath, writable: true)!;
        preferences.DeleteValue("SetupDraft");
        setupPackage?.Dispose();
        setupPackage = null;
        SetupView.Visibility = Visibility.Collapsed;
        SetLocalView(LocalSetup);
        Nav.Visibility = Visibility.Visible;
        Nav.SelectedItem = LocalSetup ? HardwareNav : HomeNav;
        loadPending = LocalSetup || manager.Listening && setupArguments.Length == 0;
        if (setupArguments.Length != 0 && !LocalSetup)
            DispatcherQueue.TryEnqueue(() => Reopen(setupArguments));
    }
}
