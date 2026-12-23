# 依赖与分发边界

Copyright (C) 2026 HyperFluent contributors

HyperFluent 桌面应用、CLI 和核心自有代码采用 GNU GPL v3 或更新版本（GPL-3.0-or-later），不提供任何担保，详见 [LICENSE](LICENSE)。第三方组件沿用各自许可，发布目录的 `licenses` 保存依赖包附带的许可和声明。

- `Assets/Icons` 下的 account、apps、chat_more、file、folder（document_folder）、hardware、headphones、image、link、location_ripple、notepad、pin、rich、settings、success、text（text_bullet_list_square）、video、warning、wifi、home、laptop、phone、devices（phone_laptop）、tools（toolbox）、modules（puzzle_piece）、configure（options）、plan（clipboard_task）、clipboardSync（clipboard）、handoff（arrow_sync）、connection（share_android）、controlCenter（content_view）、tasks（apps_list_detail）、camera、taskManager（data_area） 图标来自 [Microsoft Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) 的 `@fluentui/svg-icons` 1.1.348，使用 24px Color 版本。Copyright (c) 2020 Microsoft Corporation，MIT 许可见图标目录内 `Fluent-LICENSE.txt`。其余 SVG 为本项目绘制，不包含原厂图标。

- 独立的 `MiDropExt` 改编自 Higanoneko 的 MIPCPlus 3.0.5，按 GNU GPL v3 提供。对应源码和构建说明在 `MiDropExt-source`，许可和原作者声明在 `MiDropExt`。修改了包身份、编译配置、图标来源和文件转发目标。桌面程序通过独立命令行接收文件列表。

- MIPCPlus CLI 集成由用户指定外部目录提供。HyperFluent 将当前托管运行时 DLL 路径传给 CLI，负责目标校验、结果展示和外部修改保护，不默认分发 MIPCPlus CLI。

- ThinkBook 插件的机型名称、ITS 注册表字段和服务命令参考 lhzlhz419 的 [ThinkBook Toolkit](https://github.com/lhzlhz419/ThinkBookToolkit/tree/30ed0a1ef64e3d57988f6dcb83d04c34ccb580b2/src/ThinkBookToolkit)（[MPL-2.0](https://github.com/lhzlhz419/ThinkBookToolkit/blob/30ed0a1ef64e3d57988f6dcb83d04c34ccb580b2/LICENSE)）。本项目按自己的插件契约独立实现，不包含上游源码文件、程序或驱动。
- 互联地区核对参考 Higanoneko 的 MIPCPlus 3.0.5 地区配置及还原记录格式。HyperFluent 仅在用户核对时读取，不改写这些记录。
- 互联登录自检参考 Higanoneko 的 MIPCPlus 3.0.5 对小米服务日志事件的识别方式。HyperFluent 在桌面端读取本机事件，由 Rust 核心执行用户确认的服务操作，不安装 MIPCPlus 后台任务。
- Apache Thrift 0.24.0，Copyright 2026 The Apache Software Foundation。采用 Apache License 2.0。完整条款见 `licenses/serde-1.0.229-LICENSE-APACHE.txt`。
- WinUI、Windows App SDK、WebView2、.NET、Windows Desktop Runtime 及其配套库来自 Microsoft 的 NuGet 包。发布目录中的 `.deps.json` 列出具体版本。
- Rust 依赖由 `Cargo.lock` 固定。发布脚本按 Windows x64 目标收集许可，包括 Unicode 数据的声明。内置 7z 解包使用 `sevenz-rust2` 0.20.2、`lzma-rust2` 0.16.5（Apache-2.0）及 `crc32fast` 1.5.6、`cfg-if` 1.0.5（MIT 或 Apache-2.0）。
- 小米电脑管家、互联组件、系统服务和驱动属于原厂软件。锁定键提示在运行时读取本机小米组件的 CapsLock、CapsUnlock、NumLock 和 NumUnlock 图像。本项目不随包提供这些文件。相关名称和商标归各自权利人所有。
