# Windows 隔离实验室

`tests/windows` 使用 QEMU/WHPX 在隔离 Windows 中执行[工程验收](engineering.md)的 R01、R04、R07–R09。每次运行建立独立覆盖盘，保留串口和关机证据。测试人员先取得实验室独占使用权，核对 Windows 媒体许可、原厂条款和可用空间。

> **安全边界**：来宾脚本会安装/卸载 MSI、安装原厂组件、写服务/驱动/注册表、改防火墙并重启。只能在专用、可丢弃的来宾中运行；不能在日用机或需要保留状态的宿主上运行 `Boot.ps1`、`Init.ps1`、`Guest.ps1`、`Runtime.ps1`、`Update.ps1`。原包确认也必须在专用临时来宾中完成，不能在日用机上直接跑来宾脚本。

## 适用范围

- 实验室由 `tests/windows/lab.py` 驱动，QEMU 负责虚拟机，WHPX 提供硬件加速。
- 脚本生成的 `ready`、`serial.log`、`acceptance-receipt.json` 是实验室证据；`ready` 只表示 `prepare` 写入了构建号，receipt 只表示该次 guest 流程返回了预期串口收据，不等于发布验收、许可确认或真机通过。
- 真机和硬件适配另见 [hardware-acceptance.md](hardware-acceptance.md)；隔离系统的验收状态见 [engineering.md](engineering.md)。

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
    .\py\Scripts\python.exe $runner run 11 --name clean11-check --base base11iot --packages candidate-ci --version 0.6.4 --scenario clean --discard
    if ($LASTEXITCODE) { throw '来宾验收失败，保留运行目录' }
} finally { Pop-Location }
```

- 仅首次建盘或更换介质时，在上例中改用 `prepare 10 --name base10-new --accept-evaluation-terms` 或 `prepare 11 --name base11-new --accept-evaluation-terms`。设备服务专用盘使用 `prepare 11 --scenario device --name device-base11 --accept-evaluation-terms`，之后仅供 `run 11 --scenario device --base device-base11` 使用。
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
  base10/                       ready=19044 的基础盘
  base11iot/                    ready=26100 的基础盘
  base11/                       不完整：无 ready，有 stop 标记
  candidate-*/                  候选 MSI/ZIP 和解包目录
  <run-name>/                   每次 run 的覆盖盘、test.iso、日志、截图、receipt
```

本次核对到的关键状态：

| 路径 | 事实 | 判断 |
|---|---|---|
| `base10/ready` | 内容为 `19044`；`disk.qcow2` 为 8,719,368,192 字节（约 8.7 GB） | 可被 `run 10` 使用；不代表应用验收通过。 |
| `base11iot/ready` | 内容为 `26100`；`disk.qcow2` 为 10,171,187,200 字节（约 10.2 GB） | 可被 `run 11` 使用；目录名里的 `iot` 不是许可或 edition 证明。 |
| `base11/` | 没有 `ready`；`disk.qcow2` 仅 393216 字节；存在 `stop` 文件 | 不是完整基础盘，不能直接作为 `--base`。 |
| `candidate-*/` | 本次核对为 0.6.4；MSI 约 94 MB，ZIP 约 115 MB；部分目录含 `layout/` 或解包目录 | 构建产物，不是原厂安装源；按实际版本重新生成。 |
| `*.interrupted` | 例如 `managed10-05/qemu.log.interrupted` | 中断运行的本地证据，不是可复用状态。 |

`prepare` 会：

1. 检查 `--accept-evaluation-terms`。
2. 从当前目录读取 `win10.iso` 或 `win11.iso`。
3. 生成 `setup.iso`（卷标 `HFSETUP`），写入从模板生成的 `Autounattend.xml`、`Init.ps1`、`Boot.ps1`。
4. 用 `qemu-img create -f qcow2 ... 80G` 新建 `disk.qcow2`，并复制根目录的 `vars.fd`。
5. 首次启动从安装媒体引导；`Unattend.xml` 创建 EFI/MSR/主分区，安装镜像索引 1，建立 `LabUser` 管理员和自动登录。
6. 首次登录执行 `Init.ps1`，注册登录时运行的 `HyperFluentLab` 计划任务，输出 `HF BASE READY <build>` 后关机。
7. 核对构建号及串口中的制备标识，设备服务专用盘必须有独立的 `HF BASE READY 26100 device` 行。来宾正常关机后才写 `ready`，最后清理 `setup.iso`。

