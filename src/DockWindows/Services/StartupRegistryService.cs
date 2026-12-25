using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using DockWindows.Models;
using Microsoft.Win32;

namespace DockWindows.Services;

public readonly record struct StartupApplyResult(
    bool Success,
    bool CancelledByUser,
    StartupMode ActiveMode,
    string Message);

public sealed class StartupRegistryService
{
    public const string TaskName = "DockWindows_HighPriorityAutoStart";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DockWindows";

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string BuildTaskSchedulerXml(string exePath, string workingDir, string userId)
    {
        string safeExe = SecurityElement.Escape(exePath) ?? exePath;
        string safeWork = SecurityElement.Escape(workingDir) ?? workingDir;
        string safeUser = SecurityElement.Escape(userId) ?? userId;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>{safeUser}</Author>
                <Description>DockWindows 高优先级开机自启动（登录即启、免延迟、高优先级、标准用户权限）</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{safeUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{safeUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{safeExe}</Command>
                  <Arguments>--autostart --high-priority</Arguments>
                  <WorkingDirectory>{safeWork}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public bool IsHighPriorityTaskEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public StartupMode GetActiveMode()
    {
        if (IsHighPriorityTaskEnabled())
        {
            return StartupMode.HighPriority;
        }
        if (IsEnabled())
        {
            return StartupMode.Standard;
        }
        return StartupMode.Disabled;
    }

    public StartupApplyResult ApplyMode(StartupMode mode, string? customExePath = null)
    {
        string? exePath = string.IsNullOrWhiteSpace(customExePath) ? Environment.ProcessPath : customExePath;

        if (mode == StartupMode.Disabled)
        {
            bool regRemoved = SetRegistryRun(false, exePath);
            if (IsHighPriorityTaskEnabled())
            {
                var (exitCode, cancelled) = RunSchtasksElevated($"/Delete /TN \"{TaskName}\" /F");
                if (cancelled)
                {
                    return new StartupApplyResult(false, true, GetActiveMode(), "已取消管理员授权，高优先级启动任务未移除");
                }
                if (exitCode != 0)
                {
                    return new StartupApplyResult(false, false, GetActiveMode(), $"移除计划任务失败（退出码 {exitCode}）");
                }
            }
            if (!regRemoved)
            {
                return new StartupApplyResult(false, false, GetActiveMode(), "移除注册表开机启动项失败，请检查权限");
            }
            return new StartupApplyResult(true, false, StartupMode.Disabled, "已关闭开机启动");
        }

        if (mode == StartupMode.Standard)
        {
            if (IsHighPriorityTaskEnabled())
            {
                var (exitCode, cancelled) = RunSchtasksElevated($"/Delete /TN \"{TaskName}\" /F");
                if (cancelled)
                {
                    return new StartupApplyResult(false, true, GetActiveMode(), "已取消管理员授权，保留高优先级启动");
                }
                if (exitCode != 0)
                {
                    return new StartupApplyResult(false, false, GetActiveMode(), $"移除高优先级任务失败（退出码 {exitCode}）");
                }
            }
            if (!SetRegistryRun(true, exePath))
            {
                return new StartupApplyResult(false, false, GetActiveMode(), "写入注册表开机启动项失败，请检查权限或安全软件拦截");
            }
            return new StartupApplyResult(true, false, StartupMode.Standard, "已启用标准开机启动（当前用户注册表）");
        }

        // HighPriority (Wallpaper Engine style: Task Scheduler LogonTrigger + HighestAvailable + Priority 5)
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new StartupApplyResult(false, false, GetActiveMode(), "无法获取当前可执行文件路径");
        }

        string workingDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        string userId = GetCurrentUserId();
        string xml = BuildTaskSchedulerXml(exePath, workingDir, userId);
        string tempDir = GetUserPrivateTempDirectory();
        string tempXml = Path.Combine(tempDir, $"dockwindows_task_{Guid.NewGuid():N}.xml");

        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            var (exitCode, cancelled) = RunSchtasksElevated($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
            if (cancelled)
            {
                return new StartupApplyResult(false, true, GetActiveMode(), "已取消管理员授权，保留原有启动方式");
            }
            if (exitCode != 0)
            {
                return new StartupApplyResult(false, false, GetActiveMode(), $"计划任务注册失败（退出码 {exitCode}），保留原有启动方式");
            }

            // Remove duplicate Run key so DockWindows only launches once
            SetRegistryRun(false, exePath);
            return new StartupApplyResult(true, false, StartupMode.HighPriority, "已启用高级开机启动（计划任务 · 登录即启 · 免延迟 · 高优先级 · 标准用户权限）");
        }
        catch (Exception ex)
        {
            return new StartupApplyResult(false, false, GetActiveMode(), $"注册计划任务失败：{ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml))
                {
                    File.Delete(tempXml);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        SetRegistryRun(enabled, Environment.ProcessPath);
    }

    private static string GetUserPrivateTempDirectory()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string dir = Path.Combine(localAppData, "DockWindows", "Temp");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }
        catch
        {
            // Fall through to system temp directory.
        }
        return Path.GetTempPath();
    }

    private static string GetCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return string.IsNullOrWhiteSpace(identity.Name)
                ? Environment.UserName
                : identity.Name;
        }
        catch
        {
            return Environment.UserName;
        }
    }

    private static bool SetRegistryRun(bool enabled, string? exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }
                key.SetValue(ValueName, $"\"{exePath}\" --autostart");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (int ExitCode, bool CancelledByUser) RunSchtasksElevated(string arguments)
    {
        try
        {
            bool elevated = IsProcessElevated();
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = !elevated,
                CreateNoWindow = elevated,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (!elevated)
            {
                psi.Verb = "runas";
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (-1, false);
            }
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(); } catch { }
                return (-2, false);
            }
            return (proc.ExitCode, false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (-1, true);
        }
        catch
        {
            return (-1, false);
        }
    }
}
