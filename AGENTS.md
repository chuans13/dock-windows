# AGENTS.md — DockWindows 项目开发与工程守则

> **定位**：面向所有在 `DockWindows` 仓库协作的开发者与 AI 代理的项目级工程手册。内容覆盖仓库地图、构建验证门禁、核心架构不变量、安全红线与发布流程。修改代码前先阅读本文件，以可执行的构建、单元测试与 `--smoke-test` 结果作为交付依据。
>
> - 产品说明：[README.md](./README.md) ｜ 发布流水线：[.github/workflows/release.yml](./.github/workflows/release.yml)

---

## 一、项目概览与技术栈

- **产品定位**：面向个人用户的轻量级 Windows 11 / Windows 10 原生毛玻璃 **Dock 栏 + 分类启动台大面板** 双形态桌面启动器。作为悬浮启动器与 Windows 原生任务栏共存，**不隐藏、不接管系统任务栏，零注入反作弊安全**。
- **技术栈**：
  - `C# / .NET 10`（目标框架 `net10.0-windows`）
  - `WPF` 为主界面，`Windows Forms` 仅用于托盘图标（`TrayIconService`）与多显示器枚举（`MonitorHelper`）；两个 `.csproj` 均已移除 `System.Windows.Forms` / `System.Drawing` 的隐式 `using`，避免命名冲突
  - Win32 / DWM / Composition / Shell COM P/Invoke
  - **零第三方 NuGet 依赖**（保持体积精简、离线可构建、易审计）
- **数据存储**：绿色便携模式，所有配置、图标缓存与崩溃日志落在程序目录的 `data/` 下（只读目录自动回退 `%LOCALAPPDATA%\DockWindows\data`）。
- **工程优先级**：**正确性与安全底线优先；在无 bug、无安全/数据漏洞的前提下，性能优先**（低常驻 CPU/内存占用、启动与唤出零卡顿、避免热路径冗余分配与无谓 DWM/布局重排）。
- **测试可见性**：[src/DockWindows/DockWindows.csproj](./src/DockWindows/DockWindows.csproj) 已通过 `InternalsVisibleTo` 向 `DockWindows.Tests` 暴露 `internal` 成员，便于直接对纯几何函数与轻量状态守卫做单元测试。

---

## 二、仓库目录索引

| 路径 | 职责 |
| :--- | :--- |
| `DockWindows.sln` | 解决方案入口，包含主程序与测试项目 |
| `README.md` | 用户与开发者说明文档 |
| `.github/workflows/release.yml` | 推送 `v*` 标签或手动触发的 Windows 自包含发布流水线 |
| `src/DockWindows/App.xaml(.cs)` | 应用启动、单实例互斥、全局异常处理、服务编排、`--smoke-test` 入口 |
| `src/DockWindows/DockWindows.csproj` | 主项目配置（当前 `<Version>1.2.0</Version>`、`InternalsVisibleTo`） |
| `src/DockWindows/app.manifest` | 应用清单（高 DPI / Windows 兼容性声明） |
| `src/DockWindows/Assets/DockWindows.ico` | 多分辨率应用图标资产（16px–256px） |
| `src/DockWindows/Themes/GlassStyles.xaml` | 全局毛玻璃控件样式与字体资源 |
| `src/DockWindows/Models/` | `AppSettings`（当前 `settingsVersion = 6`）、`CatalogData`、`Category`、`DockItem`、`RunningWindowInfo` |
| `src/DockWindows/Native/NativeMethods.cs` | Win32 / DWM / Shell COM P/Invoke 声明与 `TryGetVisibleWindowRect`、`EnsureTopmostNoActivate` 等辅助方法 |
| `src/DockWindows/Native/DwmGlassHelper.cs` | 毛玻璃（Clear / Blur / Acrylic）、Win10 直角与 `<1809` 亚克力降级、失焦不退化灰底的 `SetWindowCompositionAttribute` 封装 |
| `src/DockWindows/Native/MonitorHelper.cs` | 多显示器 DPI v2 枚举与缓存失效、四边停靠计算、自动隐藏任务栏状态检测与非双重扣除避让 |
| `src/DockWindows/Services/` | `AppLauncherService`、`AppScannerService`、`DesktopIconService`、`GlobalHotkeyService`、`IconExtractorService`、`OcclusionMonitorService`、`PinyinSearchService`、`PortableStorageService`、`RunningAppTracker`、`ShellTrayHostService`、`StartupRegistryService`、`StaThreadRunner`、`SystemStatusService`、`SystemTrayProxyService`、`TaskbarVisibilityService`、`TrayIconService`、`UndoService`、`UpdateService` |
| `src/DockWindows/Views/` | `DockWindow`、`LaunchpadWindow`、`SystemHubPopupWindow`、`FolderPopupWindow`、`TrayOverflowPopupWindow`、`WindowPreviewPopupWindow`、`DockTooltipWindow`、`SettingsWindow`、`BatchScanDialog`、`ItemEditDialog`、`TextPromptDialog`、`UpdateDialog` |
| `tests/DockWindows.Tests/Program.cs` | 零依赖自动化单元测试可执行入口（默认 CI 安全，本机专属扫描需 `--live-local`） |

