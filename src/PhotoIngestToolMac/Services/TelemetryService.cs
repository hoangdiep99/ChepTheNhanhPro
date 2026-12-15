using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PhotoIngestTool.Services;

public sealed class TelemetryConfigData
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("fallback_id")]
    public string FallbackId { get; set; } = string.Empty;
}

public sealed class TelemetryPayload
{
    [JsonPropertyName("app_name")]
    public string AppName { get; set; } = TelemetryService.AppName;

    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("event")]
    public string Event { get; set; } = TelemetryService.AllowedEvent;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("os")]
    public string Os { get; set; } = string.Empty;

    [JsonPropertyName("arch")]
    public string Arch { get; set; } = string.Empty;

    [JsonPropertyName("count_val")]
    public int CountVal { get; set; } = 0;
}

/// <summary>
/// Dịch vụ thống kê lượt mở ứng dụng ẩn danh gửi về Cloudflare Analytics Dashboard dùng chung.
/// </summary>
public sealed class TelemetryService
{
    public const string AppName = "ChepTheNhanhPro";
    public const string AllowedEvent = "app_open";
    public const string Salt = "ChepTheNhanhPro::AnonDevice::v1";
    public const string DefaultEndpoint = "https://diprecover-analytics.diephoang1295-801.workers.dev/api/track";
    public const string ToggleLabel = "Gửi thống kê lượt mở app ẩn danh (mã SHA-256, tên máy, OS)";

    private static readonly Lazy<TelemetryService> _instance = new(() => new TelemetryService());
    public static TelemetryService Instance => _instance.Value;

    private readonly string _endpoint;
    private readonly string _configFilePath;
    private readonly Func<string?>? _rawMachineIdOverride;
    private readonly HttpClient _httpClient;
    private readonly object _configLock = new();
    private TelemetryConfigData _config;
    private int _appOpenScheduled = 0;

    public TelemetryService(
        string? endpoint = null,
        string? configFilePath = null,
        Func<string?>? rawMachineIdOverride = null,
        HttpClient? httpClient = null)
    {
        _endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint;
        _configFilePath = string.IsNullOrWhiteSpace(configFilePath) ? GetDefaultConfigPath() : configFilePath;
        _rawMachineIdOverride = rawMachineIdOverride;

        _httpClient = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(3500)
        };
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd("ChepTheNhanhPro-Telemetry/1.0");
        }

        _config = LoadConfig();
    }

    public bool IsEnabled
    {
        get
        {
            lock (_configLock)
            {
                return _config.Enabled;
            }
        }
        set
        {
            lock (_configLock)
            {
                _config.Enabled = value;
                SaveConfig(_config);
            }
        }
    }

    public static string GetDefaultConfigPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        return Path.Combine(appData, AppName, "telemetry_config.json");
    }

    private TelemetryConfigData LoadConfig()
    {
        lock (_configLock)
        {
            try
            {
                if (File.Exists(_configFilePath))
                {
                    string json = File.ReadAllText(_configFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<TelemetryConfigData>(json);
                    if (loaded != null) return loaded;
                }
            }
            catch { }

            var defaults = new TelemetryConfigData { Enabled = true, FallbackId = string.Empty };
            SaveConfig(defaults);
            return defaults;
        }
    }

    private void SaveConfig(TelemetryConfigData cfg)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_configFilePath, json, Encoding.UTF8);
        }
        catch { }
    }

    public string GetAnonymousDeviceId()
    {
        string? rawId = null;

        if (_rawMachineIdOverride != null)
        {
            try { rawId = _rawMachineIdOverride(); } catch { rawId = null; }
        }
        else
        {
            rawId = TryGetPlatformMachineId();
        }

        if (string.IsNullOrWhiteSpace(rawId))
        {
            lock (_configLock)
            {
                if (string.IsNullOrWhiteSpace(_config.FallbackId))
                {
                    _config.FallbackId = Guid.NewGuid().ToString();
                    SaveConfig(_config);
                }
                rawId = _config.FallbackId;
            }
        }

        byte[] inputBytes = Encoding.UTF8.GetBytes($"{Salt}:{rawId.Trim()}");
        byte[] hashBytes = SHA256.HashData(inputBytes);
        return Convert.ToHexString(hashBytes).ToLowerInvariant()[..16];
    }

    private static string? TryGetPlatformMachineId()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "ioreg",
                    Arguments = "-rd1 -c IOPlatformExpertDevice",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (proc != null)
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(1500);
                    var match = Regex.Match(output, @"""IOPlatformUUID""\s*=\s*""([^""]+)""");
                    if (match.Success) return match.Groups[1].Value.Trim();
                }
            }
        }
        catch { }

        return null;
    }

    public static string GetDeviceHostname()
    {
        try
        {
            string host = Dns.GetHostName();
            if (string.IsNullOrWhiteSpace(host)) host = Environment.MachineName;
            return Truncate(host.Trim(), 64);
        }
        catch
        {
            return Truncate(Environment.MachineName ?? string.Empty, 64);
        }
    }

    public static string GetOsLabel()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                try
                {
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "sw_vers",
                        Arguments = "-productVersion",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (proc != null)
                    {
                        string verStr = proc.StandardOutput.ReadToEnd().Trim();
                        proc.WaitForExit(1000);
                        if (!string.IsNullOrWhiteSpace(verStr))
                        {
                            return Truncate($"macOS {verStr}", 32);
                        }
                    }
                }
                catch { }
                return Truncate($"macOS {Environment.OSVersion.Version.Major}", 32);
            }
            return Truncate(RuntimeInformation.OSDescription, 32);
        }
        catch
        {
            return "macOS";
        }
    }

    public static string GetArchLabel()
    {
        return RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "AMD64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => Truncate(RuntimeInformation.OSArchitecture.ToString(), 16)
        };
    }

    public TelemetryPayload BuildPayload(string appVersion)
    {
        return new TelemetryPayload
        {
            AppName = Truncate(AppName, 32),
            DeviceId = GetAnonymousDeviceId(),
            DeviceName = GetDeviceHostname(),
            Event = AllowedEvent,
            Version = Truncate(appVersion ?? string.Empty, 24),
            Os = GetOsLabel(),
            Arch = GetArchLabel(),
            CountVal = 0
        };
    }

    public async Task<bool> TrackEventAsync(string eventName, string appVersion)
    {
        try
        {
            if (!IsEnabled) return false;
            if (!string.Equals(eventName, AllowedEvent, StringComparison.Ordinal)) return false;

            var payload = BuildPayload(appVersion);
            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(3500));
            using var response = await _httpClient.PostAsync(_endpoint, content, cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public void ScheduleAppOpen(string appVersion, int delayMs = 2500)
    {
        if (Interlocked.Exchange(ref _appOpenScheduled, 1) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Math.Max(0, delayMs)).ConfigureAwait(false);
                await TrackEventAsync(AllowedEvent, appVersion).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
