namespace HyperFluent.Desktop;

internal sealed record DeviceServiceStatus(string? Model, RuntimeProfile Runtime, string? State, bool Managed)
{
    internal bool Official { get; private init; }
    internal bool Supported => Runtime.SupportsModel(Model);
    internal bool CanEnable => Managed && Supported && State is "missing" or "stopped";
    internal bool CanRemove => Managed && State is "running" or "stopped";
    internal bool CanOffer => CanEnable && State == "missing";

    internal static DeviceServiceStatus Read(ManagerRuntime manager, string? model, string? mode, string? pinned)
    {
        var runtime = RuntimeProfile.For(ManagerRuntime.Version);
        bool matches = pinned == runtime.Version;
        bool managed = matches && mode == DesktopLaunch.StandaloneMode && manager.ManagedRuntime && !ManagerRuntime.HasOfficialClient;
        return new(model, runtime, manager.Services.GetValueOrDefault("MiDeviceService"), managed)
        {
            Official = matches && mode is DesktopLaunch.TakeoverMode or DesktopLaunch.CoexistMode && manager.OfficialRuntime
        };
    }

    internal void RequireEnable(DeviceServiceStatus expected, InstallerPackage? package = null)
    {
        if (!CanEnable || this != expected)
            throw new InvalidOperationException("机型、运行时或小米设备服务状态已变化，请刷新组件页核对。");
        if (package == null) return;
        if (State != "missing")
            throw new InvalidOperationException("设备服务已注册，不能重复安装。请在组件页核对服务文件。");
        if (package.Version != Runtime.Version || !package.SupportsModel(Model!))
            throw new InvalidDataException($"请选择支持 {Model} 的小米电脑管家 {Runtime.Version} 安装包。");
    }
}
