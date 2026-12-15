# Changelog

All notable changes to AeroDock are documented in this file.

AeroDock 的所有重要变更都会记录在此文件中。

## [1.2.8] - 2026-12-16

### Fixed & Improved / 修复与优化

- **彻底修复关闭或最小化外部窗口时 Dock 液态玻璃背景卡住旧窗口最后一帧的问题**：
  - 在 `DesktopBackdropCapture` 后台 STA 线程接入进程外轻量 `SetWinEventHook`（`WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS`），精准监听外部顶层窗口的关闭销毁、隐藏、最小化/还原与前台切换事件。
  - 收到事件后合并防抖并执行立即 + `120ms` + `320ms` 三段式尾帧补刷（`updateSharedMultiVisual` + `DCompCommit`），完整覆盖 Windows 窗口关闭/最小化淡出动画结束后的纯桌面最终帧。
- **彻底消除每次打开 AeroDock 瞬间上下白边闪现与裸图标闪屏**：
  - 将传统磨砂回退层与 `DockBody` 设为初始隐藏，阻止 `InitializeComponent` 阶段滑块初始化提前点亮旧磨砂白边（`DockGlassInnerLine`），待 `InitializeLiquidGlass()` 与用户材质设置全部就绪后再统一显现，首帧即为完整液态玻璃胶囊与全部图标。

## [1.2.7] - 2026-12-15

### Fixed & Improved / 修复与优化

- **彻底修复开机自启或锁屏解锁后液态玻璃背景残留锁屏界面、长时间不恢复的问题**：
  - `DesktopBackdropCapture` 重构为可自动重建的捕获循环，新增输入桌面（`Default` / Winlogon 锁屏）检测与帧代际作废机制：锁屏期间不再发布锁屏画面并立刻作废旧帧，解锁返回桌面后先无缝回退静态壁纸，待锁屏淡出后自动重建 DWM + WGC 管线。
  - 接入 `SystemEvents.SessionSwitch`（锁屏/解锁/登录）与 `SystemEvents.DisplaySettingsChanged`（分辨率/显示器拓扑/休眠唤醒变更），并监听 `GraphicsCaptureItem.Closed`，开机锁屏期间首次初始化失败也可在解锁后自动恢复实时折射。
  - 补齐开机早期 `explorer.exe` 未就绪时的底层桌面缩略图延迟补挂与启动初期停帧自愈逻辑。
- **多屏与资源稳定性修复**：
  - 修复双屏/多屏拖动 Dock 跨屏时底层桌面壁纸仍停留在旧显示器的问题，跨屏时同步重建目标屏桌面层。
  - 修复捕获管线重建时的 `dwmapi.dll` 模块句柄引用计数泄漏，以及程序退出时 WinRT 回调竞态 `ObjectDisposedException`。

## [1.2.6] - 2026-12-14

### Performance & Motion / 高刷性能与动效打磨

- **解锁显示器原生高刷上限（60–360Hz 自适应）**：
  - 启动时通过 Win32 `EnumDisplaySettings` 自动探测多屏最高刷新率并覆写 WPF `Timeline.DesiredFrameRateProperty`，彻底突破 WPF 默认 60 FPS 动画锁，高刷屏悬停与转场丝滑满帧，空闲时零额外占用。
- **Dock 图标悬停升级为 VSync 连续高斯波浪弹簧物理**：
  - 彻底替代离散 `MouseEnter/MouseLeave` + `DoubleAnimation`，基于 `CompositionTarget.Rendering` + 240Hz 子步进半隐式欧拉弹簧驱动连续高斯波浪放大（`1.24x` + `-3.5px` 微抬），支持系统精简动画模式。
  - 每帧实时比对指针位置，彻底根治快速划过时图标卡在放大状态的问题；静止后自动休眠零占用。
- **渲染缓存重构与背景脏行增量上传**：
  - 移除 `DockBody` 根节点反向拖垮性能的整块 `BitmapCache` 及每帧 `DockBody.Opacity` 离屏组透明渲染，下沉为单图标 `BitmapCache(RenderAtScale=1.5)`，悬停缩放零 `DropShadowEffect` 重算。
  - `DesktopBackdropCapture` 升级为精确脏行区域增量 `WritePixels` 上传 + 无锁版本快路径，局部刷新上传带宽大幅降低。
- **彻底解决刚启动前几秒划过卡顿**：
  - 移除 `MouseEnter` 阶段在 UI 线程同步触发的磁盘 / Shell / 开始菜单扫描（`GetDisplayName` / `GetIconTipFriendlyName`），改为纯内存判空 + 后台悬停让路预热；同时完整保留长时间闲置后点击九点阵秒开的后台预热机制。
