# Windows 隔离实验室

`tests/windows` 使用 QEMU/WHPX 在隔离 Windows 中执行[工程验收](engineering.md)的 R01、R04、R07–R09。每次运行建立独立覆盖盘，保留串口和关机证据。测试人员先取得实验室独占使用权，核对 Windows 媒体许可、原厂条款和可用空间。

> 来宾脚本会安装和卸载 MSI、部署原厂组件、写服务、驱动及注册表、修改防火墙并重启。仅由实验室引导程序在专用可丢弃来宾中运行。维护者在宿主执行的 `eng/Check-Upstream.ps1` 只做签名、清单及临时目录解包校验。

## 适用范围

- 实验室由 `tests/windows/lab.py` 驱动，QEMU 负责虚拟机，WHPX 提供硬件加速。
- 新盘的 `ready` 记录构建号、角色键和 QEMU 硬件参数，`serial.log` 记录制备标识或来宾步骤。单例和汇总收据都核对 `baseKey`。发行验收还要核验来源、时效和完整矩阵。
- 真机和硬件适配另见 [hardware-acceptance.md](hardware-acceptance.md)；隔离系统的验收状态见 [engineering.md](engineering.md)。

## 统一入口

在 PowerShell 7.3+ 中从待验收检出运行。实验室为私有目录，使用绝对路径 `-Lab`，且同一时刻只有一位操作者。开始前记录领用、版本、分支、SHA、基础盘角色和上次中止位置。交还前确认 QEMU 全部退出，记录失败目录和是否已产生收据。

### 本地配置

在实验室根目录保存 `inputs.json`。下例使用相对实验室的基础盘目录名，原包和稳定基线用本机绝对路径，替换为实际路径。基础盘、上游和更新夹具准备方法见后文。

```json
{
  "bases": {
    "10": "standard-base10", "11": "standard-base11",
    "10-oem": "oem-base10", "11-oem": "oem-base11",
    "11-device": "device-base11"
  },
  "baselines": "E:\\LabInputs\\stable",
  "installers": {
    "6.0.2.47": "E:\\LabInputs\\XiaomiPCManager_6.0.2.47.exe",
    "6.0.0.39": "E:\\LabInputs\\XiaomiPCManager_6.0.0.39.exe"
  },
  "redist": "VcRedist.exe",
  "webview": "WebView.zip"
}
```

`baselines` 目录须含 `HyperFluent-0.6.3-win-x64.msi`，摘要必须与最新正式版一致。候选使用以下五张盘，公开复验使用两张普通盘及两张 OEM 盘。制备、预检和运行须使用同一组 `--accel`、`--cpu` 参数。

| `bases` 键 | 场景 | 主板与网卡 | 精确 BIOS 标识 |
|---|---|---|---|
| `10`、`11` | 其余普通场景 | `QEMU / HF-Board`，无网卡 | `HyperFluentDisposable` |
| `10-oem`、`11-oem` | 同一系统的 `takeover`、`takeover-upgrade`、`coexist` 共用 | `Xiaomi / TM2420`，受限 e1000 | `HyperFluentDisposable` |
| `11-device` | `device`、`device-vfs-cli`、`device-vfs-external` | `Xiaomi / TM2420`，受限 e1000 | `HyperFluent/Disposable` |

独立复验记录授权、OS 完整版本、WebView2 版本、前台遮挡、宿主归属与模块回读。

### 发行负责人操作

`eng/Run-WindowsLab.ps1` 接收 `-Phase candidate|published -Lab <绝对路径> -Packages <资产目录> -Manifest <清单> -Baseline <对象> -Tag <标签> -Output <收据路径>`。它校验本地提交及资产，串行运行场景，按需构建上一版号的离线测试 DLL。两个阶段均传 `-AcceptXiaomiTerms`，公开阶段另传对应的 `-Verification`。普通单例运行留作排障。以下总入口由发行负责人在授权后使用，会写受保护的验收变量并触发 RC。

```powershell
# 在干净、已冻结且与远端一致的 main，使用已登录的 gh
$Lab = (Get-Item -LiteralPath $env:HF_WINDOWS_LAB).FullName
./eng/Invoke-Release.ps1 -Version 0.6.4 -RcNumber 1 -Lab $Lab -AcceptXiaomiTerms
```

| 阶段 | 必需场景与证据 |
|---|---|
| `candidate` | 两版原包合同。Win10 和 Win11 各跑 `clean`、`interrupt`、`lifecycle`、`managed`、`takeover`、`coexist`。Win10 增加 `10-managed-primary`，Win11 另跑 `device`、`account`、`pickers`、`update`、`reentry`、`device-vfs-cli`、`device-vfs-external`，两系统各加独立、接管直升，共 24 例（9 + 15） |
| `published` | 公开取回同一对资产，校验发布身份、摘要和稳定渠道。Win10、Win11 各跑 `lifecycle`，Win11 加 `update`，两系统还须复跑独立、接管直升并重新检查主维护原包，共 7 例。`lifecycle` 实装基线 MSI 再升级、重启和卸载。`update` 在来宾中以本地传输夹具驱动 WinUI，验证 ZIP、MSI 与偏好保留 |

Win10 的两个独立部署用例从同一张 `10` 普通盘分别新建覆盖层，均使用 `--scenario managed`。`10-managed` 使用 `--tier compatible`（6.0.0.39）和 `--redist`，先验证缺少 VC++ 时无半部署。`10-managed-primary` 使用 `--tier primary`（6.0.2.47），直接验证原包自带的运行库。其他原包场景也采用主维护版。每份收据须匹配用例名、原包版本和同一冻结构建的两份资产。

