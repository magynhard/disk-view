using DiskView.Core.Models;
using DiskView.Core.Storage;
using Xunit;

namespace DiskView.Tests;

public sealed class DisksTests
{
    [Fact]
    public void UnescapeDecodesOctalWithoutDoubleDecodingLiteralBackslash()
    {
        Assert.Equal("/media/My Disk\\040", Disks.Unescape("/media/My\\040Disk\\134040"));
    }

    [Fact]
    public void ParseMountsHandlesOptionalFieldsAndEscapedNames()
    {
        var mounts = Disks.ParseMounts("30 1 8:2 / /media/My\\040Disk rw shared:1 - ext4 /dev/sda2 rw\ninvalid\n");
        Assert.Equal([new Mount("8:2", "/dev/sda2", "/media/My Disk", "ext4")], mounts);
    }

    [Fact]
    public void MountedDisksGroupsBindMountsAndHidesVirtualAndSnap()
    {
        var mounts = Disks.ParseMounts("""
            1 0 8:2 / / rw - ext4 /dev/sda2 rw
            2 1 8:2 /home /home rw - ext4 /dev/sda2 rw
            3 1 0:1 / /proc rw - proc proc rw
            4 1 7:0 / /snap/example ro - squashfs /dev/loop0 ro
            5 1 0:3 / /media/share rw - cifs //server/share rw
            """);
        var disks = Disks.MountedDisks(mounts);
        Assert.Equal(2, disks.Count);
        Assert.Equal(["/", "/home"], disks[0].Paths);
        Assert.Equal("//server/share", disks[1].Source);
    }

    [Fact]
    public void MountedDisksDeduplicatesDeviceAliases()
    {
        var mounts = new[]
        {
            new Mount("8:2", "/dev/sda2", "/", "ext4"),
            new Mount("8:2", "/dev/disk/by-uuid/example", "/mnt/root", "ext4"),
        };
        var disks = Disks.MountedDisks(mounts);
        Assert.Single(disks);
        Assert.Equal(["/", "/mnt/root"], disks[0].Paths);
    }

    [Fact]
    public void HierarchyGroupsPartitionsAndSortsNumerically()
    {
        var blocks = new[]
        {
            new BlockDevice("sda", "8:0", 1000UL),
            new BlockDevice("sda10", "8:10", 200UL, "sda", 10),
            new BlockDevice("sda2", "8:2", 700UL, "sda", 2),
            new BlockDevice("nvme0n1", "259:0", 2000UL),
            new BlockDevice("nvme0n1p1", "259:1", 1900UL, "nvme0n1", 1),
        };
        var mounted = new[] { new Disk("/dev/disk/by-uuid/example", ["/"], "ext4", DeviceId: "8:2") };
        var inventory = Disks.Hierarchy(blocks, mounted);
        Assert.Equal(["nvme0n1", "sda"], inventory.Drives.Select(d => d.Name).ToArray());
        var sda = inventory.Drives[1];
        Assert.Equal(1000UL, sda.Capacity);
        Assert.True(sda.Partitioned);
        Assert.Equal(["/dev/sda2", "/dev/sda10"], sda.Filesystems.Select(f => f.Source).ToArray());
        Assert.Equal(["/"], sda.Filesystems[0].Paths);
        Assert.Equal(DiskState.NotMounted, sda.Filesystems[1].State);
        Assert.Empty(inventory.OtherFilesystems);
    }

    [Fact]
    public void HierarchyKeepsWholeDiskAndNetworkMountsWithoutDuplicating()
    {
        var blocks = new[] { new BlockDevice("sdb", "8:16", 1000UL) };
        var mounted = new[]
        {
            new Disk("/dev/sdb", ["/data"], "ext4", DeviceId: "8:16"),
            new Disk("server:/share", ["/network"], "nfs", DeviceId: "0:40"),
        };
        var inventory = Disks.Hierarchy(blocks, mounted);
        Assert.Single(inventory.Drives);
        Assert.False(inventory.Drives[0].Partitioned);
        Assert.Single(inventory.Drives[0].Filesystems);
        Assert.Equal(["/data"], inventory.Drives[0].Filesystems[0].Paths);
        Assert.Equal(["server:/share"], inventory.OtherFilesystems.Select(f => f.Source).ToArray());
    }

