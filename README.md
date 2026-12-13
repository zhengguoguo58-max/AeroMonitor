# AeroMonitor

面向 Windows 10 / 11 的极致轻量化 **液态玻璃桌面常驻监控看板** 与 **可选本地 AI 诊断助手**（C# / WPF / .NET 8）。

## 核心特性

- **桌面层常驻 · 零闪烁双窗口架构**
  - 独立玻璃胶囊窗口（`PillWindow`）与展开看板窗口（`MainWindow`）物理分离，展开与收回 **0 闪烁、0 跳动**。
  - 严格锁定桌面底层（`HWND_BOTTOM` + `WS_EX_NOACTIVATE`），绝不覆盖全屏/无边框游戏或其他应用，不抢焦点。
  - 单击胶囊丝滑展开/收起，按住胶囊可自由拖至屏幕 **顶 / 底 / 左 / 右** 四边吸附，移至侧边自动切换为竖向玻璃胶囊，看板自动反向展开，边缘可自由拖动缩放并持久化记忆。
- **全面只读实时遥测**
  - 实时采集 **CPU、物理内存、NVIDIA GPU（零依赖 NVML：利用率 / 显存 / 温度 / 功耗 / 频率）、系统盘容量、物理磁盘读写（Windows 原生 PDH）、网速** 与 **软件资源排行 Top 10**。
  - 2 分钟交互式实时走势图（等宽数字防抖动、悬停十字准星与读数胶囊、实时尾点光晕、警戒阈值线、暂停/继续）与 24 小时本地历史趋势（自动保留期压缩）。
- **可选本地 AI 诊断助手**
  - 首次启动应用内引导，关闭 AI 时全程零推理请求。
  - 优先复用本机 Ollama（`11434`），无本机环境时支持通过内置隔离 Ollama（`11435`，`Vulkan` 通用 GPU + CPU）一键导入 GGUF 或 HTTPS 断点续传下载并自动注册，注册完成后自动清理中转文件避免双倍占空间。
  - 流式逐字输出、后台静默预热、5 分钟热驻留（关闭/退出自动释放显存）、顶部实时显示「本地模型资源感知条」。
- **游戏零卡顿 · 自动免打扰引擎（v1.1.0）**
  - 纯只读 Win32 Shell / 窗口几何检测全屏与无边框游戏，**绝不调用 `OpenProcess`**，对网游内核反作弊（ACE / Vanguard / EAC / BattlEye 等）零冲突。
  - 单屏全屏游戏遮挡时自动进入「游戏免打扰」：暂停 NVML / PDH / 网卡 / 进程 / 写盘与 UI 重绘，自动释放空闲 AI 模型显存，并启用 Windows 11 效能模式（EcoQoS）；多屏游戏在副屏可见时自动切换低开销模式。
  - 常驻胶囊采用软件渲染（`SoftwareOnly`）+ 脏检查防无效重绘，彻底消除 D3D9 GPU 上下文切换与 1Hz NVML 功耗轮询掉帧；支持托盘一键开关「游戏自动免打扰」。
- **跨机全环境适配**
  - `PerMonitorV2` 高 DPI 适配 + 分辨率/多屏变化、睡眠唤醒、锁屏/解锁自动校准；
  - 免管理员权限开机自启动（`HKCU\...\Run`）、可选「截屏 / 录屏时隐藏」（`WDA_EXCLUDEFROMCAPTURE`）、只读安装目录自动回退 `%LocalAppData%\AeroMonitor\data`。

## 构建与打包

```powershell
# 开发构建
dotnet build AeroMonitor.csproj -c Release

# 发布高压缩单文件自包含可执行程序（win-x64）
dotnet publish AeroMonitor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
```

## 开源许可

MIT License
