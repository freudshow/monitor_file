using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FileMonitor.Services;

/// <summary>
/// 连接参数的持久化配置。保存在程序目录下的 monitor.config.json，
/// 密码用当前 Windows 用户的 DPAPI 加密后再存，避免明文落盘。
/// </summary>
public sealed class AppSettings
{
    public string Host { get; set; } = "192.168.1.100";

    public string Port { get; set; } = "22";

    public string UserName { get; set; } = "root";

    /// <summary>密码密文（Base64，DPAPI 加密）。仅 Windows 下可解密。</summary>
    public string PasswordProtected { get; set; } = string.Empty;

    public string RemotePath { get; set; } = "/tmp/port-monitor/traffic.log";

    public bool AutoScroll { get; set; } = true;

    public bool AutoWrap { get; set; } = true;

    private static string ConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "monitor.config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>读取配置；文件不存在或损坏时返回默认值。</summary>
    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings ?? new AppSettings();
        }
        catch
        {
            // 配置损坏不应阻止程序启动
            return new AppSettings();
        }
    }

    /// <summary>写回配置文件；写入失败时忽略，不影响使用。</summary>
    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));
        }
        catch
        {
            // 配置无法写入时保持程序可用
        }
    }

    /// <summary>加密密码；非 Windows 平台或失败时返回空串。</summary>
    public static string ProtectPassword(string plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return string.Empty;
        }

        if (!OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            var bytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>解密密码；失败时返回空串。</summary>
    public static string UnprotectPassword(string protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64) || !OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(protectedBase64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }
}
