<div align="center">
  <img src="desktop/Assets/HyperFluent.svg" width="84" alt="">
  <h1>HyperFluent</h1>
  <p><strong>在 Windows 上，接着用你的小米手机和平板。</strong></p>
  <p>手机上复制，电脑上粘贴。右键把文件发给平板，或让它成为第二块屏幕。</p>
  <p>
    <a href="https://github.com/xiaobaiwud12/HyperFluent/releases/latest"><img alt="下载最新版" src="https://img.shields.io/github/v/release/xiaobaiwud12/HyperFluent?label=Download&amp;color=0078D4&amp;style=flat-square"></a>
    <img alt="Windows 10 / 11 · x64" src="https://img.shields.io/badge/Windows_10_%2F_11-x64-0078D4?style=flat-square">
    <a href="LICENSE"><img alt="GPL-3.0-or-later" src="https://img.shields.io/badge/license-GPL--3.0--or--later-6559BD?style=flat-square"></a>
  </p>
  <p>
    <a href="https://github.com/xiaobaiwud12/HyperFluent/releases/latest"><strong>下载 MSI 或 ZIP</strong></a>　·　
    <a href="#快速开始">快速开始</a>　·　
    <a href="docs/guide.md">使用手册</a>　·　
    <a href="docs/compatibility.md">兼容性</a>　·　
    <a href="docs/hardware-plugins.md">机型插件</a>　·　
    <a href="https://github.com/xiaobaiwud12/HyperFluent/issues/new/choose">提交反馈</a>　·　
    <a href="CONTRIBUTING.md">参与贡献</a>
  </p>
</div>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/home-dark.png">
  <img src="docs/images/home-light.png" width="100%" alt="HyperFluent 首页：管理手机和平板，拖放文件到小米互传，查看剪贴板和传输任务">
</picture>
<p align="center"><sub>HyperFluent 0.6.2 · WinUI 3 界面截图，设备与内容使用示例数据 · <a href="docs/images/home-light.png">浅色</a> / <a href="docs/images/home-dark.png">深色</a></sub></p>

**HyperFluent 是小米电脑管家的非官方 Windows 前端。** 它把常用的互联操作放进资源管理器、系统托盘和快捷键里。你可以保留原版管家，也可以只部署互联所需的原厂组件，日常使用无需打开原版主窗口。

**不是小米笔记本也能试。** 在非小米 Windows 11 电脑上已实测双向复制文字和文件互传。连接和传输仍由小米原厂组件负责。性能档位、键盘背光等本机控制则按机型适配，可以从 GitHub 下载插件或导入自己构建的 DLL。

> **正在开发 0.6.4** · [更新日志](docs/releases/0.6.4.md) · [反馈处理与实测清单](docs/releases/0.6.4-checklist.md)
>
> 托盘里直接发起妙享桌面、连接手机热点，剪贴板和互传小窗也换成了更紧凑的布局。下方配图来自旧版，下载按钮始终指向最新稳定版。

## 留在当前窗口，接着做事

<table>
  <tr>
    <td width="48%" valign="top">
      <h3>在电脑上粘贴手机里的内容</h3>
      <p>在编辑器里按 <kbd>Alt</kbd> + <kbd>V</kbd>，按来源设备和内容预览找到刚复制的那一条，点一下就能粘贴到原来的输入位置。</p>
      <img src="docs/images/clipboard.png" width="100%" alt="跨设备剪贴板按来源显示手机和平板上的文字、链接与文件">
    </td>
    <td width="52%" valign="top">
      <h3>从资源管理器直接发送</h3>
      <p>在 Windows 11 里选中文件或文件夹，右键选择「使用小米互传发送」，再点接收设备。刚截好的图也可以直接粘贴到首页发送。</p>
      <img src="docs/images/send.png" width="100%" alt="小米互传发送窗口展示待发送的 PDF 和照片，可选择手机或平板接收">
    </td>
  </tr>
</table>

## 从托盘管理设备

<table>
  <tr>
    <td width="38%"><img src="docs/images/control.png" width="100%" alt="深色控制中心：性能档位、我的设备和可编辑的快捷功能"></td>
    <td valign="middle">
      <h3>让平板成为第二块屏幕</h3>
      <p>单击托盘图标打开控制中心，点平板卡片就能查看可用操作。扩展屏幕放参考资料，镜像屏幕展示同一份内容，或直接与平板共享键鼠。</p>
      <h3>把常用操作放在手边</h3>
      <p>点「编辑」调整快捷功能，右键进入对应设置。0.6.4 在托盘点击处展开面板；只有一个可用目标时，点妙享桌面或热点共享就能直接操作。高亮表示有进行中的会话或传输，剪贴板只是入口。</p>
      <h3>按机型显示硬件控制</h3>
      <p>支持的小米笔记本通过原厂设备服务切换性能档位。其他电脑可导入机型插件。随附的 ThinkBook 插件已有 14 G6+ AHP（21LF）实测，<a href="docs/hardware-plugins.md">更多型号与验证范围</a>按机型列出。</p>
    </td>
  </tr>