    [Fact]
    public void HierarchyDistinguishesMappedAndActiveSwap()
    {
        var blocks = new[]
        {
            new BlockDevice("sda", "8:0", 1000UL),
            new BlockDevice("sda1", "8:1", 700UL, "sda", 1, Holders: ["dm-0"]),
            new BlockDevice("sda2", "8:2", 200UL, "sda", 2),
        };
        var swaps = new HashSet<string>(StringComparer.Ordinal) { "/dev/sda2" };
        var inventory = Disks.Hierarchy(blocks, [], swaps);
        Assert.Equal([DiskState.Mapped, DiskState.Swap], inventory.Drives[0].Filesystems.Select(f => f.State).ToArray());
        Assert.Equal(["dm-0"], inventory.Drives[0].Filesystems[0].EffectiveHolders);
    }

    [Fact]
    public void SummaryCalculatesPhysicalCapacityPercentage()
    {
        var drive = new Drive("sda", string.Empty, 1000UL,
            [
                new Disk("/dev/sda1", ["/"], "ext4", 500UL),
                new Disk("/dev/sda2", ["/home"], "ext4", 400UL),
            ],
            true);
        var summary = Summary.ForDrive(drive, [new Usage(500UL, 200UL, 180UL), new Usage(400UL, 200UL, 190UL)]);
        Assert.Equal(500UL, summary.Used);
        Assert.Equal(370UL, summary.Available);
        Assert.Equal(30UL, summary.Reserved);
        Assert.Equal(0.5, summary.Fraction);
        Assert.True(summary.IsComplete);
    }

    [Fact]
    public void SummaryReportsIncompleteUsageForUnmountedPartitions()
    {
        var drive = new Drive("sda", string.Empty, 1000UL,
            [
                new Disk("/dev/sda1", ["/"], "ext4", 500UL),
                new Disk("/dev/sda2", [], string.Empty, 400UL),
            ],
            true);
        var summary = Summary.ForDrive(drive, [new Usage(500UL, 200UL, 180UL), null]);
        Assert.False(summary.IsComplete);
        Assert.Equal(1, summary.KnownCount);
        Assert.Equal(2, summary.FilesystemCount);
        Assert.Equal(300UL, summary.Used);
        Assert.Equal(180UL, summary.Available);
    }

    [Fact]
    public void SummaryExcludesMultiDevicePoolLargerThanPartition()
    {
        var drive = new Drive("sda", string.Empty, 1000UL, [new Disk("/dev/sda1", ["/"], "btrfs", 900UL)], true);
        var summary = Summary.ForDrive(drive, [new Usage(2000UL, 500UL, 500UL)]);
        Assert.Equal(0, summary.KnownCount);
        Assert.Equal(0UL, summary.Used);
        Assert.False(summary.IsComplete);
    }

    [Fact]
    public void UsageDistinguishesOccupiedAvailableAndReserved()
    {
        var usage = new Usage(1000UL, 400UL, 350UL);
        Assert.Equal(600UL, usage.Used);
        Assert.Equal(50UL, usage.Reserved);
        Assert.Equal(0.6, usage.Fraction);

        Assert.Equal(0.0, new Usage(0UL, 0UL, 0UL).Fraction);
        var inconsistent = new Usage(100UL, 200UL, 300UL);
        Assert.Equal(0UL, inconsistent.Used);
        Assert.Equal(0UL, inconsistent.Reserved);
    }

