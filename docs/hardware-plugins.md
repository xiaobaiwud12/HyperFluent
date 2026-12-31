# 适配硬件插件

一个插件负责一项控制。主窗口「性能与硬件」和托盘共用同一组实例，界面由 [HardwareControls.cs](../desktop/HardwareControls.cs) 生成。插件通过独立目录和 `plugin.json` 清单加载，适配代码不需要写入 HyperFluent 主程序或重新编译主程序。

## 安装和管理插件

- 从 GitHub 下载插件 ZIP，在主窗口「性能与硬件 → 机型插件」选择「导入插件」。
- 本地开发时可以直接选择构建出的 DLL。若 DLL 旁边有 `plugin.json`，应用会一并复制；没有清单时会按 DLL 文件名生成本地清单。
- 也可以把插件目录复制到 `%LOCALAPPDATA%\HyperFluent\Plugins\<插件目录>`。目录根部必须包含 `plugin.json` 和入口 DLL。
- 在「机型插件」区域可以停用或重新启用插件，也可以打开用户插件目录。新插件和启停状态在下次启动 HyperFluent 后生效。
- 导入先在独立暂存目录核对清单、入口路径和程序集元数据。失败时清理暂存，修正后可以同名重试。已有同名目标会保留。启动时用户目录覆盖同名随附目录，停用项跳过加载。类型加载不全、缺少无参构造或构造函数抛错时，插件记录显示错误，其他可构造的类型仍可使用。
- 插件包应包含自己的依赖 DLL。入口程序集必须位于插件目录内，清单中的路径不能指向目录外的文件。

清单最小示例：

```json
{
  "id": "vendor-model",
  "name": "厂商型号适配",
  "version": "0.1.0",
  "entryAssembly": "Vendor.Hardware.dll",
  "description": "提供性能档位和键盘背光控制"
}
```

## 从 ThinkBook 示例开始

1. 参考 [ThinkBook 工程](../plugins/ThinkBook/HyperFluent.ThinkBook.csproj)，在 `plugins/<厂商>/` 新建 `net10.0-windows` 类库，引用 `../../hardware/HyperFluent.Hardware.csproj`。只引入本机接口需要的依赖，并把插件发布为独立 DLL。
2. 实现 [IHardwarePlugin](../hardware/IHardwarePlugin.cs)。参照 [ThinkBookModes.cs](../plugins/ThinkBook/ThinkBookModes.cs) 将识别、读取、写入留在插件内。避免把厂商分支写入两套 UI。
3. 添加 `plugin.json`，填写稳定的 `id`、版本、入口 DLL 和适配范围。不要依赖桌面工程的编译期注册。
4. 执行 `dotnet build plugins/<厂商>/<插件工程>.csproj -c Release`，将 DLL、依赖和清单放进同一目录或 ZIP。导入后重启 HyperFluent，再用主窗口和 `--control-center` 验证同一硬件。

## 接口约定

| 成员 | 约定 |
| --- | --- |
| `Name`、`Provider` | 分别显示功能名与机型或服务来源。 |
| `ShowInOverview` | 默认开启。次要控制设为 `false` 后仍可在主窗口和托盘硬件详情中操作。 |
| `ReadAsync()` | 不适用返回 `null`。已匹配但服务未启动、权限不足或协议异常时抛出可说明原因的异常，如 `InvalidOperationException` 或 `InvalidDataException`。禁止伪造默认档位。 |
| `HardwareState(Current, Choices)` | 当前值来自硬件。每项 `HardwareOption(Value, Label)` 的整数值唯一且稳定，文字包含必要的单位。只能列出当前条件允许选择的值。 |
| `SetAsync(int value)` | 写前核对目标和供电条件。厂商拒绝或调用失败时报告原因。界面在写入后重新读取并比对 `Current`，不能用缓存的目标值代替读回。 |

例如 21LF 在电池供电时提供以下三个档位。只有确认接入交流电时才加入极客模式。值是服务的档位编码，和按钮下标无关。

```csharp
List<HardwareOption> choices = [new(1, "节能"), new(0, "智能"), new(3, "性能")];
if (power.AcLine == 1) choices.Add(new(4, "极客"));
return new HardwareState(mode, choices);
```

最多五项会渲染为按钮，是否出现在托盘总览由 `ShowInOverview` 决定。更多选项只在详情页显示滑块和应用按钮，滑块按列表顺序取值。亮度等选项应有序且包含当前值。

## 适配边界

