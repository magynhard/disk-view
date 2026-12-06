using DiskView.Core.Updater;
using Xunit;

namespace DiskView.Tests;

public sealed class UpdaterTests
{
    private static void WithTempDir(Action<string> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"disk-view-updater-test-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            action(dir);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void ComparesSemanticVersionsAccurately()
    {
        Assert.True(Updater.IsVersionNewer("0.5.1", "0.5.0"));
        Assert.True(Updater.IsVersionNewer("v0.6.0", "0.5.9"));
        Assert.True(Updater.IsVersionNewer("0.10.0", "0.9.9"));
        Assert.True(Updater.IsVersionNewer("1.0.0", "0.9.9"));
        Assert.False(Updater.IsVersionNewer("0.5.0", "0.5.0"));
        Assert.False(Updater.IsVersionNewer("0.4.9", "0.5.0"));
        Assert.False(Updater.IsVersionNewer("0.5.1-rc1", "0.5.1"));
        Assert.True(Updater.IsVersionNewer("0.5.1", "0.5.1-rc1"));
    }

    [Fact]
    public void Enforces24HourCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        Assert.True(Updater.IsCheckDue(null, now));
        Assert.True(Updater.IsCheckDue(string.Empty, now));
        Assert.True(Updater.IsCheckDue("invalid-ts", now));
        Assert.False(Updater.IsCheckDue(now.AddHours(-23).ToString("O"), now));
        Assert.True(Updater.IsCheckDue(now.AddHours(-24).ToString("O"), now));
        Assert.True(Updater.IsCheckDue(now.AddHours(-25).ToString("O"), now));
    }

