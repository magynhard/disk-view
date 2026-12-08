using DiskView;
using DiskView.Core.Cli;
using DiskView.Core.Models;
using DiskView.Core.Updater;

namespace DiskView.SmokeTests;

public static class Program
{
    public static int Main()
    {
        var tempConfig = Path.Combine(Path.GetTempPath(), $"disk-view-smoke-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempConfig);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", tempConfig);
        try
        {
            return RunUiSmoke(tempConfig);
        }
        finally
        {
            if (Directory.Exists(tempConfig))
            {
                Directory.Delete(tempConfig, recursive: true);
            }
        }
    }

    private static int RunUiSmoke(string tempDir)
    {
        var efi = new Disk("/dev/nvme0n1p1", ["/boot/efi"], "vfat", 536_870_912UL, DeviceId: "259:1",
            Metadata: new BlockMetadata("vfat", "EFI", "EFI System", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"));
        var root = new Disk("/dev/nvme0n1p2", ["/"], "ext4", 1_000_000_000_000UL, DeviceId: "259:2",
            Metadata: new BlockMetadata("ext4", "LinuxRoot"));
        var nvme = new Drive("nvme0n1", "Samsung SSD 990 PRO", 1_024_000_000_000UL, [efi, root], true, false, "NVMe");
        var nas = new Disk("//nas.local/media", ["/mnt/media"], "cifs");
        var inventory = new Inventory([nvme], [nas]);

        var rel = new UpdateReleaseInfo(
            "9.9.9",
            "9.9.9",
            "https://github.com/magynhard/disk-view/releases/tag/9.9.9",
            "Smoke test release notes",
            "Disk_View-9.9.9-x86_64.AppImage",
            "https://github.com/magynhard/disk-view/releases/download/9.9.9/Disk_View-9.9.9-x86_64.AppImage",
            "https://github.com/magynhard/disk-view/releases/download/9.9.9/Disk_View-9.9.9-x86_64.AppImage.sha256",
            45_000_000UL);

        var fakeAppImage = Path.Combine(tempDir, "fake.AppImage");
        var cliCmdMgr = new CliCommandManager(
            userBinDir: Path.Combine(tempDir, "user-bin"),
            systemBinDir: Path.Combine(tempDir, "sys-bin"),
            optOutPath: Path.Combine(tempDir, "cli-command-disabled"),
            runtime: RuntimeKind.AppImage,
            execTarget: fakeAppImage,
            pathEnvOverride: Path.Combine(tempDir, "user-bin"));

        var options = new MainWindowOptions(
            InventoryLoader: () => inventory,
            UsageLoader: (disk, _) => disk.Source switch
            {
                "/dev/nvme0n1p1" => (new Usage(536_870_912UL, 486_870_912UL, 486_870_912UL), null),
                "/dev/nvme0n1p2" => (new Usage(1_000_000_000_000UL, 600_000_000_000UL, 550_000_000_000UL), null),
                "//nas.local/media" => (new Usage(4_000_000_000_000UL, 2_800_000_000_000UL, 2_800_000_000_000UL), null),
                _ => (null, null),
            },
            UpdateState: new UpdateState(Path.Combine(tempDir, "update-check.json")),
            UpdateRuntime: RuntimeKind.AppImage,
            AutoCheckUpdates: false,
            UpdateChecker: _ => new UpdateCheckResult(Metadata.Version, true, rel, RuntimeKind.AppImage, fakeAppImage),
            EnableAutoRefresh: false,
            CliCommandManager: cliCmdMgr);

        var app = new DiskViewApp(options);
        var passed = false;
        string? error = null;

        app.Application.OnActivate += (_, _) =>
        {
            GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, 300, () =>
            {
                try
                {
                    var main = app.ActiveMainWindow ?? throw new InvalidOperationException("MainWindow was not created.");
                    var win = main.Window;

                    // Verify drive expander row exists, expand it, reload, and confirm expansion is preserved.
                    var expander = FindFirst<Adw.ExpanderRow>(win) ?? throw new InvalidOperationException("No Adw.ExpanderRow rendered.");
                    expander.SetExpanded(true);
                    main.Reload();
                    var expanderAfter = FindFirst<Adw.ExpanderRow>(win) ?? throw new InvalidOperationException("No Adw.ExpanderRow after reload.");
                    if (!expanderAfter.GetExpanded())
                    {
                        throw new InvalidOperationException("ExpanderRow expansion was not preserved across Reload().");
                    }

                    // Toggle GiB/GB unit button and verify it works cleanly.
                    var gibButton = FindFirst<Gtk.ToggleButton>(win, b => b.GetLabel() == "GiB")
                        ?? throw new InvalidOperationException("GiB toggle button not found.");
                    gibButton.SetActive(true);

                    // Trigger update check and verify banner appears cleanly.
                    main.TriggerUpdateCheck(manual: false);
                }
                catch (Exception ex)
                {
                    error = ex.ToString();
                    app.Application.Quit();
                    return false;
                }

                GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, 400, () =>
                {
                    try
                    {
                        var main = app.ActiveMainWindow!;
                        var banner = FindFirst<Adw.Banner>(main.Window) ?? throw new InvalidOperationException("Update banner not found.");
                        if (!banner.GetRevealed())
                        {
                            throw new InvalidOperationException("Update banner did not reveal after update check.");
                        }

                        if (!CliCommandManager.IsManagedWrapper(cliCmdMgr.UserCommandPath))
                        {
                            throw new InvalidOperationException("Startup auto-install did not create disk-view CLI command wrapper.");
                        }

                        Console.WriteLine("PASS: DiskView GTK4/libadwaita UI smoke test (drives, expansion preservation, GiB/GB toggle, update banner, CLI command auto-install)");
                        passed = true;
                    }
                    catch (Exception ex)
                    {
                        error = ex.ToString();
                    }
                    finally
                    {
                        app.Application.Quit();
                    }

                    return false;
                });

                return false;
            });
        };

        var rc = app.Run([]);
        if (error is not null)
        {
            Console.Error.WriteLine($"FAIL: {error}");
            return 1;
        }

        return passed && rc == 0 ? 0 : 1;
    }

    private static T? FindFirst<T>(Gtk.Widget root, Func<T, bool>? predicate = null) where T : Gtk.Widget
    {
        if (root is T match && (predicate is null || predicate(match)))
        {
            return match;
        }

        var child = root.GetFirstChild();
        while (child is not null)
        {
            var found = FindFirst(child, predicate);
            if (found is not null)
            {
                return found;
            }

            child = child.GetNextSibling();
        }

        return null;
    }
}
