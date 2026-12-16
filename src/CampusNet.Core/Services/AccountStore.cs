using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed class AccountStore
{
    private static readonly Dictionary<string, string> CarrierMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["校园网"] = "", ["campus"] = "",
        ["联通"] = "@unicom", ["unicom"] = "@unicom", ["中国联通"] = "@unicom",
        ["移动"] = "@cmcc", ["cmcc"] = "@cmcc", ["中国移动"] = "@cmcc",
        ["电信"] = "@telecom", ["telecom"] = "@telecom", ["中国电信"] = "@telecom"
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static AccountStore()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly object _gate = new();
    private List<Account> _lastOk = [];
    private byte[]? _lastRawBytes;
    private string? _lastWarning;

    public string FilePath { get; }

    public AccountStore(string filePath)
    {
        FilePath = filePath;
    }

    public (IReadOnlyList<Account> Accounts, string? Error) Load()
    {
        lock (_gate)
        {
            try
            {
                var raw = File.ReadAllBytes(FilePath);
                if (_lastRawBytes is not null && _lastOk.Count > 0 && raw.AsSpan().SequenceEqual(_lastRawBytes))
                {
                    return (CloneList(_lastOk), _lastWarning);
                }

                var (parsed, hadPlaintext, hasMalformed, warnings, preservedRaw) = ParseBytes(raw);
                if (parsed.Count == 0)
                {
                    if (_lastOk.Count > 0)
                        return (CloneList(_lastOk), "accounts.txt 这次没读出任何账号（可能正在保存中），沿用上一次的表");
                    return ([], warnings.Count > 0 ? string.Join("；", warnings) : "accounts.txt 里没有任何可用账号");
                }

                byte[]? rawForCache = raw;
                if (hadPlaintext)
                {
                    if (hasMalformed)
                    {
                        warnings.Add("检测到格式异常行，已跳过明文密码自动加密，请先修正异常行后保存");
                    }
                    else
                    {
                        try
                        {
                            WriteFileLocked(parsed, preservedRaw);
                            rawForCache = File.ReadAllBytes(FilePath);
                        }
                        catch (Exception ex)
                        {
                            rawForCache = null;
                            warnings.Add($"明文密码自动加密写回失败（下次读取将重试）：{ex.Message}");
                        }
                    }
                }

                _lastOk = parsed;
                _lastRawBytes = rawForCache;
                var warnMsg = warnings.Count > 0 ? string.Join("；", warnings) : null;
                _lastWarning = warnMsg;
                return (CloneList(parsed), warnMsg);
            }
            catch (Exception ex)
            {
                if (_lastOk.Count > 0)
                    return (CloneList(_lastOk), ex.Message);
                return ([], ex.Message);
            }
        }
    }

    public static IReadOnlyList<string> ValidateForSave(IEnumerable<Account> accounts)
    {
        var errors = new List<string>();
        var idx = 0;
        foreach (var a in accounts)
        {
            idx++;
            if (ContainsDelimiterOrNewline(a.ID) ||
                ContainsDelimiterOrNewline(a.Carrier) ||
                ContainsDelimiterOrNewline(a.Password) ||
                ContainsDelimiterOrNewline(a.Name))
            {
                errors.Add($"第 {idx} 个账号（{(string.IsNullOrWhiteSpace(a.Name) ? a.ID : a.Name)}）包含非法分隔符「|」或换行符");
            }
        }
        return errors;
    }

    private static bool ContainsDelimiterOrNewline(string? value)
        => !string.IsNullOrEmpty(value) && value.IndexOfAny(['|', '\r', '\n']) >= 0;

    private static List<Account> CloneList(List<Account> source)
        => source.Select(a => a.Clone()).ToList();

    private static string SanitizeField(string? value)
        => (value ?? "").Replace("\r", "").Replace("\n", "").Trim();

    private static string SanitizePassword(string? value)
        => (value ?? "").Replace("\r", "").Replace("\n", "");

    public void Save(IEnumerable<Account> accounts)
    {
        var list = accounts.ToList();
        var errors = ValidateForSave(list);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("；", errors));

        var preservedRaw = new List<string?>(list.Count);
        foreach (var a in list)
        {
            if (string.IsNullOrEmpty(a.Password) &&
                !string.IsNullOrEmpty(a.PreservedCiphertext) &&
                PasswordProtector.IsProtected(a.PreservedCiphertext) &&
                !ContainsDelimiterOrNewline(a.PreservedCiphertext))
            {
                preservedRaw.Add(a.PreservedCiphertext.Trim());
            }
            else
            {
                preservedRaw.Add(null);
            }
        }

        lock (_gate)
        {
            WriteFileLocked(list, preservedRaw);

            try
            {
                var raw = File.ReadAllBytes(FilePath);
                var (reloaded, _, _, warnings, _) = ParseBytes(raw);
                _lastOk = reloaded.Count > 0 ? reloaded : [];
                _lastRawBytes = raw;
                _lastWarning = warnings.Count > 0 ? string.Join("；", warnings) : null;
            }
            catch
            {
                _lastRawBytes = null;
            }
        }
    }

    private void WriteFileLocked(IEnumerable<Account> accounts, IReadOnlyList<string?>? preservedRawPasswords = null)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.AppendLine("# ============================================");
        sb.AppendLine("#  校园网自动登录 —— 账号密码表");
        sb.AppendLine("#  一行一个账号：学号|运营商|密码|名字(可选)（密码中不能包含 | 或换行符）");
        sb.AppendLine("#  运营商：校园网 / 中国联通 / 中国移动 / 中国电信");
        sb.AppendLine("#  密码已使用当前 Windows 账户 DPAPI 加密存储（dpapi: 前缀）；手工填入明文后下次读取将自动加密");
        sb.AppendLine("#  第 1 行是主账号，后面是备选；# 开头为注释");
        sb.AppendLine("# ============================================");
        var idx = 0;
        var itemIdx = 0;
        foreach (var a in accounts)
        {
            var curIdx = itemIdx++;
            idx++;
            var id = SanitizeField(a.ID);
            if (string.IsNullOrEmpty(id)) continue;
            var carrier = string.IsNullOrWhiteSpace(a.Carrier) ? "校园网" : SanitizeField(a.Carrier);
            var name = string.IsNullOrWhiteSpace(a.Name) ? $"账号{idx}" : SanitizeField(a.Name);
            var pwd = SanitizePassword(a.Password);
            string storedPwd;
            if (!string.IsNullOrEmpty(pwd))
            {
                storedPwd = PasswordProtector.Protect(pwd);
            }
            else if (preservedRawPasswords is not null &&
                     curIdx < preservedRawPasswords.Count &&
                     !string.IsNullOrEmpty(preservedRawPasswords[curIdx]))
            {
                storedPwd = preservedRawPasswords[curIdx]!;
            }
            else
            {
                storedPwd = "";
            }
            sb.AppendLine($"{id}|{carrier}|{storedPwd}|{name}");
        }

        var content = sb.ToString();
        AppConfig.AtomicWriteText(FilePath, content, Utf8NoBom, TryRestrictFileAcl);
    }

    private static void TryRestrictFileAcl(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid is null) return;

            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            FileSystemAclExtensions.SetAccessControl(new FileInfo(path), security);
        }
        catch
        {
            // 部分文件系统不支持 NTFS ACL，忽略以免影响保存
        }
    }

    private static (List<Account> Accounts, bool HadPlaintextPasswords, bool HasMalformedLines, List<string> Warnings, List<string?> PreservedRawPasswords) ParseBytes(byte[] raw)
    {
        var text = DecodeBytes(raw);
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("accounts.txt 为空或不可读");

        var list = new List<Account>();
        var warnings = new List<string>();
        var preservedRaw = new List<string?>();
        var hadPlaintext = false;
        var hasMalformed = false;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNo = i + 1;
            var rawLine = lines[i].TrimEnd('\r').TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#')) continue;

            var parts = rawLine.Split('|');
            if (parts.Length < 3 || parts.Length > 4)
            {
                hasMalformed = true;
                warnings.Add($"第 {lineNo} 行格式无效（应为 3 或 4 个以「|」分隔的字段，已跳过；密码中不能包含「|」）");
                continue;
            }

            var id = parts[0].Trim();
            if (string.IsNullOrEmpty(id))
            {
                hasMalformed = true;
                warnings.Add($"第 {lineNo} 行学号为空，已跳过");
                continue;
            }

            var carrier = parts[1].Trim();
            if (string.IsNullOrEmpty(carrier)) carrier = "校园网";

            var rawPwd = parts[2];
            var name = parts.Length == 4 ? parts[3].Trim() : "";
            if (string.IsNullOrEmpty(name)) name = $"账号{list.Count + 1}";

            string pwd;
            string? preserved = null;
            if (string.IsNullOrEmpty(rawPwd))
            {
                pwd = "";
            }
            else if (PasswordProtector.IsProtected(rawPwd))
            {
                if (!PasswordProtector.TryUnprotect(rawPwd, out pwd))
                {
                    pwd = "";
                    preserved = rawPwd.Trim();
                    warnings.Add($"第 {lineNo} 行账号「{name}」密码无法在本机解密（可能来自其他电脑或重装系统），请重新输入密码");
                }
            }
            else
            {
                pwd = rawPwd;
                hadPlaintext = true;
            }

            var suffix = CarrierMap.TryGetValue(carrier, out var mapped) ? mapped : "";
            var full = id.Contains('@') ? id : id + suffix;

            list.Add(new Account
            {
                LineNo = lineNo,
                Name = name,
                ID = id,
                Carrier = carrier,
                Full = full,
                Password = pwd,
                PreservedCiphertext = preserved
            });
            preservedRaw.Add(preserved);
        }
        return (list, hadPlaintext, hasMalformed, warnings, preservedRaw);
    }

    private static string DecodeBytes(byte[] raw)
    {
        if (raw.Length == 0) return "";
        ReadOnlySpan<byte> span = raw;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        else if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
            return Encoding.Unicode.GetString(span[2..]);
        else if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(span[2..]);

        try
        {
            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return Encoding.GetEncoding("GBK").GetString(span);
            }
            catch
            {
                return Encoding.UTF8.GetString(span);
            }
        }
    }
}