---

## 三、构建、测试与自检命令

在仓库根目录（PowerShell）执行：

```powershell
# 1. 构建（Debug）
dotnet build DockWindows.sln -c Debug

# 2. 运行单元测试（Debug，默认跳过本机专属 --live-local 用例）
dotnet run --project tests\DockWindows.Tests\DockWindows.Tests.csproj -c Debug --no-build

# 可选：包含本机已安装应用扫描断言的本地测试
dotnet run --project tests\DockWindows.Tests\DockWindows.Tests.csproj -c Debug --no-build -- --live-local

# 3. 启动自检（不常驻，验证句柄、栏厚锁定、图标占比、居中与三态毛玻璃）
.\src\DockWindows\bin\Debug\net10.0-windows\DockWindows.exe --smoke-test
```

> **重要提示（进程锁定）**：如果 `src\DockWindows\bin\Release\net10.0-windows\DockWindows.exe` 正在运行，Release 构建会因二进制被锁定而失败。**禁止强杀正在运行的 `DockWindows.exe`**（跳过 `OnExit` 可能导致隐藏的桌面图标无法自动恢复）。应先用 `-c Debug` 完成构建与验证；如需重建 Release，由用户从系统托盘优雅退出后再执行：
>
> ```powershell
> dotnet build DockWindows.sln -c Release
> dotnet run --project tests\DockWindows.Tests\DockWindows.Tests.csproj -c Release --no-build
> .\src\DockWindows\bin\Release\net10.0-windows\DockWindows.exe --smoke-test
> ```

---

## 四、核心架构不变量与红线

1. **零第三方 NuGet 依赖**
   - `DockWindows.csproj` 与 `DockWindows.Tests.csproj` 不引入第三方包；新增能力优先使用 .NET 10 BCL 或最小化 Win32/COM P/Invoke。

2. **便携数据与容错保护**
   - 运行期数据统一由 `PortableStorageService` 读写 `data/`（`catalog.json`、`settings.json`、`icons/`、`crash.log`）；只读安装目录自动回退 `%LOCALAPPDATA%\DockWindows\data`。
   - 修改 `AppSettings` / `CatalogData` 结构时必须维护版本迁移（当前 `settingsVersion = 6`）并保留旧配置兼容测试。
   - 遇到损坏 JSON 时必须保留 `.corrupt-*` 备份并优先从 `.bak` 恢复，绝不静默丢弃用户数据。
   - 打包发布与自动更新脚本必须**排除 / 严格保留 `data/` 目录**。

3. **零注入与桌面/系统安全**
   - 绝不对游戏或其他外部进程做 DLL 注入、内存读写或 Hook。
   - 隐藏桌面图标仅切换 `SHELLDLL_DefView` 下的 `SysListView32` 显隐，**绝不隐藏壁纸层（兼容 Wallpaper Engine）**；启用 `RestoreDesktopIconsOnExit` 时，退出前必须恢复。
   - **替代任务栏模式不变量**：仅用 Win32 `SW_HIDE` 隐藏目标显示器原生任务栏（零注入），支持退出、`SessionEnding`、崩溃、`Ctrl+Alt+Shift+T`、`--restore-taskbar` 多重恢复；定位 Explorer 的 `Shell_TrayWnd` 必须排除自身 PID；绝不对 `WM_COPYDATA` 收到的外部 `HICON` 调用 `DestroyIcon`；DWM 缩略图在隐藏/切换/关闭时必须严格调用 `DwmUnregisterThumbnail`；共存模式下保持 Phase 2 定时器关闭以维持零额外开销。