`run` 会：

1. 同时校验 `base/ready` 的构建号和基础盘 `serial.log` 中对应的制备标识。可用 `check 11 --scenario device --base device-base11` 单独预检，错盘在制盘和启动前阻断。只有旧探针结果、手工复制了 `ready` 的盘不满足此条件。进入来宾后先核对 Windows 许可或剩余宽限期，再执行安装。
2. 用 `qemu-img create -f qcow2 -F qcow2 -b <base>/disk.qcow2 ...` 创建覆盖盘，并复制基础盘的 `vars.fd`。
3. 生成 `test.iso`（卷标 `HFTEST`），放入 `Guest.ps1`、`Ui.ps1`、`Runtime.ps1`、`Pickers.ps1`、`Version.txt`、`Scenario.txt` 和候选 MSI/ZIP；按场景追加 `Previous.msi`、`Offline.dll`、`Update.ps1`、`Xiaomi.exe`、`Runtime.txt`、`VcRedist.exe`、`WebView.zip`。
4. 以只读 CD-ROM 挂载 `test.iso`，启动来宾并收集 COM1 串口日志；通过时要求最后出现 `HF PASS <scenario> <version> <build>`，并且 QEMU 事件中有 `guest-shutdown`。
5. 生成 `acceptance-receipt.json`；`--discard` 时删除 `test.iso` 和覆盖盘 `disk.qcow2`，保留日志、截图、`vars.fd` 和 receipt。

### 复用已有基础盘

- Windows 10 用 `--base base10`；Windows 11 用 `--base base11iot`。不需要再次提供 ISO。
- 不要用 `base11`；它没有 `ready`，且带有 `stop` 标记，只能视为未完成或中断的目录。
- 基础盘通过 qcow2 backing 方式被复用；`run` 写的是新的覆盖盘。脚本没有文件锁，也没有只读挂载保护，基础盘的保护依赖操作者不直接启动它、不把其他 VM 指向它。
- 基础盘包含无人值守创建的 `LabUser` 和自动登录配置，可能保留本地账号密码材料，应按含凭据的敏感文件管理；不要复制到共享目录或上传。
- 需要重建时，用新的 `--name` 生成新基础盘，不要覆盖现有基础盘；脚本会拒绝已存在的目标目录。

### 复用本地正版/评估媒体

- `lab.py` 没有下载步骤，也没有签名、edition 或授权校验；它只按文件名找 `win10.iso` / `win11.iso`。只使用你已有权使用的正版或评估媒体。
- `--accept-evaluation-terms` 只是操作者的确认门槛；`Unattend.xml` 中的 `AcceptEula` 是无人值守安装配置，不等于脚本替你取得许可。不要用它规避授权。
- `win11-enterprise.iso` 虽然存在，但脚本不会读取。若要使用，需由操作者自行准备为实验根目录下的 `win11.iso` 副本，并先在一次性来宾中确认 edition、build 和许可；仓库没有记录该文件的实际来源或可用性。
- 复用媒体是否成功，以 `prepare` 是否收到 `HF BASE READY 19044` / `26100` 为准；这只证明构建号匹配，不证明许可或应用功能。
- 现有基础盘能直接复用；只有在基础盘损坏、`ready` 不匹配或需要换媒体时才重新安装。磁盘观察值：两个基础盘分别约 8.7 GB / 10.2 GB，三个 ISO 合计约 15 GB，带原包的 `test.iso` 约 1 GB。预留足够空间，不要依赖稀疏文件的表观大小。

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
| `coexist` | 另需 `--webview`，ZIP 根目录含 Microsoft 签名的 `msedgewebview2.exe`。原版客户端在来宾中确认隐私政策并启动互联宿主 |
| 可选 | `--redist`（VC++ 运行库安装包）、`--tier primary|compatible`、`--timeout`、`--accel`、`--cpu` |

`--scenario` 可选 `lifecycle`（默认）、`clean`、`interrupt`、`pickers`、`managed`、`account`、`device`、`takeover`、`coexist`、`update`。`device` 验证独立自启、OSD 单实例、初始无账号及后补账号。`account` 专测外部登记冲突、错误阶段、脱敏和恢复。

