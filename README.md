# Sill

**Windows 11 240Hz Tri-Mode Liquid Glass Dynamic Lyrics Island**  
**Windows 11 240Hz 液态玻璃灵动词岛（三模停靠 · 自由拖拽药丸 · 零延迟穿透）**

[![Version: v0.2.0](https://img.shields.io/badge/Release-v0.2.0-00B4D8.svg)](https://github.com/bjcdeshu/Sill/releases)
[![License: Apache-2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Platform: Windows 11 x64](https://img.shields.io/badge/Platform-Windows_11_x64-0078D4.svg)](https://github.com/bjcdeshu/Sill/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)

`Sill`（窗台）是一款专为 **Windows 11** 打造的超轻量、原生 **DirectComposition + Direct2D** 液态玻璃桌面灵动词岛。专为高刷 OLED/WOLED 显示器（`240Hz`）与零干扰工作流设计——支持 **屏幕底边吸附、顶边刘海式吸附、以及任意位置可拖拽自由灵动药丸** 三种模式，兼具克制通透的可调液态毛玻璃质感与 **`0.0ms` 鼠标无感穿透闪避**，绝不抢占游戏或 IDE 输入焦点。

> **Direct Download / 即开即用单文件版**: Download standalone `Sill.exe` from [**Releases**](https://github.com/bjcdeshu/Sill/releases) (zero runtime installation required).

---

## 核心特性 · Key Features

- **三模停靠与跨屏智能生长（Tri-Mode Docking & Edge-Aware Floating Pill）**
  - **下吸附（`Bottom` · 默认）**：锚定于屏幕物理下边框，内置 **齐底无耳玻璃坞（`FlushBottomTab`）** 与 **`2.5 DIP` 磁吸微缝胶囊（`MicroGapPill`）** 两种轮廓。
  - **上吸附（`Top` · 顶栏模式）**：镜像贴合屏幕物理上边框（`R_top = 0` 无缝垂落或 `2.5 DIP` 顶部微缝胶囊），支持向上缩回上边框（`-Y`）与向下展开 `Ctrl + 悬停` 迷你切歌栏。
  - **自由灵动药丸（`Floating` · 可拖拽胶囊）**：全圆角液态玻璃胶囊（`R = H/2`），具备 **左 / 中 / 右边缘自适应向内生长锚点**（贴左向右长、贴右向左长、居中对称展开，长短句切换绝不越界或跳动）。未锁定时支持跨多显示器混合 DPI 丝滑拖拽（`MA_NOACTIVATE` 不抢焦点，右键一键锁定）；锁定后立即恢复 `0.0ms` 物理鼠标穿透与雾化闪避。
- **可调液态玻璃浓度与前景永不褪色（0%–100% Liquid Glass Clarity）**
  - 原生 `Windows.UI.Composition` `HostBackdropBrush` 实时背景高斯毛玻璃 + `Vortice.Direct2D1` / `DirectWrite` 渲染——**零 WinUI 3 XAML 开销、零 Win2D 运行库依赖、播放全程零 `SetWindowPos` 窗口缩放抖动**。
  - 支持 **`0% ~ 100%` 玻璃底色不透明度无级调节**（`20% 冰晶` / `35% 轻透` / `54% 标准烟熏` / `78% 深邃` / `100% 经典纯黑零模糊开销`）与独立 **毛玻璃模糊开关（Acrylic Blur）**——严格遵循“仅调节玻璃底面，前景歌词（含 `3px` 暗衬描边）、圆角封面与 5 柱频谱永不发灰褪色”的光学准则。
- **全新 WinShun 深色设置工作台（Redesigned Settings Studio）**
  - 按需懒加载独立 STA 线程（后台常驻时 **零 WPF 组件加载**，关闭窗口立即释放视觉树），全自绘零塑料感暗色控件，顶部内嵌 **实时交互微缩桌面舞台（Live Mini-Stage Preview）**，涵盖 `外观与停靠`、`歌词与律动`、`播放器与过滤`、`快捷键与行为`、`搜词与迁移`、`关于 Sill` 六大页面，以及 `100%` 标准基准缩放（`85% ~ 160%` 无级滑块与 `90%..150%` 预设档位）。
- **`0.0ms` 物理级点击穿透与 RWBG WOLED 240Hz 逐字渲染**
  - **双窗口分离架构（Dual-HWND）**：视觉窗口永久持有 `WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`，点击与滚轮 **`0.0ms` 直穿底层窗口**；按住 **`Ctrl` + 悬停** 无感唤出 `⏮ / ⏸·▶ / ⏭` 迷你切歌栏。
  - **RWBG WOLED 防彩边护眼**：强制灰度字形抗锯齿（`D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE`）、峰值亮白钳制 `#F2F2F5`、240Hz 逐字卡拉 OK 扫词与 `-1 DIP` 微浮柔光、暂停自动压暗/隐身，以及全屏应用/游戏自动避让。
- **跨源目录级精准逐字歌词与切歌封面秒级同步**
  - **多源交叉目录校准匹配引擎**：洁净室解析网易云 `YRC`、QQ 音乐 `QRC`（含 `soso` 双通道防限流回退）、酷狗两步 Hash 精准 `KRC`、`TTML` 与 `LRC`；独创 **跨源官方专辑时长推断与中日/中英译名桥接**，彻底拦截 `59s` 彩铃片段、`72s` 翻唱恶搞与未请求 `Live` 版本。
  - **原生适配网易云音乐 `v3.1.43+`**：无需安装任何第三方插件，内置 SMTC 延迟封面哈希防残留主动探测（切歌封面与 5 柱封面取色频谱实时刷新）及三级混合时间轴引擎（SMTC PLL + `<=15ms` 浅层只读 UIA 探测 + 单调时钟），并支持一键只读迁移 `Lyricify Fusion` 配置与缓存。

---

## 快捷操作与命令行 · Controls & CLI

| 操作 / Action | 默认方式 / Default Trigger |
| :--- | :--- |
| **自动闪避并穿透点击** | 鼠标直接移入词岛（`0ms` 穿透至底层窗口） |
| **唤出迷你切歌控制栏** | 按住 **`Ctrl`** 并移入词岛（点击 `⏮ / ⏸·▶ / ⏭` 不抢焦点） |
| **自由药丸拖拽 / 快速锁定** | 自由药丸未锁定时左键拖拽定位，**右键单击药丸** 一键锁定穿透 |
| **显示 / 隐藏灵动词岛** | **`Alt + Shift + D`**（若被占用自动回退至 `Alt + Shift + L`，支持录制自定义热键或单 `F1–F24`） |
| **刷新 / 重新匹配歌词** | **`Alt + Shift + R`**（若被占用自动回退至 `Alt + Shift + F5`） |
| **切换停靠 / 缩放 / 浓度 / 设置** | 系统托盘 `Sill` 图标深色快捷菜单或打开 `Sill 设置` 工作台 |

```powershell
.\Sill.exe --toggle            # 显示 / 隐藏灵动词岛
.\Sill.exe --play-pause        # 播放 / 暂停当前音乐会话
.\Sill.exe --next              # 下一首
.\Sill.exe --prev              # 上一首
.\Sill.exe --refresh           # 重新匹配当前歌曲歌词
.\Sill.exe --settings          # 打开 WinShun 深色设置工作台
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
│   ├── Sill.Contracts/           # 跨模块只读契约、三模停靠/透明度配置与 IPC 命令定义
│   ├── Sill.Core.Media/          # GSMTC 音乐优先过滤、延迟封面防残留同步、混合时钟、WASAPI 5 段频谱
│   ├── Sill.Core.Lyrics/         # YRC/QRC/KRC/TTML/LRC 解析、跨源时长/译名校准匹配、SQLite v3 缓存
│   ├── Sill.Overlay/             # 双 HWND 宿主、底/顶/自由药丸三模几何、液态玻璃清晰度与 240Hz 渲染
│   └── Sill.App/                 # 命名管道 IPC、SceneCoordinator、深色托盘、WinShun 六页设置工作台与微缩舞台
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