- **应用展板弹出/收起动效提速**：
  - 弹出缩短至 `300ms`（`QuinticEase EaseOut`）、收起缩短至 `220ms`（`EaseIn`），转场期间为 `BoardContentLayer` 启用临时 GPU `BitmapCache`，彻底告别拖沓感，动画完成即释放以保持文字锐利。

## [1.2.5] - 2026-12-14

### Fixed & Improved / 修复与优化

- **全环境启动适配**：修复只读目录（如 `Program Files`）图标缓存写入限制，补齐 `PerMonitorV2` 高 DPI 清单与全局崩溃保护。

## [1.2.4] - 2026-12-13

### Fixed & Improved / 修复与优化

- **修复 Steam 等 `.url` 游戏/网页快捷方式图标显示为通用图标的问题**：
  - 在 `IconExtractor` 与 `ShellIconProvider` 中新增对 `.url` 文件 `IconFile=` 字段的优先解析，直接加载 Steam 游戏等自定义 `.ico` 或资源图标，取不到时再优雅回退系统默认图标。

## [1.2.3] - 2026-12-13

### Fixed & Improved / 修复与优化

- **彻底修复长时间未点击九点阵后展板启动慢的问题**：
  - 移除 `ShellIconProvider.Get` / `GetFromFile` 在 UI 线程缓存命中前的同步磁盘时间戳与 COM `.lnk` 解析，命中内存缓存直接 O(1) 零 I/O 返回（外部应用更新仍由后台异步 `AppFreshness` 巡检主动失效并热刷新）。
  - 新增启动后后台静默预热展板全部图标缓存（`PrewarmBoardIconsInBackground`），无论首次打开还是长时间闲置后点击九点阵都能秒开。
  - 将 `ExecuteWithZeroFlickerWindowResize` 的等待帧数由 3 帧优化为 1 帧，并将窗口激活时的后台巡检延后 1.8 秒（定时巡检周期调优为 60 秒），彻底消除开板瞬间的 I/O 抢占与掉帧。

## [1.2.2] - 2026-12-12

### Fixed & Improved / 修复与优化

- **应用更新自动同步（彻底解决“外部已更新，AeroDock 里图标与启动仍是旧版”）**：
  - 新增 `AppFreshnessHelper` 与后台轻量巡检机制：当外部软件升级并更新了桌面/开始菜单快捷方式或原地覆盖了 `.exe` 时，AeroDock 自动同步收纳目录（`Shortcuts` / `BoardShortcuts`）中的旧 `.lnk` 副本，确保点击始终启动最新版本。
  - 为 `IconHelper` 磁盘缓存、`DockStorage` 图标自愈及 `ShellIconProvider` 内存缓存全面加入源文件与目标 `.exe` 时间戳校验；`AppItem` 实现 `INotifyPropertyChanged`，外部应用升级后 Dock 与展板图标无需重启即可自动热刷新为新版图标。

## [1.2.1] - 2026-12-12

### Fixed & Improved / 修复与优化

- **彻底解决录屏与系统截屏冲突**：
  - 移除 `WDA_EXCLUDEFROMCAPTURE` 内容保护标志，重构为 DirectComposition + DWM Shared MultiWindow Visual + Windows Graphics Capture 零冲突实时捕获架构。
  - 修复 NVIDIA 录屏（ShadowPlay / NVIDIA App）提示“AeroDock 正在阻止录屏”的问题，同时支持 Windows 系统截屏工具完整截取 AeroDock。
- **实时多窗口物理折射与零闪烁/零抖动**：
  - 液态玻璃透镜现可实时折射底层所有独立应用窗口与桌面内容（不再只透出静态壁纸）。
  - 合并 Dock 与大展板为单一共享捕获管线，改为固定全屏坐标系 + 真三缓冲 + 空帧过滤 + 差异更新 DWM 排除列表，彻底消除常驻与打开展板后的持续闪烁。
  - 用非模态 VSync 同步拖动替代 Win32 模态 `DragMove()`，大幅消除高速/慢速拖动时的折射画面抖动。
- **展板动画与交互修复**：
  - 优化展板从 Dock 最左侧九点阵中心精准展开与收回的弹性剪裁动效，消除展开/收回时的闪跳与原地闪烁。
  - 修复收起成圆形 Logo 后双击展开时，松手事件穿透误触指针下方应用打开的问题。

## [1.2.0] - 2026-12-11

### Added & Improved / 新增与优化

