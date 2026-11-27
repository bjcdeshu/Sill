# Sill

**Windows 11 240Hz Bottom-Anchored Liquid Glass Dynamic Lyrics Island**  
**Windows 11 屏幕底边液态玻璃灵动词岛（原生 240Hz · 零延迟穿透）**

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Platform: Windows 11 x64](https://img.shields.io/badge/Platform-Windows_11_x64-0078D4.svg)](https://github.com/bjcdeshu/Sill/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)

`Sill`（窗台）是一款专为 **Windows 11** 打造的超轻量、原生 **DirectComposition + Direct2D** 屏幕底边灵动词岛。它专为顶部任务栏 / 自动隐藏任务栏与高刷 OLED/WOLED 显示器（`240Hz`）设计——直接锚定在显示器物理下边框，兼具克制通透的液态磨砂玻璃质感与 **`0.0ms` 鼠标无感穿透闪避**，绝不遮挡底部状态栏或浏览器控件。

> **Direct Download / 即开即用单文件版**: Download standalone `Sill.exe` from [**Releases**](https://github.com/bjcdeshu/Sill/releases) (zero runtime installation required).

---

## 核心特性 · Key Features

- **克制液态玻璃光学质感（Restrained Liquid Glass）**
  - 直接基于 Windows 11 系统内置 `Windows.UI.Composition`（`DesktopWindowTarget` + `HostBackdropBrush` 实时背景高斯毛玻璃 + `1.35×` 饱和度提亮 + `rgba(22, 22, 26, 0.54)` 中性烟熏暗色染色）与 `Vortice.Direct2D1` / `DirectWrite` 构建——**零 WinUI 3 XAML 开销、零 Win2D 运行库依赖、动画全程零 `SetWindowPos` 窗口缩放抖动**。
  - 内置两种底边锚定形态（托盘右键一键实时切换）：
    1. **齐底无耳玻璃坞（`FlushBottomTab`，默认）**：`bottom: 0px` 严丝合缝坐落于屏幕物理下边框（顶部圆角 `15 DIP`，底角 `0`，砍掉笨重侧耳），仅绘制左/上/右 `1px` 物理像素微光细边（`border-bottom: 0`）并自然衰减融入 `10 DIP` 底部内沉暗角。
    2. **2.5px 磁吸微缝胶囊（`MicroGapPill`）**：完整圆角胶囊微浮于底边上方 `2.5 DIP`，搭配底沿 `1px` 环境微光反射锚线。
- **`0.0ms` 物理级点击穿透与防频闪悬停闪避（Zero-Latency Click-Through）**
  - **双窗口分离架构（Dual-HWND）**：视觉宿主窗口永久持有 `WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`（含 `NonRudeHWND = 1` 与 `DWMWCP_DONOTROUND`），任何点击与滚轮事件在构造层面 **`0.0ms` 直穿底层 IDE（VS Code 等）底部状态栏**。
  - **非对称 `W_max` 防抖迟滞状态机**：自适应高精度等待定时器（暂停/隐藏时 **`0` 唤醒、`0%` CPU**）配合整首歌最大行宽包络区、鼠标拖拽锁（`VK_LBUTTON`）以及两种 240Hz 闪避动效（**① 缩回底边隐身 `SlideIntoBezel`** / **② 原位雾化渐隐 `OpticalDissolve`**）。
  - **纯粹 `Ctrl + 悬停` 向上唤出切歌栏**：按住 `Ctrl` 移入词岛，词岛底边锁死不动、纯粹向上生长出极简切歌控制栏（曲名/歌手 + **`⏮` / `⏸·▶` / `⏭`**，搭配 `MA_NOACTIVATE` 输入代理，点击切歌绝不抢占编辑器输入焦点）。词岛本体零设置齿轮干扰，全部配置收纳于深色系统托盘菜单与按需加载的设置面板中。
- **RWBG WOLED 护眼防烧屏与 240Hz 逐字卡拉 OK**
  - 强制灰度字形抗锯齿（`D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE`, `clearTypeLevel = 0`）彻底消除四子像素 WOLED 彩边；峰值白色钳制于 `#F2F2F5`（`sRGB 242`）并预烘焙 `3px` 字形柔光暗衬保证亮色壁纸可读性；支持 240Hz 逐字扫词、当前字 `-1 DIP` 微浮与柔光、中文单字缓动、`720 DIP` 超长句平滑横移、切歌微幅像素位移，以及暂停 `8s` 自动压暗 / `20s` 自动隐身。
- **原生适配网易云音乐 `v3.1.43+` 与多源逐字歌词引擎**
  - **音乐优先 SMTC 会话过滤 + 三级混合时间轴引擎**：无需安装任何第三方客户端插件（如 `BetterNCM`），即便原版网易云音乐 `cloudmusic.exe` SMTC 汇报 `00:00:00` 时间轴，也能通过 **SMTC PLL + `<=15ms` 浅层只读 UIA 进度探测 + 事件级高精度单调时钟锚点** 实现精准逐字同步，并自动屏蔽网盘/IM/游戏启动器等非音乐 SMTC 噪音。
  - **多源逐字解析与 `<5ms` 本地缓存**：纯洁净室实现网易云 `YRC`、QQ 音乐 `QRC`、酷狗 `KRC`、`TTML` 与增强型 `LRC` 逐字解析及简繁归一化（系统原生 `kernel32!LCMapStringEx`），内置 SQLite WAL 本地缓存、代理/TUN 环境友好的 `4s` 并行阶梯竞速请求，以及首次运行对 `Lyricify Fusion` 习惯与曲库绑定的只读迁移支持。
  - **5 柱封面取色实时频谱**：基于 WASAPI Loopback 的 `2048` 点 FFT 对称 5 柱频谱，自动跟随系统默认音频输出设备切换，暂停或隐身时自动停止采集（`0%` 后台占用）。

---

## 快捷操作与命令行 · Controls & CLI

| 操作 / Action | 默认方式 / Default Trigger |
| :--- | :--- |
| **自动闪避并穿透点击** | 鼠标直接移入词岛（`0ms` 穿透至底层窗口） |
| **向上展开迷你切歌栏** | 按住 **`Ctrl`** 并移入词岛（点击 `⏮ / ⏸·▶ / ⏭` 不抢焦点） |
| **显示 / 隐藏灵动词岛** | **`Alt + Shift + D`**（若被占用自动回退至 `Alt + Shift + L` 并在托盘提示） |
| **刷新 / 重新匹配歌词** | **`Alt + Shift + R`**（若被占用自动回退至 `Alt + Shift + F5`） |
| **切换玻璃形态 / 动效 / 搜词 / 设置** | 系统托盘 `Sill` 图标右键深色菜单 |

```powershell
.\Sill.exe --toggle            # 显示 / 隐藏底边灵动词岛
.\Sill.exe --play-pause        # 播放 / 暂停当前音乐会话
.\Sill.exe --next              # 下一首
.\Sill.exe --prev              # 上一首
.\Sill.exe --refresh           # 重新匹配当前歌曲歌词
.\Sill.exe --settings          # 打开按需加载的深色设置面板
.\Sill.exe --search            # 打开多源手动搜词与绑定窗口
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
│   ├── Sill.Contracts/           # 跨模块只读记录契约、默认配置与接口定义
│   ├── Sill.Core.Media/          # GSMTC 音乐优先过滤、三级混合时钟、WASAPI 5 段频谱、全屏/显示器感知
│   ├── Sill.Core.Lyrics/         # YRC/QRC/KRC/TTML/LRC 洁净室解析、LCMapStringEx 匹配、SQLite 缓存与迁移
│   ├── Sill.Overlay/             # 双 HWND 宿主、HostBackdrop 液态玻璃 (A/B)、240Hz 逐字渲染与防抖状态机
│   └── Sill.App/                 # 单实例命名管道 IPC、SceneCoordinator、深色托盘、热键与懒加载设置面板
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
