using DiskView.Core.Models;
using DiskView.Core.Preferences;
using DiskView.Core.Storage;
using Xunit;

namespace DiskView.Tests;

public sealed class PlatformAndPreferencesTests
{
    [Fact]
    public void PlatformPathsMapsNativeAndFlatpakHostPaths()
    {
        Assert.Equal("/proc/self/mountinfo", PlatformPaths.MountInfo(false));
        Assert.Equal("/extendo", PlatformPaths.HostPath("/extendo", false));

        Assert.Equal("/run/host/root/proc/1/mountinfo", PlatformPaths.MountInfo(true));
        Assert.Equal("/run/host/root/", PlatformPaths.HostPath("/", true));
        Assert.Equal("/run/host/root/sys/class/block", PlatformPaths.HostPath("/sys/class/block", true));
        Assert.Equal("/run/host/root/media/My Disk", PlatformPaths.HostPath("/media/My Disk", true));

        Assert.Throws<ArgumentException>(() => PlatformPaths.HostPath("relative", true));
        Assert.Throws<ArgumentException>(() => PlatformPaths.HostPath("/../etc", true));
    }

    [Fact]
    public void PreferencesRoundTripsAndHandlesErrorsSafely()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"disk-view-prefs-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "disk-view", "size-unit");
            Assert.Equal(SizeUnit.Decimal, UserPreferences.LoadSizeUnit(path));
            Assert.False(File.Exists(path));

            Assert.True(UserPreferences.SaveSizeUnit(SizeUnit.Binary, path));
            Assert.Equal(SizeUnit.Binary, UserPreferences.LoadSizeUnit(path));
            Assert.True(UserPreferences.SaveSizeUnit(SizeUnit.Decimal, path));
            Assert.Equal(SizeUnit.Decimal, UserPreferences.LoadSizeUnit(path));
            Assert.Equal(["size-unit"], Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!).Select(p => Path.GetFileName(p)!).ToArray());

            foreach (var invalid in new[] { string.Empty, "unknown", "Binary\0" })
            {
                File.WriteAllText(path, invalid);
                Assert.Equal(SizeUnit.Decimal, UserPreferences.LoadSizeUnit(path));
            }

            File.Delete(path);
            Directory.CreateDirectory(path);
            var previous = Path.Combine(path, "previous");
            File.WriteAllText(previous, "keep");
            Assert.Equal(SizeUnit.Decimal, UserPreferences.LoadSizeUnit(path));
            Assert.False(UserPreferences.SaveSizeUnit(SizeUnit.Binary, path));
            Assert.Equal("keep", File.ReadAllText(previous));
            Assert.Equal(["size-unit"], Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!).Select(p => Path.GetFileName(p)!).ToArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        Assert.Equal("/tmp/app-config/disk-view/size-unit", UserPreferences.SizeUnitPath("/tmp/app-config", useEnvDefault: false));
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "disk-view", "size-unit");
        Assert.Equal(fallback, UserPreferences.SizeUnitPath(null, useEnvDefault: false));
        Assert.Equal(fallback, UserPreferences.SizeUnitPath(string.Empty, useEnvDefault: false));
        Assert.Equal(fallback, UserPreferences.SizeUnitPath("relative", useEnvDefault: false));
    }
}
