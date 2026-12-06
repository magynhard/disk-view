using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskView.Core.Json;

namespace DiskView.Core.Updater;

public sealed class UpdateStateData
{
    [JsonPropertyName("last_update_check_at")]
    public string? LastUpdateCheckAt { get; set; }
}

public sealed class UpdateState
{
    public string Path { get; }

    public UpdateState(string? path = null)
    {
        Path = path ?? DefaultPath();
    }

    public static string DefaultPath()
    {
        var baseDir = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrEmpty(baseDir))
        {
            baseDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        }

        return System.IO.Path.Combine(baseDir, VersionInfo.AppId, "update-check.json");
    }

    public string? LastUpdateCheckAt
    {
        get
        {
            try
            {
                if (!File.Exists(Path))
                {
                    return null;
                }

                var text = File.ReadAllText(Path);
                var data = JsonSerializer.Deserialize(text, DiskViewJsonContext.Default.UpdateStateData);
                return data?.LastUpdateCheckAt;
            }
            catch
            {
                return null;
            }
        }
    }

    public void RecordUpdateCheck(DateTimeOffset? now = null)
    {
        try
        {
            var timestamp = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = $"{Path}.tmp.{Environment.ProcessId}";
            var payload = JsonSerializer.Serialize(new UpdateStateData { LastUpdateCheckAt = timestamp }, DiskViewJsonContext.Default.UpdateStateData);
            File.WriteAllText(tmp, payload + "\n");
            File.Move(tmp, Path, overwrite: true);
        }
        catch
        {
            // Best-effort state persistence.
        }
    }
}