    [Fact]
    public void ValidatesGitHubHttpsDownloadUrls()
    {
        Assert.True(Updater.IsAllowedDownloadUrl("https://github.com/magynhard/disk-view/releases/download/0.5.0/Disk_View-0.5.0-x86_64.AppImage"));
        Assert.True(Updater.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/foo"));
        Assert.False(Updater.IsAllowedDownloadUrl("http://github.com/magynhard/disk-view/releases/download/0.5.0/a.AppImage"));
        Assert.False(Updater.IsAllowedDownloadUrl("https://evil.example.com/a.AppImage"));
    }

    [Fact]
    public void ParsesGitHubReleaseAndSelectsMatchingAppImageAsset()
    {
        const string json = """
        {
          "tag_name": "0.5.0",
          "draft": false,
          "prerelease": false,
          "html_url": "https://github.com/magynhard/disk-view/releases/tag/0.5.0",
          "body": "- Ported to C# (.NET 10)\n- Preserved Flatpak and AppImage workflows",
          "assets": [
            {
              "name": "Disk_View-0.5.0-x86_64.AppImage",
              "size": 45000000,
              "browser_download_url": "https://github.com/magynhard/disk-view/releases/download/0.5.0/Disk_View-0.5.0-x86_64.AppImage"
            },
            {
              "name": "Disk_View-0.5.0-x86_64.AppImage.sha256",
              "size": 100,
              "browser_download_url": "https://github.com/magynhard/disk-view/releases/download/0.5.0/Disk_View-0.5.0-x86_64.AppImage.sha256"
            },
            {
              "name": "Disk_View-0.5.0-x86_64.flatpak",
              "size": 14000000,
              "browser_download_url": "https://github.com/magynhard/disk-view/releases/download/0.5.0/Disk_View-0.5.0-x86_64.flatpak"
            }
          ]
        }
        """;

        var rel = Updater.ParseGitHubRelease(json, arch: "x86_64");
        Assert.NotNull(rel);
        Assert.Equal("0.5.0", rel.Version);
        Assert.Equal("0.5.0", rel.TagName);
        Assert.Equal("Disk_View-0.5.0-x86_64.AppImage", rel.AssetName);
        Assert.True(rel.CanSelfUpdate);
        Assert.Equal(45_000_000UL, rel.AssetSize);
        Assert.Contains("Ported to C#", rel.Notes);

        var armRel = Updater.ParseGitHubRelease(json, arch: "aarch64");
        Assert.NotNull(armRel);
        Assert.False(armRel.CanSelfUpdate);

        Assert.Null(Updater.ParseGitHubRelease(json.Replace("\"prerelease\": false", "\"prerelease\": true"), arch: "x86_64"));
    }

    [Fact]
    public void DetectsRuntimeAndSoftwareCenterInFlatpakMode()
    {
        WithTempDir(dir =>
        {
            var fakeAppImage = Path.Combine(dir, "Disk_View-0.5.0-x86_64.AppImage");
            File.WriteAllText(fakeAppImage, "appimage-v1");

            Assert.Equal(RuntimeKind.AppImage, Updater.DetectRuntime(appImageEnv: fakeAppImage, sandboxed: false));
            Assert.Equal(RuntimeKind.Native, Updater.DetectRuntime(appImageEnv: string.Empty, sandboxed: false));
            Assert.Equal(RuntimeKind.Flatpak, Updater.DetectRuntime(appImageEnv: fakeAppImage, sandboxed: true));

            var fakeHost = Path.Combine(dir, "host-root");
            var usrBin = Path.Combine(fakeHost, "usr", "bin");
            Directory.CreateDirectory(usrBin);
            var gs = Path.Combine(usrBin, "gnome-software");
            File.WriteAllText(gs, "#!/bin/sh\n");
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(gs, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            var sc = Updater.DetectSoftwareCenter(sandboxed: true, hostSpawn: true, hostRootPrefix: fakeHost);
            Assert.NotNull(sc);
            Assert.Equal("GNOME Software", sc.Name);
            Assert.Equal(["flatpak-spawn", "--host", "gnome-software", "--details=de.magynhard.DiskView"], sc.Command);
        });
    }

    [Fact]
    public void VerifiesSha256AndAtomicallyReplacesAppImage()
    {
        WithTempDir(dir =>
        {
            var target = Path.Combine(dir, "Disk_View-0.5.0-x86_64.AppImage");
            File.WriteAllText(target, "old-appimage-binary");
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            const string newBytes = "new-appimage-binary-0.5.1";
            var src = Path.Combine(dir, "release-src.AppImage");
            File.WriteAllText(src, newBytes);
            var goodSha = Updater.ComputeSha256(src);

            var rel = new UpdateReleaseInfo(
                "0.5.1",
                "0.5.1",
                "https://github.com/magynhard/disk-view/releases/tag/0.5.1",
                "New release",
                "Disk_View-0.5.1-x86_64.AppImage",
                "https://github.com/magynhard/disk-view/releases/download/0.5.1/Disk_View-0.5.1-x86_64.AppImage",
                "https://github.com/magynhard/disk-view/releases/download/0.5.1/Disk_View-0.5.1-x86_64.AppImage.sha256",
                (ulong)newBytes.Length);

            var ex = Assert.Throws<UpdateException>(() =>
                Updater.InstallAppImageUpdate(
                    rel,
                    target,
                    textFetcher: _ => $"{goodSha}  Disk_View-0.5.1-x86_64.AppImage\n",
                    downloader: (_, dest) => File.WriteAllText(dest, "corrupted-bytes")));
            Assert.Contains("SHA-256", ex.Message);
            Assert.Equal("old-appimage-binary", File.ReadAllText(target));

            var stages = new List<string>();
            var updated = Updater.InstallAppImageUpdate(
                rel,
                target,
                onProgress: prog => stages.Add(prog.Stage),
                textFetcher: _ => $"{goodSha}  Disk_View-0.5.1-x86_64.AppImage\n",
                downloader: (_, dest) => File.WriteAllText(dest, newBytes));

            Assert.Equal(Path.GetFullPath(target), updated);
            Assert.Equal(newBytes, File.ReadAllText(target));
            Assert.Contains("downloading", stages);
            Assert.Contains("verifying", stages);
            Assert.Contains("installing", stages);
            Assert.Contains("done", stages);
        });
    }

    [Fact]
    public void PersistsLastUpdateCheckAtInUpdateState()
    {
        WithTempDir(dir =>
        {
            var statePath = Path.Combine(dir, "update-check.json");
            var state = new UpdateState(statePath);
            Assert.Null(state.LastUpdateCheckAt);

            var now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
            state.RecordUpdateCheck(now);
            Assert.Equal("2026-12-05T09:00:00Z", state.LastUpdateCheckAt);

            var reloaded = new UpdateState(statePath);
            Assert.Equal("2026-12-05T09:00:00Z", reloaded.LastUpdateCheckAt);
        });
    }
}
