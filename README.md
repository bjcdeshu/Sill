# Sill

**Windows 11 240Hz See-Through Liquid Glass Dynamic Lyrics Island**<br/>
**Windows 11 240Hz 通透液态玻璃灵动词岛（真单层毛玻璃 · 浅/深双色自适应 · 零延迟穿透）**

[![Version: v0.4.0](https://img.shields.io/badge/Release-v0.4.0-00B4D8.svg)](https://github.com/bjcdeshu/Sill/releases)
[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Platform: Windows 11 x64](https://img.shields.io/badge/Platform-Windows_11_x64-0078D4.svg)](https://github.com/bjcdeshu/Sill/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)

`Sill`（窗台）是一款专为 **Windows 11** 打造的超轻量、原生 **DirectComposition + Direct2D1** 通透液态玻璃桌面灵动词岛。专为高刷 OLED/WOLED 显示器（`240Hz`）与零干扰工作流设计——支持 **屏幕底边吸附、顶边吸附、以及统一 `Ctrl` 唤出切歌/拖拽自由灵动药丸** 三种模式，具备 **浅色 / 深色跟随系统自适应**、**原生 Direct2D1 无边框系统托盘快捷面板** 与 **`0.0ms` 鼠标无感穿透闪避**，绝不抢占游戏或 IDE 输入焦点。

> **Direct Download / 即开即用单文件版**: Download standalone `Sill.exe` from [**Releases**](https://github.com/bjcdeshu/Sill/releases) (zero runtime installation required).

---

## 核心特性 · Key Features (`v0.4.0`)

- **零注入网易云事件时间轴与跨源歌词自动时间对齐（Zero-Injection NetEase `elog` Clock & Auto Cross-Source Lyric Alignment）**
  - **原版网易云零注入高精度同步**：针对未上报 SMTC Timeline 的原版网易云音乐客户端，全只读增量监听并解码 `%LOCALAPPDATA%\NetEase\CloudMusic\cloudmusic.elog` 原生播放状态机（严格白名单提取播放/Seek/暂停事件，不读取或落盘 URL/Cookie），配合 `webdb.dat` 只读曲目身份回退与 `InfLink-rs` SMTC `NCM-{ID}` 兼容，在**零注入、零第三方插件**的前提下将原版时间轴精度提升至 `~160ms` 级，完整支持拖动 Seek、暂停续播与单曲循环复位；升级混合时间轴仲裁优先级（`Reported / Bridge > EventLog > Probed > Stopwatch`）与非冻结外源时长钳制。
  - **原生源优先 + 跨源逐字歌词自动对齐（`CrossSourceLyricAligner`）**：根据当前录音原生 ID 优先使用原生 `YRC`；当原生源仅有 `LRC` 时自动以原生 `LRC` 为时间基准，通过有序 1:1 动态规划匹配与中位偏差/MAD/P90/渐进漂移质量门控，自动平移对齐 QQ `QRC` 或酷狗 `KRC` 逐字时间轴，遇到版本剪辑结构不一致时自动回退原生 `LRC`，省去逐首手动调轴；SQLite 本地缓存平滑升级至 `v4` 并自动失效旧版未对齐跨源绑定。

- **真单层通透液态玻璃与局部字形柔光衬底（True See-Through Single-Blur Liquid Glass）**
  - 原生 `Windows.UI.Composition` `HostBackdropBrush` 单层背景毛玻璃 + `CLSID_D2D1ColorMatrix`（`1.32x` Rec.709 色彩通透度增强）+ `Vortice.Direct2D1` / `DirectWrite` 渲染——**零 WinUI 3 XAML 开销、零 Win2D 运行库依赖、播放全程零 `SetWindowPos` 窗口缩放抖动**。
  - 默认 **`35% 通透`** 底色浓度，支持 **`0% ~ 100%` 玻璃不透明度无级调节**（`20% 高透` / `35% 通透（默认）` / `50% 标准` / `75% 浓色` / `100% 纯色`）与独立 **毛玻璃模糊开关**；采用双阶局部字形轮廓柔光（深色底暗衬 / 浅色底白霜光晕），背景通透显色的同时确保前景歌词在明亮与暗色窗口上始终 `100%` 锐利清晰。
- **跟随系统浅色 / 深色双主题实时联动（Auto Light / Dark Theme）**
  - 支持 **`跟随系统` / `浅色` / `深色`** 三种直观主题模式，实时监听 Windows 11 个性化注册表与 `WM_SETTINGCHANGE` 广播：灵动词岛与设置工作台自动适配应用主题（浅色 `#F6F8FC` 霜白玻璃 + `#14161C` 墨色字形 + 外部接触细边；深色 `#141418` 液态玻璃 + `#F2F2F5` 防过曝亮白），托盘面板自动对齐系统任务栏主题。
- **零常驻开销原生 Direct2D1 托盘快捷面板（Redesigned Direct2D1 Tray Flyout）**
  - 纯 Win32 `WS_POPUP` + `Direct2D1` / `DirectWrite` / `WIC` 实时绘制 `344×340 DIP` 圆角面板（关闭即销毁，后台常驻 **零 HWND / 零 WPF 内存占用**），支持顶部（含 `StartAllBack` 贴顶自动隐藏任务栏）与底部任务栏边缘智能定位，集成主题切换、当前曲目封面与切歌控制、三模停靠切换、`120Hz` 无磁盘阻塞实时不透明度滑块、快捷开关与 `±0.1s` 歌词偏移微调。
- **三模停靠与统一 `Ctrl` 唤出切歌 + `240Hz` 拖拽自由药丸（Unified `Ctrl` Skip + Drag Pill）**
  - **下吸附（`Bottom` · 默认）** 与 **上吸附（`Top`）**：内置 **齐边无耳玻璃坞（`FlushBottomTab`）** 与 **`2.5 DIP` 磁吸微缝胶囊（`MicroGapPill`）** 两种轮廓。
  - **灵动药丸（`Floating`）**：平时与停靠模式完全一致——**`0.0ms` 物理鼠标直穿 + 自动雾化渐隐**，无需任何手动解锁/右键锁定仪式；按住 **`Ctrl`**（支持 `200ms` 原地零位移唤出或 `120ms` 移入唤出，自动识别并避让 `Ctrl+C` / `Ctrl+滚轮缩放` 等组合键）即可直接点击 `⏮ / ⏸·▶ / ⏭` 切歌，或按住药丸任意区域跨多显示器混合 DPI `240Hz` 丝滑拖拽定位（支持左 / 中 / 右向内生长锚点）。
- **按需懒加载六页设置工作台与精细多尺寸图标（Settings Studio & Multi-Size Brand Icon）**
  - 独立 STA 线程按需加载 `Sill 设置` 工作台（支持多 STA 反复开关与浅/深主题无闪烁实时切换），顶部内嵌 **实时交互微缩桌面舞台（Live Mini-Stage Preview）**，涵盖 `外观与停靠`、`歌词与律动`、`播放器与过滤`、`快捷键与行为`、`搜词与迁移`、`关于 Sill` 六大页面。
  - 全新像素级对齐 8 帧多尺寸矢量图标（`16px ~ 256px` 内嵌 `Assets\Sill.ico`，完美适配 `100% / 125% / 150% / 200%` 系统托盘与任务栏）。
- **多源目录级逐字歌词解析与切歌封面秒级同步**
  - **洁净室多格式解析与搜索回退**：完整解析网易云 `YRC`、QQ 音乐 `QRC`（含 `soso` 双通道防限流回退）、酷狗两步 Hash 精准 `KRC`、`TTML` 与 Enhanced `LRC`（含文档尾部 `[offset:]` 与多时间戳副歌精准归位）；内置跨源官方专辑时长推断与中日/中英译名桥接，拦截彩铃片段、翻唱恶搞与未请求 `Live` 版本。
  - **封面防残留与实时音频频谱**：内置 SMTC 延迟封面防残留探测、WASAPI 5 柱封面取色频谱，并支持一键只读同步 `Lyricify Fusion` 配置与缓存。

---

## 快捷操作与命令行 · Controls & CLI

| 操作 / Action | 默认方式 / Default Trigger |
| :--- | :--- |
| **自动闪避并穿透点击** | 鼠标直接移入词岛（三模均保持 `0.0ms` 穿透至底层窗口） |
| **唤出迷你切歌栏 / 拖拽自由药丸** | 按住 **`Ctrl`** 悬停或移入词岛（点击 `⏮ / ⏸·▶ / ⏭` 切歌；自由药丸模式下按住其余区域直接拖拽定位，全程不抢焦点） |
| **显示 / 隐藏灵动词岛** | **`Alt + Shift + D`**（若被占用自动回退至 `Alt + Shift + L`，支持录制自定义热键或单 `F1–F24`） |
| **刷新 / 重新匹配歌词** | **`Alt + Shift + R`**（若被占用自动回退至 `Alt + Shift + F5`） |
| **快捷调节主题 / 停靠 / 不透明度 / 偏移** | 单击系统托盘 `Sill` 图标打开原生 Direct2D1 快捷面板（双击打开设置工作台，中键播放/暂停） |

```powershell
.\Sill.exe --toggle            # 显示 / 隐藏灵动词岛
.\Sill.exe --play-pause        # 播放 / 暂停当前音乐会话
.\Sill.exe --next              # 下一首
.\Sill.exe --prev              # 上一首
.\Sill.exe --refresh           # 重新匹配当前歌曲歌词
.\Sill.exe --settings          # 打开 Sill 设置工作台（浅色/深色自适应）
.\Sill.exe --search            # 打开多源手动搜词与绑定页面
.\Sill.exe --import-lyricify   # 只读同步 Lyricify Fusion 本地配置与绑定
.\Sill.exe --headless-smoke    # 无感验证 GPU/HostBackdrop/SMTC（不弹窗、不抢焦点）
.\Sill.exe --quit              # 退出运行中的 Sill 实例
```

---

## 仓库架构 · Architecture

```text
Sill/
├── Sill.sln
├── scripts/
│   ├── bootstrap-dotnet.ps1      # 零管理员权限自动准备本地便携式 .NET 10 LTS SDK
│   ├── build.ps1                 # Debug/Release 构建 + win-x64 独立单文件原子发布 (dist/Sill.exe)
│   └── verify.ps1                # 全量构建 + 4 组 xUnit 测试套件 + 无感 --headless-smoke 验证门禁
├── src/
│   ├── Sill.Contracts/           # 跨模块只读契约、浅/深主题令牌、三模停靠与 IPC 命令定义
│   ├── Sill.Core.Media/          # GSMTC 音乐优先过滤、网易云 elog 事件轴/webdb 只读源、混合时钟、主题监听与频谱
│   ├── Sill.Core.Lyrics/         # YRC/QRC/KRC/TTML/LRC 解析、跨源自动时间对齐、目录校准匹配、SQLite v4 缓存与迁移
│   ├── Sill.Overlay/             # 双 HWND 宿主、单层通透液态玻璃、局部字形光晕、Ctrl 零位移唤出与 240Hz 渲染
│   └── Sill.App/                 # 命名管道 IPC、SceneCoordinator、Direct2D1 托盘快捷面板、双主题设置工作台与图标
└── tests/
    ├── Sill.Core.Media.Tests/
    ├── Sill.Core.Lyrics.Tests/
    ├── Sill.Overlay.Tests/
    └── Sill.App.Tests/
```

---

## 本地构建与验证 · Build from Source

无需安装 Visual Studio，也无需管理员权限（若本机未安装 `.NET 10 SDK`，脚本将自动下载便携式 SDK 至 `.tools/dotnet`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\bootstrap-dotnet.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\verify.ps1
```

构建完成后，独立零依赖单文件位于 `.\dist\Sill.exe`。

---

## 开源许可 · License

本项目基于 [Apache License 2.0](LICENSE) 开源。全部运行时依赖均为宽松开源协议（`MIT` / `Apache-2.0`）或 Windows 11 系统原生组件，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