`release` 环境限定 main。`HF_LAB_CANDIDATE` 保存通过后的最小汇总，`HF_LAB_STABLE` 仅在公开 RC 复验通过后写入。推荐保留的公开证据是工作流链接、标签、版本、提交及脱敏结果。完整原包、路径、虚拟盘、串口和账号材料留在本地。正式晋升另行授权；`-Promote` 会触发正式版，必须核准已通过公开复验的同一 RC。

### 按基础盘预跑候选

在干净的冻结 main 上，使用已核准的 CI 目录和同一 RC 标签。下例的 `$runId`、`$attempt` 为该构建的运行 ID 和尝试号。`-BaseKey` 一次指定一个基础盘键（`10`、`10-oem`、`11`、`11-oem`、`11-device`），仅适用于 `candidate`，与 `-Output` 互斥。

```powershell
. ./eng/Acceptance.ps1
$repo = 'xiaobaiwud12/HyperFluent'
$tag = 'v0.6.4-rc.1'
$packages = Join-Path $Lab "$tag/ci-$runId-$attempt"
$manifest = Join-Path $packages 'release-manifest.json'
Assert-RemoteMain $repo (git rev-parse HEAD)
Assert-BuildSource $repo (Get-Content $manifest -Raw | ConvertFrom-Json)
$baseline = Get-UpgradeBaseline $repo '0.6.4'
./eng/Run-WindowsLab.ps1 -Phase candidate -BaseKey 11 -Lab $Lab -Packages $packages `
    -Manifest $manifest -Baseline $baseline -Tag $tag -AcceptXiaomiTerms
