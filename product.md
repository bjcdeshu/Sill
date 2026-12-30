# Sill — Product Context, Reliability & Security Contract (`product.md`)

## 1. Product Overview
**Sill** (`窗台`) is an ultra-lightweight native **Windows 11 `240Hz` See-Through Liquid Glass Dynamic Lyrics Island** built in clean-room `.NET 10` C# (`Apache-2.0`).

- **Repository**: `https://github.com/bjcdeshu/Sill`
- **Architecture (`Sill.sln`)**:
  - `src/Sill.Contracts`: Immutable cross-module contracts, Light/Dark theme tokens (`跟随系统` / `浅色` / `深色`), 3-mode docking (`Bottom`, `Top`, `Floating`), and named-pipe IPC schemas.
  - `src/Sill.Core.Media`: GSMTC music-first session filtering, Windows 11 personalization theme listener, 3-tier hybrid clock (SMTC PLL + shallow read-only UIA probe + monotonic clock), and WASAPI 5-band spectrum analyzer.
  - `src/Sill.Core.Lyrics`: Clean-room multi-source syllable/line lyrics parsers (`YRC`, `QRC`, `KRC`, `TTML`, `LRC`), cross-source album duration & bilingual title calibration, and `<5ms` SQLite WAL cache (`cache.db`) + atomic `settings.json` persistence.
  - `src/Sill.Overlay`: Dual-HWND host, `Windows.UI.Composition` `HostBackdropBrush` single-blur see-through Liquid Glass (`D2D1ColorMatrix 1.32x`), `Vortice.Direct2D1`/`DirectWrite` `240Hz` renderer, `0.0ms` mouse pass-through, and unified `Ctrl` skip/drag pill.
  - `src/Sill.App`: Single-instance named-pipe IPC, `SceneCoordinator`, zero-resident-HWND Direct2D1 `TrayFlyoutWindow`, and on-demand STA `SettingsStudio`.

---

## 2. Build & Test Verification Gates
- **Full Windows Verification**:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\bootstrap-dotnet.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\verify.ps1
  ```
- **Cloud Sandbox / Cross-Platform Note**: Projects target `net10.0-windows10.0.22621.0`. In Linux cloud sandboxes where live Windows 11 DWM / `HostBackdropBrush` `--headless-smoke` cannot execute, pass `-p:EnableWindowsTargeting=true` with `.NET 10 SDK` to compile and run non-DWM xUnit suites (`tests/Sill.Core.Lyrics.Tests`, `tests/Sill.Core.Media.Tests`), and never alter empirically calibrated Win11 Build 26300 DWM optical constants without hardware verification.
- Every bug fix or hardening PR **must include deterministic xUnit tests** under `tests/`.

---

## 3. Hard Architectural Guardrails (Never Violate)
1. **Strict Scope — Reliability, Security & Performance Only**: Stitch Loop acts on Sill strictly as a **Security (CodeMender), Memory/Handle Lifecycle, Parser Resilience, and Concurrency Auditor**. Do **not** add UI bloat, WinUI/Win2D dependencies, or alter the minimalist Liquid Glass aesthetic and plain Chinese/English terminology (`跟随系统` / `浅色` / `深色`).
2. **Zero Focus-Stealing & Zero Mouse Blocking**: Preserve `0.0ms` physical mouse click-through (`WS_EX_TRANSPARENT`), `MA_NOACTIVATE` non-activating interaction during `Ctrl` skip/drag, and zero `SetWindowPos` window-resize jitter during playback.
3. **Single-Blur Optical Pipeline & Zero Resident Bloat**: Never reintroduce double-blur backdrops or `SetLayeredWindowAttributes` compositing conflicts; keep `TrayFlyoutWindow` destroyed (0 HWND) when closed and `SettingsStudio` lazy-loaded.

---

## 4. Standing Optimization Objectives for Stitch Loop

### Objective A — Lyrics Parser, Crypto, Network & IPC Security Hardening (CodeMender)
- Audit `YRC`, `QRC`, `KRC`, `TTML`, and `LRC` parsers, decryption/decompression routines (e.g., zip-bomb / unbounded zlib decompression, integer overflows, malformed UTF-8/XML entities, ReDoS), HTTP response size caps/timeouts, SQLite WAL query safety & corrupt-DB recovery, atomic `settings.json` deserialization bounds, and named-pipe IPC ACLs / payload validation.

### Objective B — Native Handle, COM/Direct2D Lifecycle & 240Hz Allocation Discipline
- Audit deterministic disposal and leak-free error paths for all Win32 handles (`HWND`, `HDC`, `HICON`, `HANDLE`, GDI/WIC bitmaps) and `Vortice` COM interfaces (`ID2D1*`, `IDWrite*`, `IDXGI*`, `WASAPI` capture clients).
- Eliminate race conditions, deadlocks, or unobserved task exceptions across GSMTC async callbacks, STA UI threads, and background lyrics/cover fetchers, and reduce per-frame heap allocations on the `240Hz` render/clock tick path.

### Objective C — Accessibility & Keyboard/DPI Edge-Case Polish
- Improve keyboard accessibility, screen-reader friendliness, high-DPI (`100%`–`250%` mixed-monitor) coordinate math safety, and graceful fallback behavior in `SettingsStudio` and hotkey registration.