- [机型判断](../plugins/ThinkBook/ThinkBookModel.cs) 要求 BIOS 厂商 `LENOVO` 和产品 `21LF`，或同一厂商下 `SystemVersion` / `SystemFamily` 精确匹配表中机型。保留 `thinkbook-21lf` 清单 ID 以沿用启停设置。不会对所有联想电脑发送命令。
- [ITS 协议](../plugins/ThinkBook/ItsProtocol.cs)：`PowerSlider` 版本至少 8192 时使用 `LenovoProcessManagement`，依据 `ITS_FN_Capability` 的 `0x10` 位选择 `ITS_CurrentSettingV` 或 `ITS_CurrentSetting`。智能、节能、性能、极客对应 163、164、165、172。供电未知或用电池时不开放极客。
- 旧版只在存在 `LITSSVC\LNBITS\IC\MMC` 时采用，按 `AutomaticModeSetting/CurrentSetting` 识别。智能、节能、性能依次为 `135`、`134→146`、`134→148`。旧版极客叠加需要额外驱动操作，不写入。两条路径均要求服务运行、档位有效，失败不改走另一条路径。
- [键盘背光](../plugins/ThinkBook/KeyboardBacklight.cs) 独立检查 EnergyDrv。仅在 KBLC 能力为 `0x07` 且当前状态有效时支持四档。读取用 `0x32`，写入用 `0x33 | (档位 << 16)`，返回状态的位 1–2 表示当前档位。其他能力值不可套用此编码。

| ThinkBook 机型 | 本项目证据 |
|---|---|
| 14 G6+ AHP（21LF） | 既有实机适配；本轮实机复核现代 ITS 读取 |
| 14 G6+ IMH、16p G5 IRX、16p G6 IAX、16p G6 ADR、16 G8+ IPH | 型号和协议模拟测试，待逐机验证，不代表每台都有四档背光或极客模式 |