在缺少系统 VC++ 的干净盘上传 `--redist`。`managed`、`device`、`account` 此时先验证缺依赖会中止且无半部署，再安装运行库。`lifecycle` 和 `update` 在首次启动前安装所提供的运行库。

## 来宾保护

来宾脚本不是安全沙箱，而是“只允许在标记过的实验来宾里执行”的守卫：

- `lab.py` 向 `Init.ps1`、`Boot.ps1`、`Guest.ps1` 写入与 SMBIOS 一致的固定值。每张盘只接受一个精确标识，普通盘为 `HyperFluentDisposable`，设备服务盘为 `HyperFluent/Disposable`。三处都要求计算机名 `HF-LAB`，`Guest.ps1` 另核对管理员权限。`Boot.ps1` 打开 COM1 后通过 `-Serial` 传给来宾脚本，探针复用该对象。
- `OfflineUpdateClient.cs` 也检查 `Environment.MachineName == "HF-LAB"`；它只从 `C:\HyperFluentLab\release.json` 和 `HFTEST` 光盘读取更新资产，不访问网络。
- `run` 的 `takeover`、`coexist`、`device` 使用合成主板 `Xiaomi / TM2420` 和 `user,model=e1000,restrict=on` 受限网络。其他情况为 `QEMU / HF-Board` 和 `-nic none`。合成主板仅用于机型分支，受限网卡仍按联网边界管理。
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

`acceptance-receipt.json` 包含 schema、status、scenario、version、sourceCommit、sourceRunId、请求的 OS 与 guest build、guest 名称、guest 串口最后一行，以及 MSI/ZIP 的名称、大小和 SHA-256。它不含原厂包内容，但仍应留在本地；对外分享前先确认提交号、目录名和 guest 输出是否适合公开。

## Windows 10/11 前提

| 项目 | Windows 10 | Windows 11 |
|---|---|---|
| 脚本常量 | `os=10`，guest build 必须是 `19044` | `os=11`，guest build 必须是 `26100` |
| 可复用基础盘 | `base10`（`ready=19044`） | `base11iot`（`ready=26100`）；`base11` 不完整 |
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
- Windows 11 的启动命令没有 TPM，也没有启用 Secure Boot。消费版 Windows 11 媒体在缺少 TPM/Secure Boot 时的安装行为未在仓库中验证；现有带 `ready=26100` 的基础盘是 `base11iot`，其媒体来源和 edition 未记录。复用前先在一次性来宾中确认 edition/build/许可，不要假定任意 Win11 ISO 都能通过。
- 原厂运行时由 `compatibility/runtimes.json` 和 `--tier` 选择。原包只存放在私有实验室中。
- 没有快照命令；复用机制是“基础盘 + qcow2 覆盖盘”。每次运行都是新的覆盖盘，不要直接在基础盘上做会改变状态的实验。
- 超时是整次启动的 2400 秒默认值，不是每个阶段的超时；UI 等待另有多个内部上限（默认 45 秒、窗口 90 秒、诊断 120 秒等）。

## 已知限制

- 没有全局互斥锁；单例只靠 `--name` 新目录和 `mkdir()`。不要把同名目录当成可重入的运行槽。
- `base11` 没有 `ready`，带 `stop`，不是可用基础盘。`base10`/`base11iot` 的 `ready` 只证明构建号，不证明验收或授权。
- `lab.py` 只读取 `win10.iso`/`win11.iso` 两个文件名；`win11-enterprise.iso` 不会被自动使用。脚本没有下载、签名、edition 或许可校验。
- 没有 TPM/Secure Boot；Win11 消费版媒体的可用性未验证。26100 基础盘的来源 edition 未记录。
- `-display none`、`-monitor none` 意味着没有可见控制台，不能手工点安装界面；只能看 `screen.png`、`failure.png`、`serial.log`、`events.log`、`qemu.log`，或重新运行。
- 19044 的首次配置使用固定布局点击。接管和共存时尝试拒绝系统 `Networks` 发现提示，每次点击都先核对前台窗口和目标点所属根窗口。找不到控件、焦点错误或遮挡会中止；保留截图确认具体阶段。共存要求从授权后至配置提交始终为同一原版宿主，接管检查 `--owner-pid` 与当前桌面客户端一致，二者均须回读模块选择并核对服务、驱动和用户资料。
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
