using System.Text.Json;
using DiskView.Core;
using DiskView.Core.Cli;
using DiskView.Core.Models;
using DiskView.Core.Updater;
using Xunit;

namespace DiskView.Tests;

public sealed class CliTests
{
    private static Inventory SampleInventory()
    {
        var efi = new Disk(
            "/dev/nvme0n1p1",
            ["/boot/efi"],
            "vfat",
            536_870_912UL,
            DeviceId: "259:1",
            Metadata: new BlockMetadata("vfat", "EFI", "EFI System", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"));
        var msr = new Disk(
            "/dev/nvme0n1p2",
            [],
            string.Empty,
            16_777_216UL,
            DiskState.NotMounted,
            "259:2",
            Metadata: new BlockMetadata(PartitionName: "Microsoft reserved partition", PartitionType: "e3c9e316-0b5c-4db8-817d-f92df00215ae"));
        var root = new Disk(
            "/dev/nvme0n1p3",
            ["/", "/var/home"],
            "ext4",
            1_000_000_000_000UL,
            DeviceId: "259:3",
            Metadata: new BlockMetadata("ext4", "LinuxRoot"));
        var swap = new Disk(
            "/dev/nvme0n1p4",
            [],
            "swap",
            8_589_934_592UL,
            DiskState.Swap,
            "259:4",
            Metadata: new BlockMetadata("swap"));
        var nvme = new Drive("nvme0n1", "Samsung SSD 990 PRO", 1_024_000_000_000UL, [efi, msr, root, swap], true, false, "NVMe");

        var usbDisk = new Disk(
            "/dev/sdb",
            [],
            "ntfs3",
            64_000_000_000UL,
            DiskState.NotMounted,
            "8:16",
            Metadata: new BlockMetadata("ntfs3", "BackupUSB"));
        var usb = new Drive("sdb", "SanDisk Ultra", 64_000_000_000UL, [usbDisk], false, true, "USB");

        var nas = new Disk("//nas.local/media", ["/mnt/media"], "cifs");
        return new Inventory([nvme, usb], [nas]);
    }

    private static (Usage?, string?) SampleUsageLoader(Disk disk) => disk.Source switch
    {
        "/dev/nvme0n1p1" => (new Usage(536_870_912UL, 486_870_912UL, 486_870_912UL), null),
        "/dev/nvme0n1p3" => (new Usage(1_000_000_000_000UL, 600_000_000_000UL, 550_000_000_000UL), null),
        "//nas.local/media" => (new Usage(4_000_000_000_000UL, 2_800_000_000_000UL, 2_800_000_000_000UL), null),
        _ => (null, null),
    };

    [Fact]
    public void PrintsHelpAndVersion()
    {
        var output = new StringWriter();
        var err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--help"], output, err));
        Assert.Contains("--summary", output.ToString());
        Assert.Contains("--details", output.ToString());
        Assert.Contains("--units=gb|gib", output.ToString());
        Assert.Contains("--check-update", output.ToString());
        Assert.Contains("--self-update", output.ToString());
        Assert.Empty(err.ToString());

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--version"], output, err));
        Assert.Equal(VersionInfo.Version, output.ToString().Trim());
        Assert.Empty(err.ToString());
    }

    [Fact]
    public void PrintsPlainTextSummaryAndDetailsWithGbAndGib()
    {
        var output = new StringWriter();
        var err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--summary"], output, err, SampleInventory, SampleUsageLoader));
        Assert.Empty(err.ToString());
        var text = output.ToString();
        Assert.Contains("Disk View — Summary", text);
        Assert.Contains("nvme0n1 · Samsung SSD 990 PRO · SSD · NVMe", text);
        Assert.Contains("Capacity: 1.0 TB", text);
        Assert.Contains("Filesystems: FAT, ext4, swap", text);
        Assert.Contains("sdb · SanDisk Ultra · USB", text);
        Assert.Contains("Not mounted · usage unavailable", text);
        Assert.Contains("Other filesystems / Network", text);
        Assert.Contains("//nas.local/media · /mnt/media · cifs", text);

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--details", "--units=gib"], output, err, SampleInventory, SampleUsageLoader));
        Assert.Empty(err.ToString());
        var details = output.ToString();
        Assert.Contains("Disk View — Detailed report", details);
        Assert.Contains("GiB", details);
        Assert.Contains("nvme0n1p1 · EFI · EFI system partition · /boot/efi", details);
        Assert.Contains("Role: EFI system partition", details);
        Assert.Contains("Reserved partition · no filesystem", details);
        Assert.Contains("Mount points: /, /var/home", details);
        Assert.Contains("State: Swap (active)", details);
        Assert.Contains("Label: BackupUSB", details);
    }

    [Fact]
    public void PrintsJsonForSummaryAndDetails()
    {
        var output = new StringWriter();
        var err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--summary", "--format=json"], output, err, SampleInventory, SampleUsageLoader));
        Assert.Empty(err.ToString());
        using (var doc = JsonDocument.Parse(output.ToString()))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
            Assert.Equal("summary", root.GetProperty("report").GetString());
            var drives = root.GetProperty("drives");
            Assert.Equal(2, drives.GetArrayLength());
            Assert.Equal("nvme0n1", drives[0].GetProperty("name").GetString());
            Assert.Equal(1_024_000_000_000L, drives[0].GetProperty("capacity_bytes").GetInt64());
            Assert.Equal(400_050_000_000L, drives[0].GetProperty("summary").GetProperty("used_bytes").GetInt64());
            Assert.Equal(50_000_000_000L, drives[0].GetProperty("summary").GetProperty("reserved_bytes").GetInt64());
            Assert.False(drives[0].GetProperty("summary").GetProperty("complete").GetBoolean());
            Assert.False(drives[0].TryGetProperty("partitions", out _));
            Assert.Equal(1, root.GetProperty("other_filesystems").GetArrayLength());
            Assert.Equal(30.0, root.GetProperty("other_filesystems")[0].GetProperty("usage").GetProperty("used_percent").GetDouble());
        }

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--details", "--format=json"], output, err, SampleInventory, SampleUsageLoader));
        Assert.Empty(err.ToString());
        using (var doc = JsonDocument.Parse(output.ToString()))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
            Assert.Equal("details", root.GetProperty("report").GetString());
            var parts = root.GetProperty("drives")[0].GetProperty("partitions");
            Assert.Equal(4, parts.GetArrayLength());
            Assert.Equal("efi_system", parts[0].GetProperty("role").GetString());
            Assert.Equal("mounted", parts[0].GetProperty("state").GetString());
            Assert.Equal("microsoft_reserved", parts[1].GetProperty("role").GetString());
            Assert.Equal("reserved", parts[1].GetProperty("state").GetString());
            Assert.False(parts[1].GetProperty("measurable").GetBoolean());
            Assert.Equal(["/", "/var/home"], parts[2].GetProperty("mount_points").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Equal(50_000_000_000L, parts[2].GetProperty("usage").GetProperty("reserved_bytes").GetInt64());
            Assert.Equal("swap", parts[3].GetProperty("state").GetString());
        }
    }

    [Fact]
    public void HandlesEmptyInventoriesAndScanFailures()
    {
        var output = new StringWriter();
        var err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--summary"], output, err, () => new Inventory([], [])));
        Assert.Contains("No drives detected", output.ToString());
        Assert.Empty(err.ToString());

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(1, CliRunner.Run(["--details"], output, err, () => throw new UnauthorizedAccessException("Permission denied")));
        Assert.Contains("Could not produce the disk report", err.ToString());
    }

    [Fact]
    public void HandlesUpdateCommandsAndInvalidCombinations()
    {
        var rel = new UpdateReleaseInfo(
            "0.6.0",
            "0.6.0",
            "https://github.com/magynhard/disk-view/releases/tag/0.6.0",
            "Improvements",
            "Disk_View-0.6.0-x86_64.AppImage",
            "https://github.com/magynhard/disk-view/releases/download/0.6.0/Disk_View-0.6.0-x86_64.AppImage",
            "https://github.com/magynhard/disk-view/releases/download/0.6.0/Disk_View-0.6.0-x86_64.AppImage.sha256",
            12_000_000UL);
        UpdateCheckResult Checker() => new("0.5.0", true, rel, RuntimeKind.AppImage, "/tmp/Disk_View.AppImage");

        var output = new StringWriter();
        var err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--check-update"], output, err, updateChecker: Checker));
        Assert.Contains("0.5.0 -> 0.6.0", output.ToString());
        Assert.Contains("--self-update --yes", output.ToString());
        Assert.Empty(err.ToString());

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--check-update", "--format=json"], output, err, updateChecker: Checker));
        using (var doc = JsonDocument.Parse(output.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("update_available").GetBoolean());
            Assert.Equal("0.6.0", doc.RootElement.GetProperty("latest_version").GetString());
            Assert.True(doc.RootElement.GetProperty("can_self_update").GetBoolean());
        }

        var installed = false;
        string Installer(UpdateReleaseInfo _, string target, Action<UpdateProgress> onProg)
        {
            installed = true;
            onProg(new UpdateProgress("done", 1.0, "Updated."));
            return target;
        }

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(2, CliRunner.Run(["--self-update"], output, err, updateChecker: Checker, updateInstaller: Installer));
        Assert.False(installed);
        Assert.Contains("--yes", err.ToString());

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(0, CliRunner.Run(["--self-update", "--yes", "--format=json"], output, err, updateChecker: Checker, updateInstaller: Installer));
        Assert.True(installed);
        using (var doc = JsonDocument.Parse(output.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("updated").GetBoolean());
            Assert.Equal("0.6.0", doc.RootElement.GetProperty("new_version").GetString());
        }

        output = new StringWriter();
        err = new StringWriter();
        Assert.Equal(1, CliRunner.Run(
            ["--self-update", "--yes"],
            output,
            err,
            updateChecker: () => new UpdateCheckResult("0.5.0", true, rel with { AssetName = null, AssetUrl = null, Sha256Url = null }, RuntimeKind.Flatpak, null)));
        Assert.Contains("flatpak update de.magynhard.DiskView", err.ToString());

        (string[] Args, string Expected)[] invalidCases =
        [
            (["--summary", "--details"], "Choose exactly one"),
            (["--summary", "--check-update"], "cannot be combined"),
            (["--check-update", "--units=gib"], "--units cannot be combined"),
            (["--summary", "--units=tb"], "Expected --units=gb or --units=gib"),
            (["--summary", "--yes"], "--yes"),
            (["--check-update", "--yes"], "--yes"),
            (["--format=json"], "Choose --summary"),
            (["--unknown"], "Unknown option"),
        ];
        foreach (var (args, expected) in invalidCases)
        {
            output = new StringWriter();
            err = new StringWriter();
            Assert.Equal(2, CliRunner.Run(args, output, err));
            Assert.Contains(expected, err.ToString());
        }
    }
}
