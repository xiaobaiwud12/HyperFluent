using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Microsoft.Windows.Storage.Pickers;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string MipcPlusPathValue = "MipcPlusPath";
    private string? MipcPlusDirectory => Registry.GetValue(Preferences, MipcPlusPathValue, null) as string;
    private string? MipcPlusCli
    {
        get
        {
            var directory = MipcPlusDirectory;
            if (directory == null) return null;
            var path = Path.Combine(directory, "MIPCPlus_CLI.exe");
            return File.Exists(path) ? path : null;
        }
    }

    private string MipcRuntimeRoot => manager.DirectoryPath;
    private string MipcComponentRoot => Path.Combine(MipcRuntimeRoot, "MiSmartShare");
    private static string? MouseSettingsScript(string root) =>
        new[] { root, Path.Combine(root, "MiSmartShare") }
            .Select(directory => Path.Combine(directory, "dist", "static", "js", "main.js")).FirstOrDefault(File.Exists);

    private static string RuntimeBackupNotice(string root, bool official = false)
    {
        string[] targets = ["XiaomiPCManager.dll", "MiPCAudio.exe", "idmruntime.dll", "micont_rtm.dll",
            @"dist\static\js\main.js", @"MiSmartShare\PcControlCenter.dll", @"MiSmartShare\MiPCAudio.exe",
            @"MiSmartShare\idmruntime.dll", @"MiSmartShare\micont_rtm.dll", @"MiSmartShare\dist\static\js\main.js"];
        var backups = targets.Where(target => File.Exists(Path.Combine(root, target + ".orig.bak"))).ToArray();
        if (backups.Length == 0) return string.Empty;
        return $"发现 .orig.bak 备份，对应文件：{string.Join("、", backups)}。备份仅供参考，不代表补丁仍生效。" +
            (official ? "卸载 HyperFluent 不会移除原版管家或还原补丁。" :
                $"卸载时备份和与原包不同的文件将保留在 {root}-保留-进程号 目录。") +
            "换版本前建议用原工具核对并还原。";
    }

    private void ExpandMipcPlus(Expander sender, ExpanderExpandingEventArgs args) => LoadMipcPlusSettings();

    private void LoadMipcPlusSettings()
    {
        MipcPlusRows.Children.Clear();
        var directory = MipcPlusDirectory;
        var cli = MipcPlusCli;
        var summary = directory == null
            ? "音频流转修复、原厂文件补丁和安装器注入由外部工具执行。请选择可信的 MIPCPlus 目录。"
            : cli == null ? $"目录已保存，但未找到 MIPCPlus_CLI.exe：{directory}" : $"已连接：{directory}";
        var choose = new Button { Content = "选择来源" };
        MipcPlusRows.Children.Add(Row("外部工具", summary, choose, out _, "modules"));
        choose.Click += async (_, _) => await Execute(ChooseMipcPlusDirectory);
        var target = ManagerRuntime.Target;
        bool matches = MatchesMipcRuntime(target);
        if (manager.UsesModifiedManager && manager.DirectoryPath == target.Root && RuntimeFile.Parse(target.Saved) is { Allowed: true })
        {
            var forget = new Button { Content = "撤销放行" };
            forget.Click += async (_, _) => await Execute(() =>
            {
                ForgetFingerprint(target);
                LoadMipcPlusSettings();
                Show("已撤销放行，下次连接时将重新检查。", InfoBarSeverity.Success);
                return Task.CompletedTask;
            });
            MipcPlusRows.Children.Add(Row("已放行修改过的 XiaomiPCManager.dll", "撤销后，下次连接时需重新确认。", forget));
        }
        bool recovery = NeedsRecovery;
        if (recovery)
        {
            var repair = new Button { Content = "检查与修复" };
            repair.Click += RecoverRuntime;
            bool canRestore = matches && File.Exists(target.FilePath);
            string detail = "运行时尚未通过校验，检查与修复无需 MIPCPlus。";
            if (canRestore)
                detail += cli == null ? "如需还原功能解锁，请先选择 MIPCPlus 来源。" : "也可在下方检查或还原功能解锁。";
            MipcPlusRows.Children.Add(Row("运行时文件", detail, repair));
            if (canRestore && cli != null)
                MipcPlusRows.Children.Add(ControlCenterPatchRow(target.FilePath, restoreOnly: true));
        }
        if (matches)
        {
            var notice = RuntimeBackupNotice(target.Root, target.Official);
            if (notice.Length != 0)
                MipcPlusRows.Children.Add(new TextBlock { Text = notice, Style = (Style)Root.Resources["Detail"] });
        }
        if (cli == null || recovery && !localView) return;
        if (manager.Ready && matches)
        {
            MipcPlusRows.Children.Add(MipcAudioRow());
            MipcPlusRows.Children.Add(PatchRow("互联地区", "locale", Path.Combine(MipcComponentRoot, "micont_rtm.dll")));
            MipcPlusRows.Children.Add(ControlCenterPatchRow(target.FilePath, restoreOnly: false));
            if (MouseSettingsScript(MipcRuntimeRoot) is { } script)
                MipcPlusRows.Children.Add(PatchRow("原版管家鼠标快捷键扩展", "hotkey", script));
        }
        var xiaoai = new MenuFlyout();
        foreach (var action in new[] { "apply", "revert" })
        {
            var item = new MenuFlyoutItem { Text = action == "apply" ? "应用" : "还原" };
            item.Click += async (_, _) => await Execute(() => ChooseXiaoaiDirectory(action));
            xiaoai.Items.Add(item);
        }
        MipcPlusRows.Children.Add(Row("超级小爱补丁", "选择已安装的超级小爱版本目录。", new Button { Content = "选择操作", Flyout = xiaoai }));
        var installer = new Button { Content = "选择安装包" };
        installer.Click += async (_, _) => await Execute(ChooseMipcInstaller);
        MipcPlusRows.Children.Add(Row("安装器注入", "仅用于受机型限制或需要代理加载的安装包：校验后交给 MIPCPlus，在安装器旁注入代理。普通小米安装包不需要。", installer));
    }

    private bool MatchesMipcRuntime(RuntimeFile target) =>
        !Configuring && !localView && !manager.UseOfficialHost && target.Root == MipcRuntimeRoot &&
        ConfiguredMode == (target.Official ? TakeoverMode : StandaloneMode) &&
        (Registry.GetValue(Preferences, "RuntimeVersion", null) is not string pinned || pinned == target.Profile.Version);

    private Grid MipcAudioRow()
    {
        var menu = new MenuFlyout();
        var button = new Button { Content = "选择操作", Flyout = menu };
        var check = new MenuFlyoutItem { Text = "检查网络优先级" };
        check.Click += async (_, _) => await Execute(() => CheckAudioNetwork(button));
        menu.Items.Add(check);
        menu.Items.Add(new MenuFlyoutSeparator());
        void Add(string label, string mode)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) => await Execute(() => RunMipcAudio(label, mode));
            menu.Items.Add(item);
        }
        Add("有线发现（LAN）", "lan");
        Add("无线发现与双网卡设置", "wifi");
        Add("还原音频补丁", "revert");
        var detail = File.Exists(Path.Combine(MipcComponentRoot, ".mipcm_audio_wifi_route"))
            ? "检测到 MIPCPlus 的 Wi-Fi 路由记录。切换有线或还原时会尝试清理。"
            : "仅有线时无法发现电脑，或同时连接 Wi-Fi 后音乐接力立即断开。";
        return Row("音频流转修复", detail, button);
    }

    private async Task RunMipcAudio(string label, string mode)
    {
        var cli = RequireMipcCli();
        var root = MipcRuntimeRoot;
        var body = new StackPanel { Spacing = 10 };
        void Explain(string text) => body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        Explain($"管理员工具：{cli}\n目标：{root}\\MiSmartShare 下的 MiPCAudio.exe 和 idmruntime.dll。");
        var route = new CheckBox { Content = "双网卡时优先使用 Wi-Fi（持久路由）" };
        if (mode == "wifi")
        {
            Explain("默认只改为无线广播，不改已有路由，不能解决双网卡选路冲突。");
            body.Children.Add(route);
            Explain("勾选后会尝试修改整个 Wi-Fi 子网的优先级，影响所有应用。MIPCPlus 3.0.6 在此步骤可能崩溃，音频文件可能已写入。");
        }
        else Explain((mode == "lan" ? "改用有线广播。" : "从备份还原音频文件。") + "同时尝试移除 MIPCPlus 记录的 Wi-Fi 路由。");
        Explain("请先停止播放。操作期间会暂时断开互联。外部修改不会随 HyperFluent 卸载自动还原。");
        if (!await Confirm(label, body, "继续", Root.XamlRoot)) return;
        bool manageRoute = mode == "wifi" && route.IsChecked == true;
        string result;
        var severity = InfoBarSeverity.Success;
        try
        {
            await RunRuntimePatch(cli, root, AudioArguments(root, mode, manageRoute));
            result = mode == "wifi" && !manageRoute
                ? "已处理无线广播，未更改路由。若音乐接力仍断开，请尝试仅使用 Wi-Fi。"
                : $"MIPCPlus 已执行「{label}」。请在手机上重新选择电脑验证播放。";
        }
        catch (Exception error) when (IsOperationError(error))
        {
            result = error.Message;
            severity = InfoBarSeverity.Error;
        }
        try
        {
            var report = await Task.Run(AudioNetwork.Read);
            if (manageRoute && severity == InfoBarSeverity.Success && !report.WirelessPreferred)
            {
                result = "已处理无线广播，但未确认双网卡无线优先。";
                severity = InfoBarSeverity.Warning;
            }
            result += "\n\n" + report.Detail;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            result += $"\n网络优先级检查失败：{error.Message}";
            if (severity == InfoBarSeverity.Success) severity = InfoBarSeverity.Warning;
        }
        Show(result, severity);
    }

    private RuntimeFile RequirePatchTarget(string cli, string root, string module, string action, string path)
    {
        var target = ManagerRuntime.Target;
        if (cli != RequireMipcCli())
            throw new InvalidOperationException("MIPCPlus 来源已变化，请重新检查。");
        if (!MatchesMipcRuntime(target) || root != target.Root)
            throw new InvalidOperationException("请核对运行方式与安装位置后重试。");
        if (!manager.Ready && (module != "control-center" || action is not ("status" or "revert")))
            throw new InvalidOperationException("运行时尚未通过校验，仅可检查或还原功能解锁。");
        if (module == "control-center" && (path != target.FilePath || !File.Exists(path)))
            throw new InvalidOperationException("管家 DLL 位置已变化或文件缺失，请使用「检查与修复」。");
        if (!manager.Ready || action != "status")
        {
            string client = manager.ProcessStatus("XiaomiPCManager");
            if (client != "未运行")
                throw new InvalidOperationException($"小米电脑管家 · {client}。请核对并退出原版管家后重试。");
            string host = manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost");
            if (host != "未运行" && !(host == "运行中" && manager.OwnsHost))
                throw new InvalidOperationException($"互联宿主 · {host}。请核对并退出占用程序。");
        }
        return target;
    }

    private async Task RunRuntimePatch(string cli, string root, string[] arguments)
    {
        RuntimeFile CheckTarget() => RequirePatchTarget(cli, root, arguments[0], arguments[1], arguments[3]);
        var target = CheckTarget();
        try
        {
            if (manager.OwnsHost)
            {
                await RequireIdleShare();
                await manager.StopShareAsync();
                resumeAfterRepair = target;
                CheckTarget();
            }
            Exception? toolError = null;
            try { await manager.ModifyRuntimeAsync(() => InvokeMipcCli(cli, arguments)); }
            catch (Exception error) when (IsOperationError(error)) { toolError = error; }
            try
            {
                if (target != ManagerRuntime.Target) throw new InvalidOperationException("安装位置已变化。");
                await ConnectWithConfirmation();
                if (target != ManagerRuntime.Target || !MatchesMipcRuntime(target))
                    throw new InvalidOperationException("运行方式或安装位置已变化，请重新检查。");
            }
            catch (Exception error) when (IsOperationError(error))
            {
                string result = toolError == null ? "MIPCPlus 已执行。" : $"MIPCPlus 未完成 · {toolError.Message}";
                throw new InvalidOperationException($"{result}\n运行时校验未通过 · {error.Message}\n请使用「检查与修复」。", error);
            }
            if (resumeAfterRepair == target && !Configuring)
            {
                resumeAfterRepair = null;
                await RestoreIndependentShare();
            }
            if (toolError != null)
                throw new InvalidOperationException($"MIPCPlus 未完成 · {toolError.Message}\n{RuntimeCheckResult}", toolError);
        }
        finally
        {
            LoadMipcPlusSettings();
        }
    }

    private static string[] AudioArguments(string root, string mode, bool manageRoute) => mode switch
    {
        "wifi" when !manageRoute => ["audio", "apply", "--dir", root, "--mode", "wifi", "--no-wifi-local-route"],
        "wifi" or "lan" => ["audio", "apply", "--dir", root, "--mode", mode],
        "revert" => ["audio", "revert", "--dir", root],
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private Grid PatchRow(string title, string module, string target)
    {
        var menu = new MenuFlyout();
        void Add(string label, string action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) => await Execute(() => RunPatch(title, module, action, target));
            menu.Items.Add(item);
        }
        if (module != "hotkey") Add("检查", "status");
        Add("应用", "apply");
        Add("还原", "revert");
        string detail = module == "hotkey" ? "仅修改原版设置页。HyperFluent 的妙享桌面已支持鼠标按键。" : $"目标：{target}";
        return Row(title, detail, new Button { Content = "选择操作", Flyout = menu });
    }

    private Grid ControlCenterPatchRow(string dll, bool restoreOnly)
    {
        var menu = new MenuFlyout();
        void Add(string label, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) => await Execute(action);
            menu.Items.Add(item);
        }
        Add("检查状态", () => RunPatch("功能解锁", "control-center", "status", dll));
        if (!restoreOnly) Add("选择功能应用", () => SelectControlCenterFeatures("apply", dll));
        Add("选择功能还原", () => SelectControlCenterFeatures("revert", dll));
        menu.Items.Add(new MenuFlyoutSeparator());
        if (!restoreOnly) Add("全量应用", () => RunPatch("功能解锁", "control-center", "apply", dll));
        Add("全量还原", () => RunPatch("功能解锁", "control-center", "revert", dll));
        return Row("功能解锁（控制中心与设置页）", $"目标：{dll}",
            new Button { Content = restoreOnly ? "检查与还原" : "选择操作", Flyout = menu });
    }

    private static (string Label, string Key, bool Applied)[] ParseControlCenterFeatures(string output) =>
        output.Split('\n', StringSplitOptions.TrimEntries)
            .Select(line => Regex.Match(line, @"^(已应用|未应用) · (?:(.+)（([A-Za-z0-9_]+)）|([A-Za-z0-9_]+))$"))
            .Where(match => match.Success)
            .Select(match => (Label: match.Groups[2].Success ? match.Groups[2].Value : match.Groups[4].Value,
                Key: match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value,
                Applied: match.Groups[1].Value == "已应用"))
            .DistinctBy(feature => feature.Key, StringComparer.Ordinal)
            .ToArray();

    private async Task SelectControlCenterFeatures(string action, string dll)
    {
        string cli = RequireMipcCli();
        var target = RequirePatchTarget(cli, MipcRuntimeRoot, "control-center", action, dll);
        string output = await ReadPatchStatus(cli, "control-center", dll);
        var features = ParseControlCenterFeatures(output);
        if (features.Length == 0)
            throw new InvalidOperationException("MIPCPlus 没有返回可选择的功能，请先核对版本和目标文件。");
        var checks = features.Select(feature => new CheckBox
        {
            Content = feature.Label,
            Tag = feature.Key,
            IsChecked = action == "apply" ? !feature.Applied : feature.Applied,
            Margin = new Thickness(0, 2, 0, 2)
        }).ToArray();
        var list = new StackPanel { Spacing = 8 };
        string risk = action == "apply" ? "修改 DLL 可能导致小米签名失效。" : "仅还原部分功能可能仍无法通过小米签名校验。";
        list.Children.Add(new TextBlock
        {
            Text = $"管理员工具：{cli}\n目标：{dll}\n{risk}操作后将重新校验完整运行时。",
            TextWrapping = TextWrapping.Wrap
        });
        foreach (var check in checks) list.Children.Add(check);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.RequestedTheme,
            Title = action == "apply" ? "选择要应用的功能" : "选择要还原的功能",
            Content = new ScrollViewer { MaxHeight = 420, Content = list },
            PrimaryButtonText = action == "apply" ? "应用" : "还原",
            CloseButtonText = "取消"
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var selected = checks.Where(check => check.IsChecked == true).Select(check => (string)check.Tag!).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("请至少选择一项功能。");
        var arguments = new[] { "control-center", action, "--dll", dll, "--feature", string.Join(',', selected) };
        await RunRuntimePatch(cli, target.Root, arguments);
        Show($"MIPCPlus 已执行功能解锁{(action == "apply" ? "应用" : "还原")}。{RuntimeCheckResult}", InfoBarSeverity.Success);
    }

    private async Task ChooseMipcPlusDirectory()
    {
        var cached = Directory.Exists(MipcPlusPackage.DirectoryPath);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "选择 MIPCPlus 来源",
            Content = $"GitHub · Higanoneko/MIPCPlus · v{MipcPlusPackage.Version} x64（约 12 MB）\n{MipcPlusPackage.DirectoryPath}\n\n" +
                "自动下载会校验发布包，已有版本会核对 CLI。也可选择包含 MIPCPlus_CLI.exe 的可信目录。\n\n" +
                "这是第三方工具，发布版主程序未签名。现在只保存路径，不运行程序或安装证书。应用补丁时需管理员授权。",
            PrimaryButtonText = cached ? "核对并使用" : "下载并检查", SecondaryButtonText = "选择本地目录", CloseButtonText = "取消"
        };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        string? directory;
        if (choice == ContentDialogResult.Secondary)
        {
            var picker = new FolderPicker(AppWindow.Id);
            directory = (await picker.PickSingleFolderAsync())?.Path;
        }
        else directory = await PrepareWithProgress(this, "准备 MIPCPlus", "GitHub", MipcPlusPackage.PrepareAsync);
        if (directory == null) return;
        var cli = Path.Combine(directory, "MIPCPlus_CLI.exe");
        if (!File.Exists(cli)) throw new InvalidDataException("所选目录没有 MIPCPlus_CLI.exe。");
        Registry.SetValue(Preferences, MipcPlusPathValue, directory);
        if (Configuring)
        {
            await DrawSetup(SetupStep.Source);
            return;
        }
        LoadMipcPlusSettings();
        Show("已连接 MIPCPlus CLI。", InfoBarSeverity.Success);
    }

    private string RequireMipcCli() => MipcPlusCli ?? throw new InvalidOperationException("请先选择有效的 MIPCPlus 目录。");

    private async Task RunPatch(string title, string module, string action, string target)
    {
        string cli = RequireMipcCli();
        string root = MipcRuntimeRoot;
        if (!File.Exists(target))
            throw new InvalidDataException($"运行时缺少目标文件：{target}");
        if (action == "status")
        {
            if (!await Confirm(title, $"通过管理员 PowerShell 调用以下外部工具，只检查下列文件：\n{cli}\n\n{target}", "检查", Root.XamlRoot)) return;
            RequirePatchTarget(cli, root, module, action, target);
            var result = await ReadPatchStatus(cli, module, target);
            await new ContentDialog
            {
                Title = manager.Ready ? title : $"{title} · 运行时尚未通过校验",
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, CloseButtonText = "关闭",
                Content = new ScrollViewer { MaxHeight = 380, Content = new TextBlock { Text = result, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap } }
            }.ShowAsync();
            return;
        }
        var arguments = new List<string> { module, action, module == "hotkey" ? "--dir" : "--dll", module == "hotkey" ? root : target };
        var body = new StackPanel { Spacing = 8 };
        string effect = module switch
        {
            "locale" => "同时处理当前用户和系统服务的地区覆盖值。不会更改 Windows 所在地区。",
            "hotkey" => "仅修改小米电脑管家设置页的鼠标按键录入，不改变 HyperFluent 的快捷键或剪贴板响应。",
            "control-center" when action == "revert" => "将还原全部控制中心功能，并重新检查运行时。",
            "control-center" => "将处理全部控制中心功能。修改原厂 DLL 可能导致运行时签名检查失败，请保留原始备份。",
            _ => "将修改原厂文件，请保留原始备份。"
        };
        if (manager.OwnsHost) effect += "\n操作期间会暂时断开互联。";
        body.Children.Add(new TextBlock { Text = $"管理员工具：{cli}\n目标：{target}\n{effect}", TextWrapping = TextWrapping.Wrap });
        var region = new TextBox { Header = "手机地区代码（可选）", PlaceholderText = "MIPCPlus 默认：CN", MaxLength = 2 };
        if (module == "locale" && action == "apply") body.Children.Add(region);
        if (!await Confirm(title, body, action == "apply" ? "应用" : "还原", Root.XamlRoot)) return;
        if (module == "locale" && action == "apply" && region.Text.Length != 0)
        {
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter))
                throw new InvalidOperationException("地区代码必须为两位英文字母。");
            arguments.AddRange(["--region", region.Text.ToUpperInvariant()]);
        }
        await RunRuntimePatch(cli, root, arguments.ToArray());
        Show($"MIPCPlus 已执行{title}操作。{RuntimeCheckResult}", InfoBarSeverity.Success);
    }

    private async Task ChooseMipcInstaller()
    {
        var cli = RequireMipcCli();
        using var package = await ChooseInstaller();
        if (package == null) return;
        if (!await Confirm("通过 MIPCPlus 安装？", $"管理员工具：{cli}\n安装包：{package.FilePath}\n发布者：{package.Publisher} · {package.Version}\n将启动原厂安装程序，可能改变现有组件。", "启动安装", Root.XamlRoot)) return;
        await InvokeMipcCli(cli, ["install", "--installer", package.FilePath]);
        Show("MIPCPlus 安装流程已返回，请核对实际安装结果。", InfoBarSeverity.Success);
    }

    private async Task ChooseXiaoaiDirectory(string action)
    {
        var cli = RequireMipcCli();
        var picker = new FolderPicker(AppWindow.Id);
        var selected = await picker.PickSingleFolderAsync();
        if (selected == null) return;
        string label = action == "apply" ? "应用" : "还原";
        if (!await Confirm($"{label}超级小爱补丁？", $"管理员工具：{cli}\n目标目录：{selected.Path}\n请先退出超级小爱。", label, Root.XamlRoot)) return;
        await InvokeMipcCli(cli, ["xiaoai", action, "--dir", selected.Path]);
        Show($"MIPCPlus 已执行超级小爱补丁{label}，请重启电脑使更改完整生效。", InfoBarSeverity.Success);
    }

    private static async Task<string> ReadPatchStatus(string cli, string module, string target)
    {
        if (module is not ("control-center" or "locale"))
            throw new ArgumentOutOfRangeException(nameof(module));
        string name = "HyperFluent.Mipc." + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var system = Environment.SystemDirectory;
        var start = new ProcessStartInfo(Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = system, WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($$"""
            $ErrorActionPreference = 'Stop'
            $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', '{{name}}', [IO.Pipes.PipeDirection]::Out, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification)
            $pipe.Connect(5000)
            $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false))
            try {
                [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $exe = [Uri]::UnescapeDataString('{{Uri.EscapeDataString(cli)}}')
                $dll = [Uri]::UnescapeDataString('{{Uri.EscapeDataString(target)}}')
                & $exe '{{module}}' status --dll $dll 2>&1 | ForEach-Object { $writer.WriteLine($_.ToString()) }
                exit $LASTEXITCODE
            } catch {
                $writer.WriteLine($_.Exception.Message)
                exit 1
            } finally { $writer.Dispose() }
            """);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("未启动 MIPCPlus 状态检查。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var connected = pipe.WaitForConnectionAsync(timeout.Token);
            var exited = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connected, exited) == exited && !pipe.IsConnected)
                throw new InvalidOperationException("未能建立 MIPCPlus 状态通道，请核对管理员账号及权限。");
            await connected;
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            string output = (await reader.ReadToEndAsync(timeout.Token)).Trim();
            await exited;
            if (process.ExitCode != 0 || output.Length == 0)
                throw new InvalidOperationException($"MIPCPlus 检查失败（{process.ExitCode}）：{output}");
            return output;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("MIPCPlus 状态检查超时。");
        }
    }

    private static async Task InvokeMipcCli(string cli, string[] arguments)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(cli)!
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("未启动 MIPCPlus。");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            uint code = unchecked((uint)process.ExitCode);
            string reason = code == 0xC0000005
                ? "外部进程发生访问冲突，原因未确定。文件可能已经修改，请检查备份后再操作。"
                : "请在外部工具中核对版本兼容性及文件占用。";
            if (arguments[0] == "audio") reason += "音频文件与 Wi-Fi 路由分步处理，不能据此判断路由是否生效。";
            throw new InvalidOperationException($"MIPCPlus {arguments[0]} 操作失败（{process.ExitCode} / 0x{code:X8}）。{reason}");
        }
    }
}