```

`11` 只预检 Win11 普通盘，核对本组原包并运行 9 例。其中 `reentry` 验证解包中断重入、缺件修复保护、卸载中断续办及重启清理。预跑仅保存原目录下的单例收据。发行负责人执行总入口时重新预检五个角色、核验双原包和每份收据，补跑缺项。候选须集齐 24 例，公开复验另需 7 例。

`11-device` 的两个 VFS 用例各开独立差分盘。`device-vfs-cli` 使用产品命令安装驱动，验证挂载期间拒绝移除与卸载预检、内存文件读写、释放、注销重启、重新安装及完整卸载。`device-vfs-external` 验证预存同版映像和已有登记均受保护，完整卸载重启后外部驱动仍运行。真实手机授权与远程文件读写另做双端验证。本地 RC 的 `HF DIAGNOSTIC PASS` 仅作诊断，候选收据须来自冻结 CI 资产。

### 失效与恢复

- 清单与单例、汇总用 schema 2。成功 main push 的运行 ID、attempt、SHA、版本、标签、阶段、原包版本、基线、两份资产、完整且唯一的场景必须吻合。单例完成时间位于构建与汇总之间，公开来宾还须晚于或等于相应验证时间。自构建起上限 30 天，实际工件提前过期、缺失、重跑、主线前移时立即失效。新构建用新收据，禁止手改时间或替换证据。
- `tests/Release.ps1` 通过模拟错误输入复验门禁和纠正后的成功路径，包括同名标签、远端 main 前移、过期、丢失、重复、版本或尝试号不符、等长损坏以及只读恢复。实际发布还需真实的成功 CI、受保护环境和隔离验收。
- 某次来宾失败后，先确认对应 QEMU 结束，保留该目录全部内容。只将失败的叶目录改为带时间后缀的归档名，保持 backing 路径和其余成功目录原样。纠正环境后以相同参数调用总入口，已有单例逐个核验。缺收据的非空目录、错误收据均须先处理，禁止把失败结果改为通过。
- CI 下载中断时只归档标签目录下失败的 `ci-<run>-<attempt>`。验证收据下载中断时归档 `verification-<验证运行>-<attempt>`，公开资产取回中断时归档 `downloads-<验证运行>-<attempt>.partial`。若完整目录校验失败，归档对应的 `downloads-<验证运行>-<attempt>` 并核对失败原因。
- 恢复前分别核对远端标签与 Release。创建入口发现任一同名记录即中止，并在创建前复查远端 main。只有标签或只有 Release 时保留现场，交发行负责人核查，禁止覆盖、补建同名版本或重复触发创建。
- **RC 已公开**时只走复验。若公开后远端验证未完成，选择 `Publish and verify` 工作流的 `verify-candidate` 通道，指定相同版本及 RC 序号；该通道仅有读取权限，核准已存在标签及原候选证据。若远端验证已成功，直接用对应的工作流运行 ID 恢复本地公开复验。下例只填写已核准的验证运行 ID，不是构建运行 ID。

```powershell
./eng/Invoke-Release.ps1 -Version 0.6.4 -RcNumber 1 -Lab $Lab -AcceptXiaomiTerms -VerifyRunId $verifiedRunId
```

若公开内容与候选不一致，停止晋升并保留现场。新候选另用序号，保持原标签、历史资产和正式渠道。签名接入及回退见[工程验收](engineering.md)。

## 准备环境

| 项目 | 已核对的本地事实 | 使用要求 |
|---|---|---|
| 宿主 | Windows x64；`lab.py` 在 Windows 上默认 `--accel whpx` | 需要启用 Windows Hypervisor Platform。脚本没有 WHPX 预检；缺失时 QEMU 会启动失败。可改用 `--accel tcg`，此时 CPU 为 `max`，速度较慢。 |
| QEMU | `.local/windows-lab/qemu/` 下为 QEMU 11.2.0；`qemu/VERSION` 为 `11.2.0`；含 `qemu-system-x86_64.exe`、`qemu-img.exe`、`share/`；根目录有 `QEMU_11.2.0_Machine_X64_nullsoft_zh-CN.exe` 和同名 yaml | `lab.py` 按当前工作目录严格解析 `qemu/qemu-system-x86_64.exe`、`qemu/qemu-img.exe`、`qemu/share`。必须从 `.local/windows-lab` 启动。本文不提供下载地址。 |
| Python | Python 3.14.6 venv，`tests/windows/requirements.txt` 固定 `pycdlib==1.23.0` | 首次在实验室根目录运行 `python -m venv py`，再用 `py\Scripts\python.exe -m pip install -r <检出目录>\tests\windows\requirements.txt` 安装依赖。 |
| UEFI 变量模板 | `.local/windows-lab/vars.fd`，540672 字节 | `prepare` 从实验根目录复制 `vars.fd`；`run` 从基础盘复制。 |
| 安装媒体 | 根目录有 `win10.iso`（4,898,582,528 字节）、`win11.iso`（5,060,020,224 字节）、`win11-enterprise.iso`（5,112,850,432 字节） | `prepare` 只读取 `win10.iso` 或 `win11.iso`。`win11-enterprise.iso` 不被脚本自动使用。媒体来源和许可由操作者负责。 |
| 候选包 | `candidate-*/` 下有 `HyperFluent-0.6.4-win-x64.msi` / `.zip` 及解包目录（本次核对值） | `run` 要求 `--packages` 目录中存在 `HyperFluent-<version>-win-x64.msi` 和 `.zip`。版本变化后重新构建，不要手工改名冒充。 |
| 可选输入 | `--previous`、`--fixture`、`--installer`、`--redist` 均由操作者本地提供 | 原厂安装包、运行时和驱动不在仓库内；不要提交或上传。 |

从验收检出根目录解析脚本绝对路径。`$env:HF_WINDOWS_LAB` 指向本机实验室绝对路径。

```powershell
$runner = (Resolve-Path tests/windows/lab.py).Path
$Lab = (Get-Item -LiteralPath $env:HF_WINDOWS_LAB).FullName
Push-Location -LiteralPath $Lab
try {
    .\py\Scripts\python.exe $runner run 11 --name clean11-check --base standard-base11 --packages candidate-ci --version 0.6.4 --scenario clean --discard
    if ($LASTEXITCODE) { throw '来宾验收失败，保留运行目录' }
} finally { Pop-Location }
```

初次制备时在上例的 `try` 内按需使用下列命令。只在已核准许可条件且目标目录尚未使用时执行 `prepare`。每张盘确认成功后再登记到 `inputs.json`。Win10 的普通和接管盘分别将 `11` 改为 `10`，使用独立目录。

```powershell
.\py\Scripts\python.exe $runner prepare 11 --scenario clean --name standard-base11 --accept-evaluation-terms
.\py\Scripts\python.exe $runner check 11 --scenario clean --base standard-base11
.\py\Scripts\python.exe $runner prepare 11 --scenario takeover --name oem-base11 --accept-evaluation-terms
.\py\Scripts\python.exe $runner check 11 --scenario coexist --base oem-base11
.\py\Scripts\python.exe $runner prepare 11 --scenario device --name device-base11 --accept-evaluation-terms
.\py\Scripts\python.exe $runner check 11 --scenario device --base device-base11
```

- `--timeout` 默认 2400 秒，覆盖整次 QEMU 启动。出现阶段超时先定位最后一条串口输出。
- `--accel` 默认在 Windows 为 `whpx`；没有 WHPX 时用 `--accel tcg`。
- `prepare` 必须给 `--accept-evaluation-terms`，否则直接报错；`run` 不检查该开关。该开关是操作者的许可确认门槛，不是授权绕过。
- `HF_SOURCE_COMMIT` 可覆盖 receipt 的提交号；未设置时脚本在仓库根执行 `git rev-parse HEAD`。`HF_SOURCE_RUN_ID` 可选。没有 git 且没有设置 `HF_SOURCE_COMMIT` 时，receipt 生成会失败。

## 磁盘与目录

```text
.local/windows-lab/
  qemu/                         QEMU 11.2.0
  py/                           Python 3.14.6 venv + pycdlib 1.23.0
  vars.fd                       UEFI NVRAM 模板
  win10.iso                     本地安装媒体
  win11.iso                     本地安装媒体
  win11-enterprise.iso          存在，但 lab.py 不读取
  base10/、base11iot/           旧版普通盘
  standard-base10/、standard-base11/  两个系统各自的普通盘示例
  oem-base10/、oem-base11/      两个系统各自的接管与共存盘示例
  device-base11/                另行制备的 26100 设备服务盘示例
  base11/                       不完整：无 ready，有 stop 标记
  candidate-*/                  候选 MSI/ZIP 和解包目录
  <run-name>/                   每次 run 的覆盖盘、test.iso、日志、截图、receipt
