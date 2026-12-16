using Microsoft.Win32;

namespace CampusNet.Core.Services;

public sealed class AutostartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CampusNet";
    private readonly string _exePath;

    public AutostartService(string exePath)
    {
        _exePath = NormalizePath(exePath);
    }

    private static bool IsValidExePath(string? path)
        => !string.IsNullOrWhiteSpace(path) && path.IndexOfAny(['"', '\r', '\n']) < 0;

    public bool IsInstalled()
    {
        if (!IsValidExePath(_exePath)) return false;
        if (StartupCmdMatchesSelf()) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && MatchesCommand(s, _exePath);
        }
        catch
        {
            return false;
        }
    }

    public void Enable()
    {
        if (!IsValidExePath(_exePath))
            throw new InvalidOperationException("程序路径无效（为空或包含引号/换行符），无法配置开机自启");

        // 优先写 HKCU\...\Run（任务管理器→启动应用原生可见可控，避免受第三方启动目录重定向影响）
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? throw new UnauthorizedAccessException("无法打开注册表 Run 键");
            key.SetValue(ValueName, $"\"{_exePath}\" -background", RegistryValueKind.String);
            // 清理可能残留的旧版启动目录脚本，避免双实例冲突
            try
            {
                var cmdPath = GetStartupCmdPath();
                if (!string.IsNullOrEmpty(cmdPath) && File.Exists(cmdPath)) File.Delete(cmdPath);
            }
            catch { }
            return;
        }
        catch (Exception regEx)
        {
            try
            {
                var cmdPath = GetStartupCmdPath()
                    ?? throw new DirectoryNotFoundException("无法定位 Windows 启动文件夹");
                var escapedExe = _exePath.Replace("%", "%%", StringComparison.Ordinal);
                var content = $"@chcp 65001 >nul\r\n@rem 校园网助手开机自启\r\n@start \"\" \"{escapedExe}\" -background\r\n";
                File.WriteAllText(cmdPath, content, new System.Text.UTF8Encoding(false));
            }
            catch (Exception cmdEx)
            {
                throw new InvalidOperationException(
                    $"写入开机自启失败（注册表：{regEx.Message}；启动目录：{cmdEx.Message}；请确保程序部署在非低完整性目录，勿放在沙箱工作区内直接运行）", regEx);
            }
        }
    }

    public void Disable()
    {
        Exception? firstErr = null;
        try
        {
            var cmdPath = GetStartupCmdPath();
            if (!string.IsNullOrEmpty(cmdPath) && File.Exists(cmdPath)) File.Delete(cmdPath);
        }
        catch (Exception ex) { firstErr = ex; }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) is not null)
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { firstErr ??= ex; }

        if (firstErr is not null) throw firstErr;
    }

    public (bool Installed, string? Error) SetEnabled(bool enable)
    {
        try
        {
            if (enable) Enable();
            else Disable();
            return (IsInstalled(), null);
        }
        catch (Exception ex)
        {
            return (IsInstalled(), ex.Message);
        }
    }

    public static bool MatchesCommand(string? commandLine, string exePath)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(exePath))
            return false;

        var expected = NormalizePath(exePath);
        var trimmed = commandLine.Trim();
        string target;
        if (trimmed.StartsWith('"'))
        {
            var closeIdx = trimmed.IndexOf('"', 1);
            if (closeIdx <= 1) return false;
            target = trimmed[1..closeIdx];
        }
        else
        {
            var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
            target = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
        }

        return string.Equals(NormalizePath(target), expected, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesStartupScript(string? scriptContent, string exePath)
    {
        if (string.IsNullOrWhiteSpace(scriptContent) || string.IsNullOrWhiteSpace(exePath))
            return false;

        var expected = NormalizePath(exePath);
        foreach (var rawLine in scriptContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("::", StringComparison.Ordinal) ||
                line.Equals("rem", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("@rem", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("@rem ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("@rem\t", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("rem\t", StringComparison.OrdinalIgnoreCase))
                continue;

            var idx = 0;
            while (idx < line.Length)
            {
                var q1 = line.IndexOf('"', idx);
                if (q1 < 0) break;
                var q2 = line.IndexOf('"', q1 + 1);
                if (q2 < 0) break;
                var token = line[(q1 + 1)..q2].Replace("%%", "%", StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(token) &&
                    string.Equals(NormalizePath(token), expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                idx = q2 + 1;
            }
        }
        return false;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }

    private static string? GetStartupCmdPath()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, "CampusNet-AutoLogin.cmd");
    }

    private bool StartupCmdMatchesSelf()
    {
        try
        {
            var path = GetStartupCmdPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            return MatchesStartupScript(File.ReadAllText(path), _exePath);
        }
        catch
        {
            return false;
        }
    }
}