    [Fact]
    public void FormatBytesSupportsBinaryAndDecimalUnits()
    {
        Assert.Equal("0 B", ByteFormatter.FormatBytes(0UL));
        Assert.Equal("1.5 KiB", ByteFormatter.FormatBytes(1536UL));
        Assert.Equal("1.0 TiB", ByteFormatter.FormatBytes(1_099_511_627_776UL));

        Assert.Equal("1.0 GB", ByteFormatter.FormatBytes(1_000_000_000UL, SizeUnit.Decimal));
        Assert.Equal("1.0 TB", ByteFormatter.FormatBytes(1_000_000_000_000UL, SizeUnit.Decimal));
        Assert.Equal("931.3 GiB", ByteFormatter.FormatBytes(1_000_000_000_000UL, SizeUnit.Binary));

        Assert.Equal("0 B", ByteFormatter.FormatBytes(0UL, SizeUnit.Decimal));
        Assert.Equal("999 B", ByteFormatter.FormatBytes(999UL, SizeUnit.Decimal));
        Assert.Equal("1.0 kB", ByteFormatter.FormatBytes(1000UL, SizeUnit.Decimal));
        Assert.Equal("1000 B", ByteFormatter.FormatBytes(1000UL, SizeUnit.Binary));
        Assert.Equal("1.0 KiB", ByteFormatter.FormatBytes(1024UL, SizeUnit.Binary));
        Assert.Equal("18.4 EB", ByteFormatter.FormatBytes(ulong.MaxValue, SizeUnit.Decimal));
        Assert.Equal("16.0 EiB", ByteFormatter.FormatBytes(ulong.MaxValue, SizeUnit.Binary));
    }

    [Fact]
    public void DriveConnectionsAndMediaDescriptionsMatchRules()
    {
        var usbMeta = BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "usb", ["ID_TYPE"] = "disk" });
        var usbDrive = Disks.Hierarchy([new BlockDevice("sdd", "8:48", 1000UL, Metadata: usbMeta, Rotational: true)], []).Drives[0];
        Assert.Equal("USB", usbDrive.Connection);
        Assert.Equal("USB", usbDrive.MediaDescription);

        var bridgeMeta = BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "usb", ["ID_ATA_SATA"] = "1" });
        Assert.Equal("USB", bridgeMeta.Connection);
        foreach (bool? rot in new bool?[] { true, false, null })
        {
            Assert.Equal("USB", new Drive("sdd", string.Empty, 1000UL, [], false, rot, bridgeMeta.Connection).MediaDescription);
        }

        Assert.Equal("SATA", BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "ata", ["ID_ATA_SATA"] = "1" }).Connection);
        Assert.Equal("SATA", BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "sata" }).Connection);
        Assert.Equal(string.Empty, BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "ata" }).Connection);
        Assert.Equal(string.Empty, BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "scsi" }).Connection);
        Assert.Equal(string.Empty, BlockMetadata.Empty.Connection);

        var sataMeta = BlockMetadata.FromProperties(new Dictionary<string, string> { ["ID_BUS"] = "ata", ["ID_ATA_SATA"] = "1" });
        var sataDrives = Disks.Hierarchy(
            [
                new BlockDevice("sda", "8:0", 1000UL, Metadata: sataMeta, Rotational: false),
                new BlockDevice("sdb", "8:16", 2000UL, Metadata: sataMeta, Rotational: true),
            ],
            []).Drives;
        Assert.Equal(["SSD · SATA", "HDD · SATA"], sataDrives.Select(d => d.MediaDescription).ToArray());

        var nvmeMmc = Disks.Hierarchy(
            [
                new BlockDevice("nvme0n1", "259:0", 2000UL, Rotational: false),
                new BlockDevice("nvme2c1n3", "259:1", 2000UL, Rotational: false),
                new BlockDevice("mmcblk0", "179:0", 1000UL, Rotational: false),
            ],
            []).Drives;
        Assert.Equal(["SD/MMC", "SSD · NVMe", "SSD · NVMe"], nvmeMmc.Select(d => d.MediaDescription).ToArray());

        var plainSda = Disks.Hierarchy([new BlockDevice("sda", "8:0", 1000UL)], []).Drives[0];
        Assert.Equal(string.Empty, plainSda.Connection);
        Assert.Equal(string.Empty, plainSda.MediaDescription);
        Assert.Equal("SATA", new Drive("sda", string.Empty, 1000UL, [], false, Connection: "SATA").MediaDescription);
        Assert.Equal("SSD", new Drive("sda", string.Empty, 1000UL, [], false, Rotational: false).MediaDescription);
    }
}
