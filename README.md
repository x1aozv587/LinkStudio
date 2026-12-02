# LinkStudio

面向嵌入式 / IoT 工程师与软件测试团队的现代桌面调试工作台，基于 **.NET 8 + WPF BlazorWebView + Blazor** 构建，支持多通道设备接入、数据驱动 `.lp` 协议解析、自定义 `.lw` 可视化画板与一键绿色打包。

> **文档导航**：[使用指南（User Guide）](docs/USER_GUIDE.md) · [架构设计](docs/DESIGN.md) · [Git 提交规范](Git提交规范.md)

---

## 核心特性

### 1. 多通道设备接入（统一三 Worker 队列架构）
所有通信通道均采用 `CommandWorker` + `ReadLoop` + 有界 `PublishWorker` 架构，彻底隔离慢订阅者背压，高吞吐收发不卡 UI：
- **串口 / USB-CDC**：支持自然编号排序与重复端口去重、默认拉高 `DTR/RTS` 建立 USB-CDC 链接、物理拔线底层主动探活自动释放僵尸句柄。
- **USB HID**：基于 `HidSharp` 跨平台驱动，自动过滤系统鼠键、记忆上次设备与 `VID:PID`、支持热插拔自动重连与恢复提示 Toast。
- **虚拟 MCU**：内置基础心跳、模拟 IMU JSON、模拟 GNSS NMEA 三种仿真模式，无硬件也能完整演练协议与画板。
- **日志回放**：支持历史 `.log` / `.jsonl` 日志文件倍速回放、暂停、拖拽定位与循环回放，无缝复用真实设备的解析管线。

### 2. 数据驱动 `.lp` 协议引擎（免编译扩展）
彻底去除隐式硬编码协议，所有协议以标准 JSON 格式的 **`.lp` 文件**管理，支持单条/整套导入导出，以及可视化表单与 **JSON 源码**双向编辑：
- **文本分隔**：支持行前缀裁剪、每段独立收尾分隔符、HEX 载荷二次字节拆包与 CRC 校验列（支持 9 种常用算法与字节区间高亮）。
- **正则提取**：支持命名分组 `(?<field>...)` 实时提取。
- **二进制结构体帧**：支持自定义帧头（含无帧头 `cmd` 白名单滑窗同步）、自定义校验字节区间、**位域长度与 `BitField`（1~32 bit）解析**、帧头字段提取、枚举映射，以及**双层嵌套流式跨包重组**（`ForwardToRuleId`）。
- **JSON / NMEA**：内置于 `Presets/Protocols/` 目录（`json.lp`、`nmea.lp`、`lora-at.lp`、`binary-pack.lp`、`evsdk-pack.lp`），运行时动态加载，修改或新增 `.lp` 文件无需重新编译代码。
- **内置 HEX 验算工具**：独立校验验算页签，支持 9 种 CRC/Sum/Xor 算法与期望值一键比对。

### 3. 可分享的 `.lw` 自定义可视化画板
- **7 种调试组件自由拼装**：实时波形图（支持缩放与 10 万点 CSV 导出）、数据指标组、自定义日志表（支持表头字段联想与一键填入协议字段、条件着色、多选交集筛选、全屏与 CSV 导出）、快捷指令组（Text/HEX 收发闭环）、实时字段表、GNSS 天空图、卫星载噪比。
- **灵活数据来源**：每个画板既可「跟随终端」，也可绑定「独立串口 / 独立 HID」，多设备并行监控互不干扰。
- **所见即所得布局编辑**：固定顶栏 + 专属布局编辑条 + 轻量毛玻璃卡片拖拽排序，一键导出 `.lw` 文件即可将整套「布局 + 表头 + 协议」分享给团队成员直接导入使用。

### 4. 桌面端交互打磨
- 8 套内置护眼与深色主题，主窗口、自定义标题栏、独立筛选窗口与独立预设发送窗口实时联动。
- 支持八方向窗口拖拽缩放、窗口置顶（Pin）、位置/尺寸记忆与上次终端模式页面记忆。
- 终端支持 `↑ / ↓` Shell 风格发送历史与草稿保留、自动滚屏状态胶囊与全站主题化 Tooltip。

---

## 项目结构

```text
LinkStudio.sln
├── Directory.Build.props              # 全解决方案统一四段式版本号
├── scripts/
│   └── publish-win.ps1                # Windows x64 自包含绿色包一键发布脚本
├── src/
│   ├── LinkStudio.Core/               # 跨平台核心层（RawDataBus、设备驱动、协议引擎、工作空间存储）
│   │   ├── Bus/                       # RawDataBus 发布订阅总线
│   │   ├── Devices/                   # Serial / Hid / Virtual / Replay（统一三 Worker 架构）
│   │   ├── Presets/Protocols/         # 内置 .lp 协议预设文件（随构建复制到输出目录）
│   │   ├── Protocols/                 # LineFramer、BinaryFramer、Text/Regex/Binary/JSON/NMEA 引擎
│   │   └── Workspaces/                # .lw 工作空间模型与原子持久化（兼容旧 .linkworkspace）
│   ├── LinkStudio.UI/                 # Blazor 共享界面组件库与主题样式
│   ├── LinkStudio.Desktop.Win/        # Windows WPF + BlazorWebView 桌面宿主（输出 LinkStudio.exe）
│   └── LinkStudio.Server/             # Blazor Server 跨平台 Web 宿主
└── tests/
    └── LinkStudio.Core.Tests/         # xUnit 单元测试（61 项核心用例）
```

---

## 快速开始

### 环境要求
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Windows 10 / 11（运行 `LinkStudio.Desktop.Win` 需本机已安装 Microsoft Edge WebView2 Runtime）

### 编译与测试

```powershell
# 编译整个解决方案
dotnet build LinkStudio.sln

# 运行核心单元测试
dotnet test tests/LinkStudio.Core.Tests/LinkStudio.Core.Tests.csproj
```

在 Visual Studio 2022 中打开 `LinkStudio.sln`，将 `LinkStudio.Desktop.Win` 设为启动项目后按 `F5` 即可运行调试。

### 打包 Windows 绿色免安装包

```powershell
powershell -ExecutionPolicy Bypass -File scripts/publish-win.ps1
```

脚本会自动读取 `Directory.Build.props` 中的版本号，在 `publish/` 目录下生成自包含 `win-x64` 目录与 `LinkStudio-v<版本>-win-x64.zip` 压缩包（内含 `.NET 8` 运行时与 `Presets/Protocols/*.lp`，解压双击 `LinkStudio.exe` 即可运行）。

---

## 协议与画板扩展

- **协议文件（`.lp`）**：纯 UTF-8 JSON 格式，可在画板右上角「协议规则 → 导入 `.lp` / 导出」或「JSON 源码」页签直接编辑。程序运行目录 `Presets/Protocols/` 下的 `.lp` 文件可直接修改或扩充。
- **画板文件（`.lw`）**：包含画板组件布局、表头字段绑定、着色规则与所属 `.lp` 协议规则，导入到其他电脑后只需重新选择本机串口或 HID 设备即可立刻工作。

---

## 后续规划
- macOS 桌面端打包与权限适配
- 自定义画板组件独立弹出副屏窗口
- 自定义日志表搜索体验增强（关键词高亮、上下跳转与多规则定位）
- TCP / UDP / MQTT 等网络通道扩展