</table>

## 快速开始

**[下载稳定版](https://github.com/xiaobaiwud12/HyperFluent/releases/latest)** · 日常使用选 **MSI**；免安装选 **ZIP**，完整解压后运行 `HyperFluent.Desktop.exe`。两个版本均包含前端运行环境。

最低目标为 Windows 10 2004（19041）x64。0.6.4 的隔离测试记录来自 Windows 10 19044 和 Windows 11 26100，**不代表所有版本和部署模式都已验证**。[查看各版本实测范围](docs/releases/0.6.4-checklist.md#windows-实测范围)

| 你的电脑 | 首次启动怎么选 |
| --- | --- |
| 没装小米电脑管家，想用手机或平板互联 | **独立部署**，由向导从小米官网下载或读取本地原包。 |
| 已装适配版本，希望从 HyperFluent 管理互联 | **接管互联**，复用原有安装。 |
| 想继续用原版的互联窗口和通知 | 展开 **继续由原版管家运行互联**。 |
| 只想用机型插件 | **仅本地功能**，无需配置小米互联。 |

**试试第一次跨设备粘贴。** 按向导登录小米账号，在首页「全部设备」确认手机已连接。在「工具 → 跨设备剪贴板」开启同步，用手机复制一段文字，再在电脑的记事本里按 <kbd>Alt</kbd> + <kbd>V</kbd>。

> [!IMPORTANT]
> 互联依赖小米原厂运行时，项目不附带小米安装包或驱动。默认推荐 **6.0.2.47**，**6.0.0.39** 仍可在高级选项中手动选择。投屏和键鼠共享取决于设备、权限及驱动。上图的剪贴板小窗适用于独立互联；由原版管家负责互联时使用原版窗口。

<details>
<summary><strong>常见问题</strong></summary>

**非小米电脑可以用吗？**

可以尝试独立部署。项目在非小米 Windows 11 电脑上实测过双向文本复制和文件互传。硬件控制按机型插件适配，不代表所有电脑都支持图中的性能档位。

**如何添加自己的机型插件？**

从 GitHub 下载包含 `plugin.json` 和 DLL 的插件 ZIP，在「性能与硬件」的「机型插件」区域导入。开发者可以参考 [插件开发文档](docs/hardware-plugins.md) 实现 `IHardwarePlugin`，把本地构建的 DLL 直接导入，或复制到用户插件目录后由 HyperFluent 扫描。插件可以单独启用或停用，状态在下次启动时生效。

**需要另外安装 MIPCPlus 吗？**

日常互传和剪贴板不需要。部分可选增强通过外部 MIPCPlus CLI 执行，首次配置不会自动应用补丁。详见 [MIPCPlus 集成说明](docs/mipcplus-adoption.md)。

**为什么手机的音频接力列表里有两台同名电脑？**

有线和 Wi-Fi 同时连接时可能出现重复设备，其中一项无法连接。可以先只保留能正常接力的那条网络连接。

**卸载会移除原版管家吗？**

接管与共存模式保留原厂安装。独立部署会清理托管组件并退出已核实的托管账号，可能影响本机同账号应用。请先结束传输并保留对应的原厂安装包，详见[卸载说明](docs/guide.md#卸载)。

</details>

## 反馈与贡献

- **遇到问题？** 先看[故障排查](docs/guide.md#启动与故障排查)和[已有反馈](https://github.com/xiaobaiwud12/HyperFluent/issues?q=is%3Aissue)。相同情况直接补充到原帖；新问题请[选择反馈表单](https://github.com/xiaobaiwud12/HyperFluent/issues/new/choose)。应用内「工具 → 意见反馈」发给小米，不会创建 GitHub Issue。
- **需要提供环境信息？** 在「设置 → 关于 → 预览诊断报告」核对后手动复制，不会自动上传。安全问题请[私密报告](SECURITY.md)。
- **有适配设备？** 欢迎按[真机验收矩阵](docs/hardware-acceptance.md)[分享硬件实测](https://github.com/xiaobaiwud12/HyperFluent/issues/new?template=02-hardware.yml)。成功和失败都值得记录，请注明机型代码和供电条件，不要附序列号。
- **想改代码？** 先看[贡献指南](CONTRIBUTING.md)，了解如何拆分 PR、验证改动和提交机型适配。

## 开发与致谢

界面使用 **WinUI 3**，**Rust** 核心负责组件校验、部署和服务管理。硬件适配通过 `IHardwarePlugin` 扩展，插件可以独立发布、导入和管理。

[构建与打包](docs/guide.md#环境与构建) · [硬件插件开发](docs/hardware-plugins.md) · [首次配置设计](docs/first-run.md) · [第三方声明](THIRD-PARTY.md)

感谢 [MIPCPlus](https://github.com/Higanoneko/MIPCPlus) 提供 MiDropExt 的实现，以及 [Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) 提供部分图标。HyperFluent 自有代码采用 [GPL-3.0-or-later](LICENSE)，小米相关商标与软件归各自权利人所有。