新机型请按 [硬件验收](hardware-acceptance.md) 记录服务路径、供电、操作前后读回及恢复结果。不要提交序列号。协议参考见 [第三方说明](../THIRD-PARTY.md)。
- [XiaomiModes](../desktop/XiaomiModes.cs) 通过原厂 `XiaomiHost` 读写档位。机型识别、设备服务安装和档位选择是三个不同的判断，见[小米性能档位](#小米性能档位)。
- [PanelBrightness](../desktop/PanelBrightness.cs) 仅控制唯一活动内屏。按 WMI 提供的亮度级别生成列表，写入方法可能没有返回对象，结果以重新查询为准。
- 阻塞调用移出 UI 线程。跨进程调用沿用宿主校验和超时。不要擅自提权、改 BIOS、改启动类型或切换 Windows 电源计划。

## 小米性能档位

对照两版 `XiaomiPCManager.dll` 中的 `PerformanceModeModelProvider`，按 `BaseBoardProduct` → `SystemSKU` → `SystemProductName` 的顺序读取 BIOS，每个字段取第一个独立的 `TM` 加四位数字。

- 诊断报告的「机型」和锁定键 OSD 归属使用首个匹配的硬件码，包括下表中的 GamingBox 代码。诊断只显示完整匹配 `TM[0-9]{4}` 的代码。识别到 TM 硬件时，锁定键提示交给原厂。
- 小米电脑管家性能插件跳过下表中的代码，继续查找后续字段。若找不到可用的 TM 代码，HyperFluent 不调用管家性能接口，也不启动 Fn+K 监听。

| GamingBox 代码 | 证据范围 |
| --- | --- |
| TM1705、TM1801、TM1802、TM1806、TM1945、TM2017、TM2037 | PR #8 提供的前端/机型识别分析；本仓库未取得这些型号的真机记录 |
| TM2101 | PR #8 贡献者在 TIMI A7R、GamingBox 1.4.1.858 上的真机记录；独立插件仓库另有同机型协议和性能读写记录 |

例如，仅识别到 `TM2101` 时，诊断显示 `TM2101`，管家性能插件不提供档位。若后续字段还包含 `TM2420`，诊断仍显示 `TM2101`，锁定键提示仍由原厂负责，性能插件和 Fn+K 则按 `TM2420` 及下述运行条件判断。

独立部署从所选原包的 `support_tm_list` 判断能否安装[小米设备服务](guide.md#服务归属与清理)，不依赖账号登录。版本对应关系见 [adapter.rs](../src/adapter.rs)。

| 原包 | 设备服务 EXE 版本 | 安装清单举例 | 性能分组差异 |
| --- | --- | --- | --- |
| 6.0.2.47 | 4.1.1.870 | 包含 TM2420、TM2431 | TM2431 固定进现代组 |
| 6.0.0.39 | 4.1.1.726 | 不含 TM2420、TM2431 | TM2431 取决于能力返回；TM2429、TM2430 虽也在现代组名单中，仍优先走 P58/P59 |

**已有独立部署的设备服务补装条件**

- 0.6.3 的 MSI 和 ZIP 共用当前用户的配置，没有通用的旧桌面版本标记。启动时在补写偏好前读取原有 `SetupMode`、`RuntimeVersion` 和 `SetupDraft`。只有已完成独立部署、保存版本与当前运行时一致、无需进入向导且尚未处理过引导的配置才进入检查。后台、右键发送和控制中心可保留资格，提示时机为首次打开主窗口。
- [DeviceServiceStatus](../desktop/DeviceServiceStatus.cs) 用 `XiaomiModes.DetectModel()` 的结果匹配[当前版本目录](../compatibility/runtimes.json)的 `modelCodes`。仅已验证的托管运行时、当前版本无原版客户端且服务为 `missing` 时可提示。已停止的托管服务可手动启用。接管和共存沿用原厂管理，`external` 仅说明服务属于其他安装，无法据此判断运行状态。
- 启用前重新读取服务并比对机型、运行时、归属和状态。需要原包时，缓存须匹配本程序的下载记录，再由核心 `inspect` 复核签名、版本、适配器和原包机型清单。缓存失效时保留原文件，另选原包或明确选择临时下载。已注册的服务不能重复部署。

按原厂 `PerformanceModeMapping.GetVisibleModes` 的顺序，取首个命中的组。现代能力指 `is_support_longbatterylife_and_intelligent` 返回支持。

| 机型或能力 | 额定交流电 | 非额定交流电 | 电池 |
| --- | --- | --- | --- |
| TM2429、TM2430 | 静谧、智能、极速 | 静谧、智能、极速 | 省电、智能、极速 |
| TM2409、TM2411、TM2424–TM2428、对应版本的 TM2431，或有现代能力 | 静谧、智能、狂暴 | 省电、智能、极速 | 省电、智能、极速 |
| TM2420、TM2421 | 静谧、均衡、极速 | 省电、均衡、极速 | 省电、均衡、极速 |
| TM2422、TM2423 | 静谧、智能、极速 | 省电、智能、极速 | 省电、智能、极速 |
| TM2417 | 静谧、均衡、极速 | 静谧、均衡、极速 | 静谧、均衡、极速 |
| 其余已识别型号 | 静谧、均衡、极速、狂暴 | 静谧、均衡、极速、狂暴 | 静谧、均衡、极速、狂暴 |

- 显示狂暴不表示可切入。只有选项受额定供电影响的组才在接电读档时查询适配器；任何组切入狂暴前都要通过 `get_workLoad_mode_decepticon_enable` 预检。
- 在界面手动选择省电时，`get_first_set_powersave` 返回 0 会先要求确认，取消或倒计时结束不切档。Fn+K 直接循环，不弹这个对话框。写入前读取状态，写入后核对实际档位。`get_workLoad_mode` 只接受 0、1、2、3、10、11，未知编码不用于切档或同步互联节能。
- 独立部署和接管模式在管家性能插件匹配到型号、运行时就绪后，监听 `root\wmi` 的 `HID_EVENT20`。按键 `[01 28 01 ...]` 按当前档位列表循环，档位通知 `[01 16 ...]` 刷新可见硬件读数。独立互联在使用电池且关闭手动互联节能时，还会在后台读回档位，按是否为 11 同步互联节能。读取过程中到达的多次变更合并处理，较新的本机读回、切换供电或退出会话会使旧读数失效。供电变化和 Windows 恢复也会请求刷新。共存、仅本地、配置中或 WMI 不可用时不处理热键。原版客户端运行时由原版切档。

**0.6.4 已验证的范围：**

- 两版原包分别与对应的原厂 DLL 对照，每版 60,000 组可见档位和 20,000 组额定电源判断均一致。首次省电确认、切换前供电变化、写后读回及唤醒刷新使用模拟环境验证。
- 隔离目录中，6.0.2.47 仅装设备服务，6.0.0.39 先装账号服务再补装设备服务。两条路径均拒绝重复部署和错误版本；卸载比对验证了保留用户新增、修改的文件和非托管账号日志。使用真实原包和签名校验，未在 Windows 中注册或移除服务、驱动。

- [#2 的真机记录](https://github.com/xiaobaiwud12/HyperFluent/issues/2#issuecomment-7937600322)来自贡献者 SinkMtdcr86 的分支：TM2420、Windows 10 22H2、6.0.2.47 独立部署，循环切档、原生 OSD 和界面同步通过。本仓库独立实现的按键分类、防抖、交接、供电预检和读回已有模拟测试，不代表本版或其他机型通过真机验收。

真机反馈请注明原包版本、TM 型号、部署方式和设备服务状态；接电和电池下分别记录按一次前后的实际档位、OSD 和界面读数。再确认原版运行时不会双切、托盘退出原版后能继续切档。不要附序列号。

## 原厂条件与只读诊断

[XiaomiHardware.cs](../desktop/XiaomiHardware.cs) 按 BIOS 首个硬件码核对原包清单。混合字段保留硬件身份，管家性能提供者按前文规则另选。原厂实际匹配的 BIOS 字段顺序待混合机型验证。

| 原厂动作 | 6.0.2.47 | 6.0.0.39 |
| --- | --- | --- |
| XiaomiEcIo | TM2409、TM2411、TM2422 至 TM2431 | 同组去掉 TM2431 |
| P52_Hid_Driver.cmd | TM2424、TM2431 | TM2424 |
| XiaomiIoTSvc | TM2424 至 TM2431，驱动另需 `ACPI\IOTD0000` | 原包缺少这条安装路径 |

对应 TS 清单 `install.final.functions` 下标 1、3 及新版 7。P52 脚本安装 `Xiaomi\VirtualControlHID`。新版该设备与 `VHid` 的报告描述符均含消费控制集合，通用键鼠共享使用的 `VirtualHID` 则有键盘、鼠标、笔及触控集合。EC 日志接口、P52、IoT 对 Fn+K 的必要性尚未证实。

两版 `MiSmartShare\Driver_Install.cmd` 第 13–22 行及四份无线 INF 内容一致。脚本由 PCI 0B48:7922、14C3:7961 或 10EC:B852 触发。WLAN 的 `mtkwl6ex.inf`、`netrtwlane601.inf` 还要求匹配 SUBSYS，分别有 31、21 个完整 ID。蓝牙的 `mtkbtfilter.inf`、`rtkfilter.inf` 独立匹配 18、2 个 USB ID。联发科要求 MI_00。只读采集区分设备枚举、WLAN 绑定服务、蓝牙 LowerFilters 配置、设备驱动版本、PnP 问题码和最近无线开关。开关缺少读数时显示未知。过滤器是否实际加载、厂商 BLE 分支选择、直连与重连结果还需实机验证。

## 原厂热键和屏幕提示

两版主包的安装清单分别在 `install.final.functions[15]` 和 `[13]` 把 `res\Image\OSD_resource.7z` 展开到同目录。对两版 `OSDUtility.exe` 静态核对，选图函数 RVA 分别为 `0x21C40`、`0x21A20`。读取 `AppsUseLightTheme` 成功且值为 0 时用 Dark，其余用 Light。缩放百分比取窗口 DPI 除以 0.96 后四舍五入。100% 用 `CapsLock_Dark.png` 这样的文件名，其他缩放用 `CapsLock_Dark@150.png` 等精确百分比。候选属性查询失败时保留基础路径。两版均有 `TouchScreenOn_Dark@100.png` 这个例外，未发现对应无后缀暗色图。文件存在但解码失败时的实际画面待测。

在离线目录使用 [VerifyOsdResources.ps1](../tests/Modes/VerifyOsdResources.ps1) 传入 `-Version` 和 `-Archive` 核对归档名及主题、缩放组合。另传 `-ImageDirectory` 可检查展开的全部文件及 PNG 文件头。6.0.2.47 为 56 组 1904 张，6.0.0.39 为 50 组 1700 张。签名和原包版本由部署层核对。

在小米 TM 机型上，由原厂 Windows 服务 `MiDeviceService` 通过 `OSDLauncher.exe` 启动用户会话中的 `OSDUtility.exe`。窗口、图像和淡入淡出由 `OSDUtility` 绘制，它还处理部分热键操作。以 6.0.2.47 为例，刷新率切换也受原厂提示总开关影响，因此不能用关闭总开关的办法去重。

- 独立部署只选设备服务时，先验证原厂服务、启动器和提示程序，登记管家路径，再启动服务。账号服务仍可稍后单独添加。接管与共存不重写原版登记。
- HyperFluent 不拉起第二份提示程序，不改原厂 OSD 开关，也不在 TM 机型轮询 CapsLock / NumLock。未启用设备服务时不会改用自绘提示。
- **Fn+K 是例外**：两版原包的 `MiDeviceServiceEntry.dll` 在 `HandleRegResult` 收到按键后会枚举进程。没有 `XiaomiPcManager.exe` 和 `XiaomiPcManager2.exe` 时，跳过 `HandleFnKSwitch`；仅有 `OSDUtility.exe` 不满足此条件。检测到原版客户端后，还要通过原厂授权判断才会进入切档分支。
- HyperFluent [处理按键](../desktop/HardwareControls.cs)和[写档前](../desktop/XiaomiModes.cs)都要求两个原版客户端均未运行，进程路径无法核对时也让出切档。档位变化通知用于刷新和同步互联节能，不触发切档。350 毫秒防抖只约束 HyperFluent，自身与原版之间没有跨进程互斥锁，原版启动或退出瞬间的交接仍需真机验证。

两版原包检查覆盖 `OSDLauncher.exe` 与 `OSDUtility.exe` 的签名、提示程序版本、刷新率配置和锁定键资源清单。真实按键、硬件动作和屏幕提示须分别按[真机验收 K1–K3](hardware-acceptance.md)记录。

## 切换原版后的硬件设置

在 HyperFluent 0.6.4 中，通过「更多原版工具」临时切换，保持 HyperFluent 运行，再从原版托盘退出。[切换流程](../desktop/MainWindow.xaml.cs)只交接互联，[停止操作](../desktop/ManagerRuntime.cs)针对自己启动的 `MiSmartShareHost`，不停止 `MiDeviceService`，也不写回旧硬件设置。关闭原版窗口不等于从托盘退出。这里不讨论重新部署、换版本或卸载。

下表依据小米电脑管家 6.0.2.47 的原厂接口和服务文件静态分析，前提是机型支持且相应组件已安装。**设置能读回、退出原版后功能仍有效、HyperFluent 立即显示新值，是三项不同的验收结果。** 原版与 HyperFluent 来回交接仍待小米笔记本实测。

| 功能 | 原厂依据 | 切回后的预期及限制 |
| --- | --- | --- |
| 性能档位 | 两端通过 `XiaomiHost` 读写 `get_workLoad_mode` / `set_workLoad_mode` | 同一供电条件下预计保留。WMI 档位通知可触发刷新，未接入原厂业务回调 `register_workLoad_mode_change`；未收到通知时可重新进入页面读回。 |
| 充电保护和阈值 | `MiDeviceServiceEntry.dll` 的 `RestoreChargingProtect` 有读取注册表 `ChargingProtect`、`ChargingThreshold` 的记录 | 原厂服务有恢复机制，预计保留。HyperFluent 未接入 `get_charging_protect`、`get_charging_threshold`；仍需观察实际停充点。 |
| AI 亮度 | 同一服务有注册表开关、`MiAIBrightnessAutoStart` 和独立的 `MiAIBrightness.exe` | 开关预计保留，持续调节依赖原厂后台。HyperFluent 的 Windows WMI 亮度不是 `is_support_ai_brightness` / `get_aibrightness_state`。 |
| 触控板 | `svrc_adapter.dll` 包含 `WindowsTouchpadParametersApi` 读写接口；`SvrCModule.dll` 另有手势请求 | 系统接管的参数预计保留，不能据此认定特殊手势仍生效。HyperFluent 未接入 `get_touchpad_pressing_sensitivity`、`get_touchpad_gestures_mode`；妙享桌面跨设备输入不能替代。 |
| Fn+K | 独立部署和接管模式通过 `HID_EVENT20` 监听按键，复用原厂业务宿主切档 | 快捷键由运行中的客户端处理，不是可保存的档位值。原版管家进程存在时优先交回原版，不另画 OSD。 |
| 电池健康 | 原版提供 `get_battery_health_status` | 只读，不涉及保留设置。[电脑信息](../desktop/ComputerInfo.cs)中的满充容量和循环次数不是该健康状态。 |

适配时优先复用原厂接口，不另存一套硬件配置。验证时固定机型、版本和供电，记录原值 → 在原版修改 → 托盘退出后先观察实际行为 → 再打开相应页面读回 → 恢复原值。不要用重开原版后的读数证明它退出期间仍在工作。

## 验收清单

| 场景 | 记录 |
| --- | --- |
| 不匹配机型 | 不显示该插件，不向对应设备写入。 |
| 匹配但组件缺失或调用失败 | 能识别不可用原因，其他插件仍能显示。 |
| 交流电、电池及切换瞬间 | 选项与实际供电一致，切换后拒绝失效的目标。 |
| 主窗口和托盘往返 | 记录机型、服务版本、初值、请求值、实际读回、另一入口刷新值。 |
| 恢复和发布 | 恢复初值，复核相关电源计划和亮度。用解压版检查插件和依赖是否随包交付。 |
