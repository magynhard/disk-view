using DiskView.Core.Models;
using DiskView.Core.Storage;
using Xunit;

namespace DiskView.Tests;

public sealed class DeviceMetadataTests
{
    [Fact]
    public void DecodesUtf8LabelsAndLiteralBackslashesOnce()
    {
        var metadata = BlockMetadata.FromProperties(new Dictionary<string, string>
        {
            ["ID_FS_TYPE"] = "ntfs",
            ["ID_FS_LABEL"] = "My_Disk",
            ["ID_FS_LABEL_ENC"] = "My\\x20Disk\\x20\\xc3\\xa4\\x5cx20",
            ["ID_PART_ENTRY_NAME"] = "Basic\\x20data\\x20partition",
        });

        Assert.Equal("ntfs", metadata.Filesystem);
        Assert.Equal("My Disk ä\\x20", metadata.Label);
        Assert.Equal("Basic data partition", metadata.PartitionName);
    }

    [Fact]
    public void HandlesMissingPropertiesRawNamesAndMalformedEscapes()
    {
        var metadata = BlockMetadata.FromProperties(new Dictionary<string, string>
        {
            ["ID_FS_LABEL"] = "DATA",
            ["PARTNAME"] = "Raw name",
        });
        Assert.Equal("DATA", metadata.Label);
        Assert.Equal("Raw name", metadata.PartitionName);
        Assert.Equal(PartitionRole.Unknown, metadata.Role);
        Assert.Equal("broken\\xZZ", BlockMetadata.Decode("broken\\xZZ"));
        Assert.Equal("broken\\x+4", BlockMetadata.Decode("broken\\x+4"));
        Assert.Equal("line name", BlockMetadata.Decode("line\\x0aname"));
        Assert.Equal(BlockMetadata.Empty, BlockMetadata.FromProperties(new Dictionary<string, string>()));
    }

    [Fact]
    public void IdentifiesGptAndMbrPartitionRoles()
    {
        Assert.Equal(PartitionRole.WindowsRecovery, new BlockMetadata(PartitionType: "DE94BBA4-06D1-4D40-A16A-BFD50179D6AC").Role);
        Assert.Equal(PartitionRole.WindowsRecovery, new BlockMetadata(PartitionType: "0x27").Role);
        Assert.Equal(PartitionRole.MicrosoftData, new BlockMetadata(PartitionType: "0x07").Role);
        Assert.Equal(PartitionRole.EfiSystem, new BlockMetadata(PartitionType: "c12a7328-f81f-11d2-ba4b-00a0c93ec93b").Role);
        Assert.Equal(PartitionRole.EfiSystem, new BlockMetadata(PartitionType: "0xef").Role);
    }

    [Fact]
    public void PreservesWindowsPartitionRolesAndExcludesMsrFromTotals()
    {
        var reserved = new BlockMetadata(PartitionName: "Microsoft reserved partition", PartitionType: "e3c9e316-0b5c-4db8-817d-f92df00215ae");
        var data = new BlockMetadata("ntfs", "Windows", PartitionType: "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
        var recovery = new BlockMetadata("ntfs", PartitionType: "de94bba4-06d1-4d40-a16a-bfd50179d6ac");

        var blocks = new[]
        {
            new BlockDevice("sda", "8:0", 1000UL, Rotational: false),
            new BlockDevice("sda1", "8:1", 16UL, "sda", 1, Metadata: reserved),
            new BlockDevice("sda2", "8:2", 900UL, "sda", 2, Metadata: data),
            new BlockDevice("sda3", "8:3", 80UL, "sda", 3, Metadata: recovery),
        };

        var drive = Disks.Hierarchy(blocks, []).Drives[0];
        Assert.Equal(false, drive.Rotational);
        Assert.Equal(["", "ntfs", "ntfs"], drive.Filesystems.Select(f => f.Filesystem).ToArray());
        Assert.Equal("Windows", drive.Filesystems[1].EffectiveMetadata.Label);
        Assert.Equal([false, true, true], drive.Filesystems.Select(f => f.IsMeasurable).ToArray());
        Assert.Equal(
            [PartitionRole.MicrosoftReserved, PartitionRole.MicrosoftData, PartitionRole.WindowsRecovery],
            drive.Filesystems.Select(f => f.EffectiveMetadata.Role).ToArray());

        var summary = Summary.ForDrive(drive, [null, null, null]);
        Assert.Equal(2, summary.FilesystemCount);
        Assert.Equal(0, summary.KnownCount);
        Assert.False(summary.IsComplete);
    }

    [Fact]
    public void UsesCachedNtfsMetadataOverFuseblkAndDistinguishesBitLocker()
    {
        var ntfsMeta = new BlockMetadata("ntfs", "Windows");
        var blocks = new[] { new BlockDevice("sda", "8:0", 1000UL, Metadata: ntfsMeta) };
        var mounted = new[] { new Disk("/dev/sda", ["/media/Windows"], "fuseblk", DeviceId: "8:0") };
        var disk = Disks.Hierarchy(blocks, mounted).Drives[0].Filesystems[0];
        Assert.Equal("ntfs", disk.Filesystem);
        Assert.Equal("Windows", disk.EffectiveMetadata.Label);
        Assert.Equal(["/media/Windows"], disk.Paths);
        Assert.Equal("NTFS", Disks.FilesystemName(disk.Filesystem));
        Assert.Equal("NTFS", Disks.FilesystemName("ntfs3"));
        Assert.Equal("exFAT", Disks.FilesystemName("exfat"));

        var noMeta = Disks.Hierarchy([new BlockDevice("sda", "8:0", 1000UL)], [new Disk("/dev/sda", ["/media/Windows"], "ntfs3", DeviceId: "8:0")]);
        Assert.Equal("ntfs3", noMeta.Drives[0].Filesystems[0].Filesystem);

        var bitlocker = new BlockMetadata("BitLocker");
        var locked = Disks.Hierarchy([new BlockDevice("sda", "8:0", 1000UL, Metadata: bitlocker)], []).Drives[0].Filesystems[0];
        var unlocked = Disks.Hierarchy([new BlockDevice("sda", "8:0", 1000UL, Metadata: bitlocker, Holders: ["dm-0"])], []).Drives[0].Filesystems[0];
        Assert.Equal(DiskState.Locked, locked.State);
        Assert.Equal(DiskState.Mapped, unlocked.State);

        var msr = new Disk("/dev/sda1", [], string.Empty, 16UL, Metadata: new BlockMetadata(PartitionType: "e3c9e316-0b5c-4db8-817d-f92df00215ae"));
        var win = new Disk("/dev/sda2", ["/media/Windows"], "ntfs", 900UL);
        var sum = Summary.ForDrive(new Drive("sda", string.Empty, 1000UL, [msr, win], true), [null, new Usage(900UL, 300UL, 300UL)]);
        Assert.True(sum.IsComplete);
        Assert.Equal(1, sum.FilesystemCount);
        Assert.Equal(600UL, sum.Used);
        Assert.Equal(0.6, sum.Fraction);
    }
}
