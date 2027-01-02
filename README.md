# DockWindows

轻量级 Windows 11 / Windows 10 原生毛玻璃 **Dock 栏 + 分类启动台大面板** 双形态桌面启动器，基于 **C# / .NET 10 + WPF** 与 Windows DWM / Composition API 构建，**零第三方 NuGet 依赖**，绿色便携配置（Win11 保留原生圆角毛玻璃，Win10 自动切换直角玻璃并在早期版本降级亚克力为 Blur）。

## 核心特性

- **三种毛玻璃风格 + 三种 Dock 外观样式 + 实时底色浓度**：默认 **通透玻璃（Clear）**，可切换 **轻度毛玻璃（Blur）** 与 **重度亚克力磨砂（Acrylic）**；通过 `SetWindowCompositionAttribute` 在失焦状态下保持通透不退化为灰底，`0%–90%` 底色浓度可在 Dock 与启动台独立实时调节；支持 **圆角方形 / 椭圆形 / 底部线条** 三种 Dock 外观实时预览。
- **双模式架构（共存模式 / 替代任务栏模式）**：默认与 Windows 原生任务栏共存（零接管、图标下方小圆点提示运行中状态）；也可一键开启 **替代任务栏模式**（零注入 `SW_HIDE` 隐藏当前屏幕原生任务栏，退出/注销/异常崩溃/`Ctrl+Alt+Shift+T`/`--restore-taskbar` 多重自动恢复）。点击未聚焦应用直接还原/切到前台，**再次点击当前前台应用自动最小化收起**；`Shift + 点击` 或中键可新开实例。
- **完整任务栏组件（替代模式自动启用，支持横竖屏自适应）**：左侧 **开始菜单**（智能抬升避让与再次点击收起）；中部 **未固定运行中应用区**（独立分隔区、同类多窗口聚合、前台高亮与加长蓝条指示、右键固定/关闭）；**DWM 实时窗口缩略图预览**（悬停或多窗口点击展示，支持中键/`✕` 关闭窗口）；右侧零注入 **纯图标原生系统托盘面板**（原生悬停提示与右键菜单 + 原生托盘回退）、**音量/网络/电量状态**（滚轮调音量/点击静音）、**实时时钟/通知中心** 与 **显示桌面条**。
- **自由拖拽排序与任意位置拖入**：Dock 固定图标支持拖拽调整顺序；从外部拖入快捷方式/程序/文件夹时，可在固定图标区域内任意位置插入，并显示实时插入指示条与边缘自动滚动。
- **锁定栏高 + 统一图标占比 + 布局密度**：
  - `Dock 栏大小`（`44–108 px`）直接固定栏高/栏宽；
  - `Dock 图标大小`（`45%–84%`）统一缩放所有内置按钮与用户固定应用图标；
  - `Dock 布局密度`（**紧凑 / 标准 / 宽松**）只调整间距与两端留白，绝不改动栏高/栏宽；所有图标在交叉轴上严格居中。
- **左侧快捷按钮区**：集成 **启动台** 与 **系统入口**（再次点击即可收起），系统入口弹窗包含 2×2 系统项（此电脑 / 系统设置 / 回收站 / 控制面板）以及底部 **桌面图标** 与 **自动隐藏任务栏** 快捷开关；右侧为 **设置**。
- **智能避让悬浮与自动隐藏任务栏兼容**：默认底部任务栏上方居中，支持四边停靠与多显示器选择（Per-Monitor DPI v2）；被窗口遮挡或进入全屏游戏/视频时自动隐藏（零注入，反作弊安全；全屏期间屏蔽贴边唤出防误触），并区分普通最大化窗口与无边框全屏窗口；支持开启「**桌面空闲时也自动隐藏 Dock**」以释放更多桌面视野（全屏仍防误触）；开启系统自动隐藏任务栏时自动非双重扣除避让并保留边缘→Dock 通行走廊，随显示设置与工作区变更即时刷新，普通遮挡时支持贴边停留（默认 `350 ms`）或全局快捷键临时唤出。
- **五源批量扫描 + 离线拼音/别名搜索**：支持扫描 **桌面快捷方式与桌面直放 `.exe`、开始菜单、微软商店 / UWP、已安装程序、游戏与链接（`.url`）**；保留快捷方式自定义图标与 `PrivateExtractIcons` 满幅高清提取；支持参数级智能去重；内置零依赖离线拼音检索（全拼 / 简拼 / 增量前缀 / 多音字 / 中英混输 / 常用中文别名如 `谷歌`/`火狐`/`无畏契约`）及一键清空 `✕` 按钮。
- **安全隐藏桌面图标**：仅切换 `SHELLDLL_DefView` 下的 `SysListView32` 显隐，**绝不隐藏壁纸层（兼容 Wallpaper Engine）**，默认退出自动恢复。
- **三模式开机自启**：支持 **关闭 / 标准（用户注册表） / 高级（计划任务 · 登录即启 · 无延迟 · 标准用户权限 `LeastPrivilege` · 高优先级 `AboveNormal`）**，类似 Wallpaper Engine 高优先级启动方式，切换/取消 UAC 均优雅处理。
- **GitHub Releases 自动更新**：启动时静默检查 `chuans13/dock-windows` 最新 Release（设置中可开关，支持手动与托盘检查）；发现新版本后弹窗提示并支持一键下载、`SHA256SUMS.txt` 完整性校验、解压替换（**严格保留 `data/` 用户配置与图标**），更新失败自动回滚并重启旧版本。
- **双栏分类毛玻璃设置与实时同步**：全新双栏六分类设置面板（外观与毛玻璃 / 位置与避让 / 替代任务栏 / 全局快捷键 / 系统与启动 / 关于与更新），设置项改动即时预览生效，点击「确定」保留，点击「取消」或 `Esc` 立即回滚（开机自启切换单独即时生效且回滚时不误弹 UAC）；与启动台面板内调整的底色浓度、图标大小、玻璃材质实时双向同步。

