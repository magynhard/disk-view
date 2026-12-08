using System.Diagnostics;
using System.Text.Json;
using DiskView.Core.Cli;
using DiskView.Core.Updater;
using Xunit;

namespace DiskView.Tests;

public sealed class CliCommandTests
{
    private static void WithTempDir(Action<string> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"disk-view-cli-cmd-{Environment.ProcessId}-{Guid.NewGuid():N}");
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
    public void BuildsSafeShellWrappersForFlatpakAndAppImage()
    {
        var flatpak = CliCommandManager.BuildWrapperContent(RuntimeKind.Flatpak, null);
        Assert.Contains("# Managed by Disk View (flatpak)", flatpak, StringComparison.Ordinal);
        Assert.Contains("exec flatpak run de.magynhard.DiskView \"$@\"", flatpak, StringComparison.Ordinal);

        var trickyPath = "/tmp/my apps/O'Connor/Disk_View-0.5.0-x86_64.AppImage";
        var appImage = CliCommandManager.BuildWrapperContent(RuntimeKind.AppImage, trickyPath);
        Assert.Contains("# Managed by Disk View (appimage)", appImage, StringComparison.Ordinal);
        Assert.Contains("exec '/tmp/my apps/O'\\''Connor/Disk_View-0.5.0-x86_64.AppImage' \"$@\"", appImage, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoInstallsOnStartupForFlatpakAndAppImageAndRespectsOptOutAndConflicts()
    {
        WithTempDir(dir =>
        {
            var userBin = Path.Combine(dir, "user-bin");
            var sysBin = Path.Combine(dir, "sys-bin");
            var optOut = Path.Combine(dir, "config", "cli-command-disabled");
            Directory.CreateDirectory(sysBin);

            // Native does not auto-install on startup
            var nativeMgr = new CliCommandManager(userBin, sysBin, optOut, RuntimeKind.Native, "/usr/bin/disk-view", userBin);
            Assert.False(nativeMgr.SyncOnStartup());
            Assert.False(File.Exists(nativeMgr.UserCommandPath));

            // AppImage auto-installs executable wrapper
            var fakeAppImage = Path.Combine(dir, "Disk_View-0.5.0.AppImage");
            File.WriteAllText(fakeAppImage, "#!/bin/sh\necho disk-appimage \"$*\"\n");
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(fakeAppImage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var appImageMgr = new CliCommandManager(userBin, sysBin, optOut, RuntimeKind.AppImage, fakeAppImage, userBin);
            Assert.True(appImageMgr.SyncOnStartup());
            Assert.True(CliCommandManager.IsManagedWrapper(appImageMgr.UserCommandPath));

            using (var proc = Process.Start(new ProcessStartInfo(appImageMgr.UserCommandPath, "--version") { RedirectStandardOutput = true, UseShellExecute = false })!)
            {
                var stdout = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);
                Assert.Equal("disk-appimage --version", stdout);
            }

            Assert.False(appImageMgr.SyncOnStartup());

            // Switching to Flatpak updates the managed wrapper
            var flatpakMgr = new CliCommandManager(userBin, sysBin, optOut, RuntimeKind.Flatpak, null, userBin);
            Assert.True(flatpakMgr.SyncOnStartup());
            Assert.Contains("exec flatpak run de.magynhard.DiskView \"$@\"", File.ReadAllText(flatpakMgr.UserCommandPath), StringComparison.Ordinal);

            // Removing persists opt-out so startup won't re-create it
            var removed = flatpakMgr.RemoveAll();
            Assert.True(removed.Changed);
            Assert.False(File.Exists(flatpakMgr.UserCommandPath));
            Assert.True(flatpakMgr.AutoInstallDisabled);
            Assert.False(flatpakMgr.SyncOnStartup());

            // System-wide install clears opt-out and removes duplicate user wrapper
            appImageMgr.InstallUser();
            var sysInstalled = appImageMgr.InstallSystem();
            Assert.True(sysInstalled.Changed);
            Assert.False(appImageMgr.AutoInstallDisabled);
            Assert.True(CliCommandManager.IsManagedWrapper(appImageMgr.SystemCommandPath));
            Assert.False(File.Exists(appImageMgr.UserCommandPath));
            Assert.False(appImageMgr.SyncOnStartup());

            // Unmanaged file is never overwritten
            var conflictBin = Path.Combine(dir, "conflict-bin");
            Directory.CreateDirectory(conflictBin);
            var foreign = Path.Combine(conflictBin, CliCommandManager.CommandName);
            File.WriteAllText(foreign, "#!/bin/sh\necho external\n");

            var conflictMgr = new CliCommandManager(conflictBin, sysBin, optOut, RuntimeKind.Flatpak, null, conflictBin);
            Assert.True(conflictMgr.InspectStatus().UserConflict);
            Assert.False(conflictMgr.SyncOnStartup());
            Assert.Throws<CliCommandException>(() => conflictMgr.InstallUser());
            Assert.Equal("#!/bin/sh\necho external\n", File.ReadAllText(foreign));
        });
    }

    [Fact]
    public void SupportsCliCommandFlagWithJsonAndSystemOptions()
    {
        WithTempDir(dir =>
        {
            var userBin = Path.Combine(dir, "user-bin");
            var sysBin = Path.Combine(dir, "sys-bin");
            var optOut = Path.Combine(dir, "config", "cli-command-disabled");
            Directory.CreateDirectory(sysBin);

            var mgr = new CliCommandManager(userBin, sysBin, optOut, RuntimeKind.Flatpak, null, userBin);

            (int Code, string Out, string Err) Run(params string[] args)
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                var code = CliRunner.Run(args, stdout, stderr, cliCommandManager: mgr);
                return (code, stdout.ToString(), stderr.ToString());
            }

            var st0 = Run("--cli-command", "--format=json");
            Assert.Equal(0, st0.Code);
            using (var doc = JsonDocument.Parse(st0.Out))
            {
                Assert.False(doc.RootElement.GetProperty("installed").GetBoolean());
                Assert.Equal("disk-view", doc.RootElement.GetProperty("command").GetString());
            }

            var inst = Run("--cli-command", "--install", "--format=json");
            Assert.Equal(0, inst.Code);
            Assert.True(File.Exists(mgr.UserCommandPath));

            var sys = Run("--cli-command", "--install", "--system", "--format=json");
            Assert.Equal(0, sys.Code);
            Assert.True(File.Exists(mgr.SystemCommandPath));
            Assert.False(File.Exists(mgr.UserCommandPath));

            var rem = Run("--cli-command", "--remove", "--format=json");
            Assert.Equal(0, rem.Code);
            Assert.False(File.Exists(mgr.SystemCommandPath));
            Assert.True(mgr.AutoInstallDisabled);

            Assert.Equal(2, Run("--cli-command", "--install", "--remove").Code);
            Assert.Equal(2, Run("--cli-command", "--system").Code);
            Assert.Equal(2, Run("--install").Code);
            Assert.Equal(2, Run("--cli-command", "--summary").Code);
        });
    }
}