4. **Dock 几何、毛玻璃与交互契约**
   - **尺寸锁定**：`DockBarSize` 直接固定栏高/栏宽；`DockIconScalePercent` 统一缩放所有内置按钮与固定应用图标；`DockDensity` 仅调整间距与两端留白，严禁改变栏厚；所有图标在交叉轴上严格居中（`--smoke-test` 的 `VerifyDockCentering` 会做像素断言）。
   - **毛玻璃兼容**：统一通过 `DwmGlassHelper` 与 `SetWindowCompositionAttribute` 维持失焦通透不退化灰底；Windows 10 自动切换直角边框并在 `< 1809` 降级 `Acrylic` 为 `Blur`。
   - **弹窗按钮再次点击收起**：Dock 按钮点击触发自身弹窗切换时，必须防止 `WM_MOUSEACTIVATE` 先触发弹窗 `Deactivated` 隐藏、随后 `Click` 又把弹窗重新打开的竞态（参考 `DockWindow.xaml.cs` 中的 `PopupButtonToggleGuard` 模式）。
   - **自动隐藏任务栏与多屏避让**：
     - 全屏检测必须使用 DWM 可见边框（`TryGetVisibleWindowRect`），且带标准标题栏/缩放边框（`WS_CAPTION` / `WS_THICKFRAME`）的最大化普通窗口**不得**误判为全屏（自动隐藏任务栏开启时 `WorkingArea == Bounds`）；
     - 遮挡判定必须使用未偏移的静止 Dock 区域（`restingDockBoundsPxProvider`），避免抬高避让产生自反馈；
     - 鼠标命中与贴边唤出后的“边缘→Dock”通行走廊必须使用避让后的实时区域，避免鼠标穿过任务栏时提前收起；
     - 通过 `UserPreferenceChanged`、`WM_DISPLAYCHANGE`、`WM_SETTINGCHANGE`（`SPI_SETWORKAREA` / `0`）及时失效显示器工作区缓存并重排；唤出或避让重排后使用 `EnsureTopmostNoActivate` 保持置顶且不抢焦点。

5. **开机自启与自动更新安全**
   - 高级开机自启计划任务必须保持 `LeastPrivilege` + `AboveNormal`（`Priority = 5`），**禁止改为 `HighestAvailable`**。
   - 自动更新必须强制 HTTPS、校验 `SHA256SUMS.txt`、等待旧进程退出后再替换文件、排除 `data/`，并在失败时回滚与记录失败标记文件。

6. **性能优先原则（在无 bug 与安全漏洞前提下）**
   - **常驻轮询轻量**：`OcclusionMonitorService`（100ms）、`RunningAppTracker` 等热路径避免不必要的大对象分配、跨进程扫描或状态未变化时的 UI/DWM 重复刷新；Dock/启动台不可见时跳过无关刷新。
   - **渲染与布局克制**：避免拖拽滑块、状态未变化或窗口隐藏时重复触发 `SetWindowCompositionAttribute`、`UpdateLayout`、`Reposition` 或全量集合重建。
   - **重活后台化与有界缓存**：图标提取、全量应用扫描、更新检查与开机自启查询放在后台线程 / `StaThreadRunner`，磁盘与内存缓存保持有界（如 `IconExtractorService` 的 256 项 LRU 缓存与孤儿缓存清理）。
   - **权衡原则**：仅在保证功能正确、不引入竞态/崩溃/安全漏洞的前提下做性能优化；不为假想极端场景堆叠重型抽象而拖慢常规路径。

7. **凭据与日志卫生**
   - 不在仓库中写入密钥、令牌或个人绝对路径；`data/`、`*.log`、`*.tmp` 保持在 `.gitignore` 中。

---

## 五、开发与验收规范

- **最简精准改动**：只修改与当前任务直接相关的文件与代码块，不顺手重构无关逻辑，不引入需求之外的抽象或配置项；保持现有代码风格（C# nullable 开启、file-scoped namespace、中文 UI 文案与简洁英文注释）。
- **性能审查意识**：每次改动与审查在确认无 bug 与安全漏洞的同时，评估热路径内存分配、UI 线程响应速度及常驻 CPU/内存开销。
- **可测试性**：将 Win32 判定、几何计算、状态迁移等核心逻辑抽离为 `internal static` 纯函数或轻量状态守卫，并在 [tests/DockWindows.Tests/Program.cs](./tests/DockWindows.Tests/Program.cs) 中添加默认 CI 安全的单元测试。
- **交付前必做检查**：
  1. `dotnet build DockWindows.sln -c <Debug|Release>`：0 错误；
  2. `DockWindows.Tests`：全部通过（`0 failed`）；
  3. `DockWindows.exe --smoke-test`：输出 `DockWindows smoke test passed.` 且退出码为 `0`；
  4. 如涉及真实桌面交互改动（弹窗切换、任务栏避让、多屏 DPI、毛玻璃等），提醒用户完成对应实机验证。

---

## 六、Git 与发布规范

- **Git 提交**：仅在用户明确要求时执行本地提交，**不自动 `git push`**；提交前检查 `git status` 与 `git diff`，确保不含 `data/`、构建产物、临时文件或无关改动。
- **版本发布**：
  1. 同步修改 `src/DockWindows/DockWindows.csproj` 中的 `<Version>`；
  2. 打标签 `vX.Y.Z` 并按用户指示推送，触发 [.github/workflows/release.yml](./.github/workflows/release.yml) 构建自包含 `DockWindows-vX.Y.Z-win-x64.zip` 与 `SHA256SUMS.txt` 并发布 GitHub Release（自动排除 `data/`）。
