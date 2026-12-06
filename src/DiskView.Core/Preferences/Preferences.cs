using DiskView.Core.Models;

namespace DiskView.Core.Preferences;

public static class UserPreferences
{
    public static string SizeUnitPath(string? configHome = null, bool useEnvDefault = true)
    {
        var effective = configHome ?? (useEnvDefault ? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") : null);
        var root = !string.IsNullOrEmpty(effective) && Path.IsPathRooted(effective)
            ? effective
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(root, "disk-view", "size-unit");
    }

    public static SizeUnit LoadSizeUnit(string? path = null)
    {
        var target = path ?? SizeUnitPath();
        try
        {
            if (!File.Exists(target))
            {
                return SizeUnit.Decimal;
            }

            var content = File.ReadAllText(target).Trim();
            return content == "GiB" ? SizeUnit.Binary : SizeUnit.Decimal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SizeUnit.Decimal;
        }
    }

    public static bool SaveSizeUnit(SizeUnit sizeUnit, string? path = null)
    {
        var target = path ?? SizeUnitPath();
        var directory = Path.GetDirectoryName(target) ?? ".";
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(directory);
            tempPath = Path.Combine(directory, $"size-unit.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, (sizeUnit == SizeUnit.Binary ? "GiB" : "GB") + "\n");
            File.Move(tempPath, target, overwrite: true);
            tempPath = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not save size units: {ex.Message}");
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore cleanup failure.
                }
            }
        }
    }
}