- **实时桌面背景物理光学液态玻璃（Liquid Glass）**：
  - 新增独立后台抓屏线程（`DesktopBackdropCapture`），基于 `WDA_EXCLUDEFROMCAPTURE` 无闪烁捕获窗口后方真实桌面与活动窗口，自动回退静态壁纸。
  - 引入 96px 大边距 + 每帧 VSync 亚像素 UV 重投影，彻底消除拖动与移动过程中的抽帧顿挫。
- **GPU 硬件加速光学着色器（HLSL `ps_3_0`）**：
  - 连续曲率圆角/胶囊 SDF、曲面玻璃倒角高度场、3D 斯涅尔定律折射（IOR 1.50）、边缘 RGB 物理棱镜色散以及 GGX + Smith + 电介质菲涅尔 PBR 镜面高光。
  - 升级双环 17-tap 高斯圆盘模糊，0% 保持 1:1 高透高清，最高支持 28px 深度磨砂，大幅拉宽透明度与模糊度滑块的视觉调节幅度。
  - 经典亚克力 / 极简纯色 / 高光质感三档预设与大展板全面接入物理透镜效果，与展板自定义壁纸完全兼容。
- **设置中心 UI 全面重做**：
  - 采用 Aero Studio 深曜石液态玻璃视觉体系，左上角替换为 AeroDock 官方 Logo。
  - 引入 AeroClean 同款 360° 旋转竖条拨动开关，并强化深灰（关）/ 蓝青渐变（开）双色状态区分。

## [1.0.0] - 2026-10-19

### Added / 新增

- AeroDock 首个公开版本发布。  
  First public release of AeroDock.
- **应用收纳**：将常用应用、文件夹与快捷方式集中到 Dock；支持“保留在桌面 / 收纳至 Dock”两种桌面图标处理模式。  
  **App collection**: keep frequently used apps, folders and shortcuts in the Dock, with two desktop icon modes (keep on desktop / store into Dock).
- **液态玻璃动画**：Dock 图标悬停放大、点击反馈与展板开合动画。  
  **Liquid-glass animations**: hover magnification, click feedback and launch-board open/close animations.
- **壁纸取色**：截取当前屏幕或分析壁纸提取主色，实时应用到 Dock 玻璃；壁纸文件失效时仍可使用屏幕取色。  
  **Wallpaper color extraction**: sample the current screen or analyze the wallpaper and apply the dominant color to the Dock glass.
- **独立设置**：Dock 与展板的透明度、模糊强度、壁纸等分别独立调节，修改即时生效并自动保存。  
  **Independent settings**: Dock and launch board can be tuned separately (opacity, blur, wallpaper) with instant apply and auto-save.
- **材质预设**：经典亚克力 (Acrylic)、极简纯色 (Minimal)、高光质感 (Glossy) 三种风格一键切换。  
  **Material presets**: one-click switch between Acrylic, Minimal and Glossy.
- **本地配置持久化**：设置保存在 `%AppData%\GlassDock\`，重启不丢失。  
  **Local persistence**: settings are stored in `%AppData%\GlassDock\` and survive restarts.
- **Windows x64 自包含单文件发布**：无需目标机预装 .NET 运行时。  
  **Self-contained single-file Windows x64 distribution**: no .NET runtime installation required on the target machine.

### Distribution / 发布形态

- `AeroDock-Windows-x64-v1.0.0.zip`：Windows 10/11 x64 便携版，解压后运行 `AeroDock.exe`。  
  Portable Windows 10/11 x64 build; unzip and run `AeroDock.exe`.
- `win-x64`、`--self-contained`、`PublishSingleFile=true` 发布；压缩包内包含运行所需的原生 DLL。  
  Published with `win-x64`, `--self-contained` and `PublishSingleFile=true`; required native DLLs are bundled in the ZIP.

### Notes / 说明

- 配置文件位置：`%AppData%\GlassDock\`（`dock.json`、`Settings.json`、`LaunchBoardWallpaper.json`、`Shortcuts\`）。  
  Configuration location: `%AppData%\GlassDock\` (`dock.json`, `Settings.json`, `LaunchBoardWallpaper.json`, `Shortcuts\`).
- 可执行文件暂未进行代码签名，首次运行时 Windows SmartScreen 可能提示；请选择“更多信息 → 仍要运行”。  
  The executable is not code-signed yet; Windows SmartScreen may warn on first launch. Choose "More info → Run anyway".
- 压缩包内的 `AeroDock.pdb` 为调试符号文件，可安全删除，不影响程序运行。  
  `AeroDock.pdb` in the ZIP is a debug symbol file and can be safely removed.