```

本次核对到的关键状态：

| 路径 | 事实 | 判断 |
|---|---|---|
| `base10/ready` | 内容为 `19044`，磁盘约 8.7 GB | 普通盘制备标识匹配。实测 19044.1288 来宾宽限期为零，需另核评估时段 |
| `base11iot/ready` | 旧标识 `26100`，磁盘约 10.2 GB | 获许可的普通差分盘可在原配置启动。改变硬件后的 OEM 场景仍缺有效条件 |
| `base11/` | 没有 `ready`；`disk.qcow2` 仅 393216 字节；存在 `stop` 文件 | 不是完整基础盘，不能直接作为 `--base`。 |
| `candidate-*/` | 本次核对为 0.6.4；MSI 约 94 MB，ZIP 约 115 MB；部分目录含 `layout/` 或解包目录 | 构建产物，不是原厂安装源；按实际版本重新生成。 |
| `*.interrupted` | 例如 `managed10-05/qemu.log.interrupted` | 中断运行的本地证据，不是可复用状态。 |

`prepare` 会：

1. 检查 `--accept-evaluation-terms`。
2. 从当前目录读取 `win10.iso` 或 `win11.iso`。
3. 生成 `setup.iso`（卷标 `HFSETUP`），写入从模板生成的 `Autounattend.xml`、`Init.ps1`、`Boot.ps1`。
4. 用 `qemu-img create -f qcow2 ... 80G` 新建 `disk.qcow2`，并复制根目录的 `vars.fd`。
5. 首次启动从安装媒体引导；`Unattend.xml` 创建 EFI/MSR/主分区，安装镜像索引 1，建立 `LabUser` 管理员和自动登录。
6. 首次登录执行 `Init.ps1`，实查主板和网卡数，注册 `HyperFluentLab` 登录任务。串口输出 `HF BASE READY <build> <standard|oem|device> <主板型号>`。
7. 结束后清理 `setup.iso`。来宾正常关机并核对串口中的制备标识后才写 `ready`。

`run` 会：

1. 用 `check` 同样的规则预检。`ready` 的构建号、角色键、硬件参数必须匹配，`serial.log` 必须恰有一条符合本次角色的制备标识，`disk.qcow2` 和 `vars.fd` 必须存在且非空。缺项或冲突会在制盘和启动前阻断。
2. 生成 `test.iso`（卷标 `HFTEST`），放入 `Guest.ps1`、`Ui.ps1`、`Runtime.ps1`、`Pickers.ps1`、`Version.txt`、`Scenario.txt` 和候选 MSI/ZIP，按场景追加 `Previous.msi`、`Offline.dll`、`Update.ps1`、`Xiaomi.exe`、`Runtime.txt`、`VcRedist.exe`、`WebView.zip`。
3. 用 `qemu-img create -f qcow2 -F qcow2 -b <base>/disk.qcow2 ...` 创建覆盖盘，并复制基础盘的 `vars.fd`。
4. 以只读 CD-ROM 挂载 `test.iso`，启动来宾并收集 COM1 串口日志。验收场景要求末行 `HF PASS <scenario> <version> <build>`，单独诊断 `diag-*` 使用 `HF DIAGNOSTIC PASS` 前缀。两者均要求 QEMU 事件中有 `guest-shutdown`。
5. 仅验收场景生成 `acceptance-receipt.json`。成功且指定 `--discard` 时删除 `test.iso` 和覆盖盘 `disk.qcow2`，保留日志、截图、`vars.fd` 和已有收据。

### 复用已有基础盘

- 旧版纯构建号 `ready` 仅兼容默认参数且串口为 `HF BASE READY <build>` 的普通盘。旧 `device` 盘制备时使用普通主板，切换到 OEM 硬件已触发 `0xC004F00F`。接管、共存和设备服务需在对应主板、网卡和 BIOS 身份下实际初始化并正常关机，禁止手改标记。
- 不要用 `base11`；它没有 `ready`，且带有 `stop` 标记，只能视为未完成或中断的目录。
- 基础盘通过 qcow2 backing 方式被复用；`run` 写的是新的覆盖盘。脚本没有文件锁，也没有只读挂载保护，基础盘的保护依赖操作者不直接启动它、不把其他 VM 指向它。
- 基础盘包含无人值守创建的 `LabUser` 和自动登录配置，可能保留本地账号密码材料，应按含凭据的敏感文件管理；不要复制到共享目录或上传。
- 需要重建时，用新的 `--name` 生成新基础盘，不要覆盖现有基础盘；脚本会拒绝已存在的目标目录。

### 复用本地正版/评估媒体

- 操作者先核对允许的用途、实例和期限。仅在允许的临时测试环境使用 [19044 EnterpriseSEval](https://techcommunity.microsoft.com/blog/windows-itpro-blog/what%E2%80%99s-new-for-it-pros-in-windows-10-version-21h2/2971409) 或 [26100 IoTEnterpriseSEval](https://www.microsoft.com/en-us/evalcenter/evaluate-windows-11-iot-enterprise-ltsc)。两种评估的上限均按 90 天处理。差分层继承原安装时间，串行运行，禁止延长评估、改变时钟或使用个人授权。
- 每次启动在安装前核对系统构建号、角色和评估 SKU，只记录激活状态和分钟数。优先遵守更早的实际到期时间；`EvaluationEndDate` 的空值或 1601 年占位值无效。0 分钟不能判定评估耗尽。若 Windows 无可用期限，必须提供既有实例的时段依据。其他系统仍检查许可或宽限。
- 在实验室的 `evaluations/<基础盘目录名>.json` 记录已确认的评估使用范围。字段 `base` 是目录名，`baseKey` 是角色键，`build` 是构建号字符串，`source` 是原始系统制备目录名，`installDate` 是原来宾安装时间，`until` 是核准使用的最晚时间，两者为 Unix 秒数。`approved` 为布尔值，仅在用途获准时填 true。脚本用原始 QMP 起止时间与来宾 InstallDate 互证，限制最晚时间在初次安装后 90 天内。记录不匹配、明确拒绝、缺时段依据、实际到期、超时、未按检查点重启或缺唯一正常关机事件都会阻断。记录只用于本地准入，不代表取得许可。
- `--accept-evaluation-terms` 只是操作者的确认门槛；`Unattend.xml` 中的 `AcceptEula` 是无人值守安装配置，不等于脚本替你取得许可。不要用它规避授权。
- `win11-enterprise.iso` 虽然存在，但脚本不会读取。若要使用，需由操作者自行准备为实验根目录下的 `win11.iso` 副本，并先在一次性来宾中确认 edition、build 和许可；仓库没有记录该文件的实际来源或可用性。
- `prepare` 成功仅确认角色制备和构建号，许可和应用功能在运行时另验。
- 复用已获许可、状态有效且角色匹配的基础盘时无需再次提供 ISO。三个 ISO 合计约 15 GB，带原包的 `test.iso` 约 1 GB。按实际可用空间预留覆盖盘和失败证据的容量。

## prepare/run 单例

脚本没有全局互斥锁或 PID 锁文件。单例由“每次使用新的目录名”实现：

```python
target = Path(settings.name).resolve()
if target.parent != Path.cwd() or target.exists():
    raise ValueError("Choose a new lab subdirectory")
