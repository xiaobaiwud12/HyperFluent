namespace HyperFluent.Desktop;

internal sealed class RuntimeOperationException(string[] arguments, int code, string? detail)
    : InvalidOperationException($"{Label(arguments)}未完成（退出码 {code}）。{detail}")
{
    internal int ExitCode => code;
    internal string Stage { get; } = Label(arguments);

    private static string Label(string[] arguments) => arguments switch
    {
        ["repair-manager", _, _] => "还原小米电脑管家 DLL",
        ["deploy-account", _] => "提取并验证小米账号组件",
        ["services", "start", "MiService"] => "登记并启动小米账号服务",
        ["clients", "register"] => "登记小米组件安装信息",
        _ => "运行时操作"
    };
}
