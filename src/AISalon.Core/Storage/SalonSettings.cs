using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AISalon.Core.Storage;

/// <summary>登录与限速规则设置，持久化在数据库同目录的 aisalon-settings.json，修改后保存即生效。</summary>
public sealed class SalonSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _sync = new();

    [JsonIgnore]
    public string? FilePath { get; private set; }

    public bool RequireLogin { get; set; }

    public bool RateLimitEnabled { get; set; } = true;

    public int RateLimitPerMinute { get; set; } = 30;

    public int RateLimitPerHour { get; set; } = 200;

    public static SalonSettings Load(string filePath)
    {
        var settings = new SalonSettings { FilePath = filePath };
        if (!File.Exists(filePath))
        {
            return settings;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<SalonSettings>(File.ReadAllText(filePath), JsonOptions);
            if (loaded is not null)
            {
                settings.RequireLogin = loaded.RequireLogin;
                settings.RateLimitEnabled = loaded.RateLimitEnabled;
                settings.RateLimitPerMinute = Math.Max(0, loaded.RateLimitPerMinute);
                settings.RateLimitPerHour = Math.Max(0, loaded.RateLimitPerHour);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 设置文件损坏时回退默认值，不影响宿主启动。
        }

        return settings;
    }

    public void Save()
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(FilePath))
            {
                return;
            }

            var snapshot = new SalonSettings
            {
                RequireLogin = RequireLogin,
                RateLimitEnabled = RateLimitEnabled,
                RateLimitPerMinute = Math.Max(0, RateLimitPerMinute),
                RateLimitPerHour = Math.Max(0, RateLimitPerHour),
            };
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
        }
    }
}