target.mkdir()
```

因此：

- `--name` 必须是当前工作目录的直接子目录名，不能是嵌套路径；已存在就拒绝。
- 两个进程同时用同一个 `--name` 时，`mkdir()` 只有一个能成功，另一个失败；这不是通用的进程锁。
- 不同 `--name` 在结构上可以并行，但仓库没有并行运行证据；6 GB 内存、4 vCPU、UI 自动化和共享 `qemu/share` 都可能互相干扰，不建议把它当并发能力。
- 必须从 `.local/windows-lab` 运行；`qemu/*` 是相对当前目录解析的。
- 中止：在运行目录创建 `stop` 文件，`lab.py` 轮询到后抛 `InterruptedError` 并在 `finally` 中杀掉 QEMU。被这样终止的运行不会有关机事件，也就没有完整 receipt。
- `--discard` 只删除 `test.iso` 和 `disk.qcow2`；日志、截图、`vars.fd`、receipt 仍在。`prepare` 的 `setup.iso` 在 `finally` 中删除，基础盘保留。
- 失败或中断留下的目录不会自动变成基础盘；只有在 `HF BASE READY` 校验通过并写入 `ready` 后才可复用。

`run` 的必填参数：

| 场景 | 额外要求 |
|---|---|
| 所有 `run` | `--base`、`--packages`、`--version` |
| `lifecycle`、`update` | 还要 `--previous` |
| `update` | 还要 `--fixture`（由 `Build-UpdateFixture.ps1` 生成） |
| `managed`、`account`、`device`、`takeover`、`coexist` | 只在获得原厂条款授权后传 `--accept-xiaomi-terms`，并用 `--installer` 指定匹配 `--tier` 的本地原厂安装包 |
| `coexist` | 另需 `--webview`，ZIP 根目录含 Microsoft 签名的 `msedgewebview2.exe`。原版客户端在来宾中确认隐私政策并启动互联宿主。19044 在原版客户端的 Cross-device Clipboard 通知上点 Got it，向导第一步取得焦点后仍须检查前台和点击点 |
| 可选 | `--redist`（VC++ 运行库安装包）、`--tier primary|compatible`、`--timeout`、`--accel`、`--cpu` |

`--scenario` 可选 `lifecycle`（默认）、`clean`、`interrupt`、`pickers`、`managed`、`account`、`device`、`takeover`、`coexist`、`update`、`managed-upgrade`、`takeover-upgrade`。`device` 验证独立自启、OSD 单实例、初始无账号及后补账号。`account` 专测外部登记冲突、错误阶段、脱敏和恢复。

0.6.3 基线 MSI 的 `PrepareInstall` 依赖 `VCRUNTIME140.dll`。候选与公开复验都给两种部署直升及 `10-lifecycle`、`11-lifecycle`、`11-update` 传入 `--redist`，来宾先安装微软 VC++ v14 x64 运行库，再安装旧版。单独复验这些用例时也要传入该参数。若旧版报 1723 / 1157，先核对 `Previous.msi`、运行库及 `PrepareInstall` 日志。

两阶段的 `lifecycle` 均从已核验的原版 MSI 安装并运行旧程序，升级到 0.6.4 时要求读到 0.6.3。原程序完成中断恢复和仅本地配置，在运行中升级并重启。先核对模式、主题、无向导草稿及原有 SendTo，再无参数启动已安装的主程序。

- 26100 通过 UI 自动化确认主导航出现、无向导下一步，实际切到设置并检查重新配置按钮可用。
- 19044 以该进程的可见、启用且响应的 WinUI 主窗口为准。结合正常退出和配置读回判定，设置页交互仅在 26100 验证。

普通启动须正常退出并再次核对配置，然后单独验证 `--send`、卸载、重装、同名外部快捷方式和用户文件保护、ZIP 启动。`11-update` 使用离线传输夹具验证应用内更新。原版 0.6.3 程序的升级证据取自 `lifecycle`，公开资产的下载证据取自发布复验入口。

`clean` 和 6.0.2.47 的 `managed` 使用原始系统环境。仅 `10-managed` 的 6.0.0.39 在独立部署时传入 `--redist`，来宾先验证缺依赖会中止且无半部署，再安装运行库并继续。

### 部署验收八格

| 构建 | 全新独立 | 全新接管 | 独立升级 | 接管升级 |
|---|---|---|---|---|
| 19044 | 10-managed-primary | 10-takeover | 10-managed-upgrade | 10-takeover-upgrade |
| 26100 | 11-managed | 11-takeover | 11-managed-upgrade | 11-takeover-upgrade |

八格使用 6.0.2.47。全新独立由本次 MSI 核心从签名原包部署六服务和三组驱动，桌面向导复用实际运行时并提交配置。全新接管先装原厂再首次安装 HyperFluent。另保留 Win10 兼容包、缺包拒绝及补包清理。

全新接管在原厂宿主退出后，VirtualHID 可能暂时从当前设备列表消失。退出后立即逐项核对原厂驱动包，再正常重启来宾。卸载前后均要求原始设备标识、INF、版本、服务和客户端登记与安装时一致，且能枚举 VirtualHID。卸载后再核驱动包，任一缺失都阻断。

升级两阶段都用原始 0.6.3 MSI 和 VC++，加主维护原包与原厂条款确认。独立升级含账号服务和三组驱动。26100 用旧核心部署，19044 的旧核心依赖系统 tar，单独从本次 ZIP 取核心到实验目录预置真实运行时，记作“辅助制备后旧版复用”。旧安装目录保持原件。接管使用原厂实际安装，校验服务、驱动及登记。旧桌面亲自完成向导、同意互联、回读模块、进入主窗，之后退出并重开，运行中直接覆盖。只有主题和关闭策略预先设置，不写入完成配置或账号登录状态。

旧程序首次完成向导后，等首页显示监听状态、已启用模块数与向导读回一致，再进入设置核对模式、正常退出（0）并重开。新客户端仍在配置提交、归属核对后立即关窗。升级后与重启后首次开窗前分别核对唯一 MSI 登记和偏好。核实新程序目录与 ZIP 全部文件、服务及驱动归属，再开主窗，核对唯一宿主路径、当前桌面 PID、管道、退出和卸载重启结果。八格都核对监听提示与设置页交互，19044 另核对主窗口可见且响应。缺证保留失败目录。

19044 独立部署向导退出后可能出现 dist_service 的 SCM 7031 事件。全新场景仍在提交配置后立即关窗并要求退出 0。记录服务状态，只观察系统自身的恢复，六服务全部运行后再普通打开，超时阻断。此项验证服务就绪后的可用性，立即重开时若出现 5/6 服务仍须另记反例。独立升级重开旧版前还要再验 7 项服务、登记、驱动和运行时。

单独排查立即重开时，保留第二个窗口并记录 PID。若首页提示 5/6，待系统自行恢复六服务后，在同窗依次进入「组件」、点顶部「刷新」及「启动互联」。核对服务 PID、启动方式和路径，检查宿主归属、首页监听、设置及退出码。避免点击会修改服务的「启用互联服务」。直接启动成功时记录未触发此分支。

接管升级重启后按原厂设置可能自动启动管家。仅在临时来宾、当前会话、原厂路径和唯一进程匹配、参数为 --AutoRun=1、无主窗和互联宿主时结束这个后台进程，随后仍检查完全没有竞争进程。保留原厂启动设置、登记、服务和驱动。

### 可选诊断：Win11 登录启动与应用接力

从实验室根目录运行，`$runner` 指向检出中的 `tests/windows/lab.py`，`$packages` 指向本地 RC 包目录，`$version` 为包内版本。每次使用新的 `diag-` 目录。确认适用的原厂条款后执行。

```powershell
$inputs = Get-Content ./inputs.json -Raw | ConvertFrom-Json
foreach ($case in 'takeover','managed') {
    $base = if ($case -eq 'takeover') { $inputs.bases.'11-oem' } else { $inputs.bases.'11' }
    .\py\Scripts\python.exe $runner run 11 --name "diag-$version-$case-01" --base $base `
        --scenario $case --startup-recovery --packages $packages --version $version `
        --installer $inputs.installers.'6.0.2.47' --accept-xiaomi-terms --discard
    if ($LASTEXITCODE) { throw "启动模拟失败 $case" }
}
```

- `takeover` 在接管配置完成后运行 `--background`，在管道就绪前结束本次新建的互联宿主。核对单次重试、替代宿主归属和监听、重复后台命令保持隐藏、显式前台请求打开同一实例。
- `managed` 先从已安装的投屏驱动中导出显示包，移除托管的显示和音频包，再单独用 Windows 加入显示包。调用 `setup-drivers` 核对仅补装音频、移除后保留外部显示包的 INF 和仓库路径，随后清理来宾夹具。
- 同一 `managed` 来宾使用局域网启动配置，在 Windows 服务报告启动检查点后暂停托管应用接力进程。核对过早修复被拒、主窗口等待满 180 秒、用户确认后替换挂起进程、六服务运行、互联宿主监听以及 `micont_service` 进程和配置保留。测试期间对小米应用的 Windows 防火墙提示选择取消。此操作模拟服务挂起，Lyra 内部绑定故障仍需原厂日志定位。

每格检查 `HF startup recovery verified`、`HF DIAGNOSTIC PASS` 和 QMP 正常关机。该模式仅供本地排障，不生成发行收据。

### 可选诊断：Win11 已部署运行时直升

`managed-upgrade` 的独立诊断入口使用 Win11 26100 普通盘，与正式用例共用真实向导，诊断结果单列。发行负责人在冻结主工作树复核 CI 来源，沿用上文的 `$Lab`、`$packages`、`$baseline`、`$runId`、`$attempt`。`$DiagRoot` 指向单独审阅过的干净诊断检出绝对路径。

```powershell
& "$DiagRoot/tests/windows/Run-ManagedUpgrade.ps1" -Lab $Lab -Packages $packages -Baseline $baseline `
    -ProductCommit (git rev-parse HEAD) -RunId $runId -Attempt $attempt -AcceptXiaomiTerms
```

入口核对原版 0.6.3 MSI 摘要和 0.6.4 CI 双资产。来宾先装 VC 和原版 MSI，用旧核心核验 6.0.2.47 签名并执行 `setup --account` 和三组驱动部署，将六项互联服务设为自动。主题和退出策略作为输入，由旧版真实向导完成配置，不登录账号。

旧版重启后核对托管目录、两项客户端登记、六项互联服务、账号服务和三组驱动。旧桌面及其互联宿主运行中直接安装 CI MSI。再次重启，在启动桌面前复核部署与偏好，普通启动后验证宿主归属和设置页当前模式。正常退出、卸载、重启后检查清理及用户文件保护。`diag-managed-upgrade-<run>-<attempt>/serial.log` 分别记录脚本 SHA、产品 SHA 和 CI 来源。只写新诊断目录，保留失败现场，无候选或发布收据。

### 可选诊断：0.6.4 同版修复、启动与回退

使用 26100 普通盘。指定原始 0.6.3 稳定基线、最终冻结构建和两套旧测试包的目录。每个旧目录都要包含当时配对的 MSI 和 ZIP。脚本固定核验两套旧样本，用本次 CI 清单核验修复包并读取它的实际产品码。

```powershell
& "$DiagRoot/tests/windows/Run-Recovery064.ps1" -Lab $Lab -Packages $packages -Baseline $baseline `
    -ProductCommit (git rev-parse HEAD) -RunId $runId -Attempt $attempt `
    -ReviewPackages $review064 -MixedPackages $mixed064
```

顺序复现双登记和旧文件残留，以完整 MSI 界面安装修复包，在完成页实际勾选启动，再打开开始菜单快捷方式。核验唯一登记、完整 ZIP 载荷、偏好、交互和正常退出。直接降级需有指向当前产品的 MSI 版本阻断记录。再次打开验证可用，完整卸载后保留用户文件，重装原版 0.6.3 走仅本地向导并重开。查看 `diag-recovery-064-<run>-<attempt>/serial.log` 和 `events.log`。此诊断独立于 21/7 场景，仅支持 0.6.4，失败保留现场，成功释放本次覆盖盘和临时 ISO。

## 来宾保护

来宾脚本不是安全沙箱，而是“只允许在标记过的实验来宾里执行”的守卫：

- `lab.py` 向 `Init.ps1`、`Boot.ps1`、`Guest.ps1` 写入与 SMBIOS 一致的固定值。每张盘只接受上表指定的一个精确标识。三处都要求计算机名 `HF-LAB`，`Guest.ps1` 另核对管理员权限。`Boot.ps1` 打开 COM1 后通过 `-Serial` 传给来宾脚本，探针复用该对象。
- `OfflineUpdateClient.cs` 也检查 `Environment.MachineName == "HF-LAB"`；它只从 `C:\HyperFluentLab\release.json` 和 `HFTEST` 光盘读取更新资产，不访问网络。
- `prepare` 和 `run` 按上表使用相同硬件。受限网卡参数为 `user,model=e1000,restrict=on`。两个阶段都保留两个光驱，运行时第二个为空。合成主板仅用于机型分支，受限网卡仍按联网边界管理。
- 没有共享文件夹、剪贴板共享、USB 重定向、音频或可见显示器；`-display none`、`-monitor none`，通过 QMP `screendump` 取 `screen.png`/`failure.png`，通过 COM1 串口写 `serial.log`。来宾内诊断测试使用一个剪贴板哨兵，验证应用不会自动复制，不涉及宿主剪贴板。
- UEFI code flash 以 `readonly=on` 挂载；安装盘和测试盘都以 `readonly=on` 的 CD-ROM 挂载；基础盘只作为覆盖盘的 backing。
- 这些是实验边界，不是宿主安全边界。原厂安装、服务/驱动注册、防火墙修改和卸载都必须在一次性来宾中执行；不要在日用机运行来宾脚本，也不要把原厂安装包直接装到宿主。
- 基础盘和覆盖盘可能含本地账号、自动登录和原厂组件残留。不要把它们当可公开分发的镜像；删除 qcow2 也不等于安全擦除。

## 禁止上传与清理

仓库策略明确禁止上传实验室敏感材料：

- [SECURITY.md](../SECURITY.md) 要求不上传原厂安装包、解包目录、运行时或驱动二进制、完整日志包、系统转储、测试磁盘或系统镜像；不附账号、二维码、密码/令牌/Cookie、序列号、设备名、个人路径、IP/MAC/SSID、剪贴板或文件内容；不附未遮挡的截图或录屏。
- [CONTRIBUTING.md](../CONTRIBUTING.md) 说明 Issue/PR 公开，反馈需遮挡账号、二维码、设备名、序列号、网络地址、个人路径和剪贴板内容，不要上传完整日志包或原厂安装包。
- [engineering.md](engineering.md) 的证据规则同样要求不得上传原包、运行时、私人日志、账号或测试磁盘。

`lab.py` 和来宾脚本没有上传步骤：默认无网卡；`update` 场景用本地 `Offline.dll` 替换 HTTP 处理器，只读本地 `release.json` 和测试光盘；`OfflineUpdateClient` 拒绝非 `HF-LAB` 机器。这只能说明脚本没有设计上传路径，不能替代下面的操作纪律。

清理顺序：

1. 先让当前运行结束。需要中止时，在运行目录创建 `stop`，等 `lab.py` 退出并确认 QEMU 进程结束；不要直接删正在使用的 qcow2。
2. 保留需要复核的证据：`serial.log`、`events.log`、`qemu.log`、`screen.png`、`failure.png`、`acceptance-receipt.json`。这些文件仍可能含路径、机器名或原厂输出，分享前先脱敏。
3. 失败盘连同其依赖的各层 backing、变量、日志、测试 ISO 和截图留待排查。成功运行传 `--discard` 只自动删 `test.iso` 和 `disk.qcow2`。
4. 如果 `test.iso` 或来宾目录包含原厂安装包、运行时或驱动，按敏感材料处理，不要留在共享临时目录，也不要提交。
5. 保留可复用基础盘和失败现场依赖的中间盘。
6. 保留中止目录的 `stop` 标记，复验使用新目录。
7. `.local/` 已被 `.gitignore` 忽略（`/.local/`）。不要强制添加、提交或推送任何 ISO、qcow2、`test.iso`、日志、截图、原厂包或 receipt；`git status` 应保持这些内容未跟踪。

`acceptance-receipt.json` 记录状态、完成时间、场景和版本、提交、CI run 与 attempt、阶段、标签、OS、构建号、来宾名、串口末行、运行时、基线摘要以及 MSI/ZIP 的名称、大小和 SHA-256。只在本地复核原始单例。

## Windows 10/11 前提

| 项目 | Windows 10 | Windows 11 |
|---|---|---|
| 脚本常量 | `os=10`，guest build 必须是 `19044` | `os=11`，guest build 必须是 `26100` |
| 所需基础盘键 | `10`、`10-oem` | `11`、`11-oem`、`11-device` |
| 媒体 | 当前目录的 `win10.iso`；安装镜像索引 1 | 当前目录的 `win11.iso`；安装镜像索引 1 |
| WHPX CPU | `host,cet-ss=off` | `host` |
| TCG CPU | `max` | `max` |
| UI 自动化 | 19044 的安装向导用固定坐标点击“下一步/上一步/本地模式”；`Click-Setup` 在窗口小于 900×580 时直接报错 | 26100 使用 UI Automation 查找控件 |
| 固件/安全启动 | 使用 `edk2-x86_64-code.fd` 和非安全 pflash；没有 TPM、没有 Secure Boot 配置 | 同上；`share/` 里虽有 `edk2-x86_64-secure-code.fd`，但启动命令未使用 |
| 自动登录 | `LabUser` 管理员，`AutoLogon` 的 `LogonCount` 为 8 | 同上 |
| 语言/时区 | `en-US`，`UTC` | `en-US`，`UTC` |
| 资源 | 6144 MB 内存，4 vCPU，q35，IDE 磁盘，std VGA | 同上 |

补充前提：

- 媒体必须能安装出对应 build，并且镜像索引 1 是你要测试的 edition；`prepare` 只会在安装后检查 build，不会在安装前检查 edition 或许可。
- Windows 11 的启动命令没有 TPM，也没有启用 Secure Boot。消费版 Windows 11 在该配置下缺少安装记录。复用前在一次性覆盖层核对实际 edition、build 及许可。每个角色各自核实临时评估的使用范围和时段。
- 原厂运行时由 `compatibility/runtimes.json` 和 `--tier` 选择。原包只存放在私有实验室中。
- 没有快照命令；复用机制是“基础盘 + qcow2 覆盖盘”。每次运行都是新的覆盖盘，不要直接在基础盘上做会改变状态的实验。
- 超时是整次启动的 2400 秒默认值，不是每个阶段的超时；UI 等待另有多个内部上限（默认 45 秒、窗口 90 秒、诊断 120 秒等）。

## 已知限制

- 没有全局互斥锁；单例只靠 `--name` 新目录和 `mkdir()`。不要把同名目录当成可重入的运行槽。
- `base11` 没有 `ready`，带 `stop`，不是可用基础盘。`base10`/`base11iot` 的 `ready` 只证明构建号，不证明验收或授权。
- `lab.py` 只读取 `win10.iso` 和 `win11.iso`。维护者负责媒体来源及授权，来宾启动后的运行状态检查只用于阻断无有效条件的验收。
- `-display none`、`-monitor none` 意味着没有可见控制台，不能手工点安装界面；只能看 `screen.png`、`failure.png`、`serial.log`、`events.log`、`qemu.log`，或重新运行。
- 19044 部署向导从同 PID、同根窗口的 InputSiteWindowClass 读取控件，草稿步号和下一步按钮可用性均须符合。固定布局点击仍核对前台与点击点所属根窗口。拒绝系统 Networks 发现提示，防火墙弹窗只对路径匹配的互联宿主点 Cancel。控件、焦点或遮挡错误会中止。共存要求从授权后至配置提交始终为同一原版宿主，接管记录宿主启动、管道首次可见时间或提前退出码，并检查 `--owner-pid` 与当前桌面客户端一致，二者均须回读模块选择并核对服务、驱动和用户资料。
- `AutoLogon` 只有 8 次登录额度；长期反复启动同一个基础盘后可能不再自动登录，表现为串口无输出或超时。此时应重建基础盘，而不是把超时当成通过。
- `prepare` 在启动后 2–12 秒内反复发送空格键，以通过安装介质的“按任意键从 CD 启动”；这是现有实现，慢机器/快机器上的边界未单独验证。
- 超时是整次启动的 2400 秒；没有分阶段超时。被 `stop` 或超时杀掉的 QEMU 不会产生 guest shutdown 事件，因此没有完整 receipt。
- `acceptance-receipt.json` 的 `status` 在脚本检查通过后写为 `passed`；它是本次 guest 流程的证据，不是发布批准、硬件验收或安全审计结论。
- `HF_SOURCE_COMMIT` 未设置且仓库没有 git 时，receipt 的 `sourceCommit` 生成会失败。
- 基础盘/覆盖盘含本地账号和原厂组件残留；删除 qcow2 不是安全擦除。`--discard` 仍保留日志、截图和 receipt。
- 实验室使用虚拟 SMBIOS、虚拟主板和虚拟设备，不能替代真机、真实驱动、真实屏幕或真实互联验收；真机状态见 [hardware-acceptance.md](hardware-acceptance.md)。

## 卸载失败定位

`managed`、`account`、`device` 先确认缓存缺包，静默卸载应返回 1603，保留本体、快捷方式、用户文件和托管目录。补回原包后必须返回 0 或 3010。3010 路径写入检查点并重启，再核对自有服务、驱动、组件登记、OSD、用户文件及自备安装包。

在原失败盘上再建覆盖层，只在来宾内对照 `C:\HyperFluentLab\Candidate-x-missing-source.log` 和 `Candidate-x.log`。记录 `UILevel`、最后执行的 action、返回码与服务状态。`CompleteUninstall` 在 `InstallValidate` 之前执行，静默错误可能汇总成 1603。缺少子进程错误时继续采集阶段证据。只有固件输出时先检查基础盘身份、登录任务和串口契约。中止不生成通过收据。