## 下载与使用

- **普通用户（推荐，免装环境）**：前往 [GitHub Releases](https://github.com/chuans13/dock-windows/releases) 下载 `DockWindows-vX.Y.Z-win-x64.zip`（自包含 64 位包，无需安装 .NET 10 运行时），解压到非系统保护目录（如 `D:\Apps\DockWindows\`）后双击 `DockWindows.exe` 运行。首次运行若弹出 Windows SmartScreen 提示，点击「更多信息 → 仍要运行」即可。
- **系统支持**：64 位 Windows 11 及 Windows 10（建议 1903 / 21H2 / 22H2 及以上；Win10 1809 以下自动将亚克力降级为普通毛玻璃）。

## 默认快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Alt + Space` | 呼出 / 关闭启动台大面板 |
| `Alt + D` | 显示 / 隐藏 Dock 栏 |
| `Ctrl + Alt + Shift + T` | 紧急恢复 Windows 原生任务栏 |
| `Esc` | 关闭弹窗、退出多选或取消设置 |

## 便携数据目录

所有配置、缓存图标和异常日志均保存在程序所在目录的 `data/` 下（若程序位于只读目录，自动回退至 `%LOCALAPPDATA%\DockWindows\data`）：

- `data/catalog.json`：分类与应用库清单
- `data/settings.json`：Dock、启动台、避让、替代任务栏、快捷键与系统设置（当前 `settingsVersion = 6`）
- `data/icons/`：提取缓存（`v3` 缓存键）及用户自定义图标 PNG
- `data/crash.log`：运行时异常日志（满 1 MB 自动轮转 `.1`）

## 构建与运行

```powershell
# 构建
dotnet build DockWindows.sln -c Release

# 运行自动化单元测试
dotnet run --project tests\DockWindows.Tests\DockWindows.Tests.csproj -c Release

# 自检启动（不常驻，含栏高锁定、图标占比与居中像素断言）
.\src\DockWindows\bin\Release\net10.0-windows\DockWindows.exe --smoke-test

# 正常启动
.\src\DockWindows\bin\Release\net10.0-windows\DockWindows.exe

# 应急恢复 Windows 原生任务栏（不常驻）
.\src\DockWindows\bin\Release\net10.0-windows\DockWindows.exe --restore-taskbar
```

## 发布新版本（触发用户自动更新）

仓库已包含 `.github/workflows/release.yml`。推送 `v*` 标签后，GitHub Actions 会自动编译打包 `DockWindows-vX.Y.Z-win-x64.zip` 并发布到 GitHub Releases（不含 `data/` 目录），同时优先提取 `CHANGELOG.md` 中对应的 `## vX.Y.Z` 章节作为 Release 说明，其他用户启动或检查更新时即可收到提醒并一键更新：

```powershell
# 例：发布 v1.2.0（提交前同步更新 DockWindows.csproj 与 CHANGELOG.md）
git tag -a v1.2.0 -m "Release v1.2.0"
git push origin v1.2.0
```
