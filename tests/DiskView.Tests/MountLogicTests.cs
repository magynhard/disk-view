using DiskView.Core.Models;
using DiskView.Core.Storage;
using Xunit;

namespace DiskView.Tests;

public sealed class MountLogicTests
{
    private static Disk Fs(string source = "/dev/sda1", IReadOnlyList<string>? paths = null, string type = "ntfs") =>
        new(source, paths ?? [], type, 1000UL);

    [Fact]
    public void TogglesIndividualFilesystems()
    {
        Assert.Equal(MountAction.Mount, MountLogic.ForDisk(Fs())[0].Action);
        Assert.Equal(MountAction.Unmount, MountLogic.ForDisk(Fs(paths: ["/media/Windows"]))[0].Action);
    }

    [Fact]
    public void MountsRemainingPartitionsOnMixedDriveAndUnmountsOnlyWhenAllMounted()
    {
        var mixed = new Drive("sda", string.Empty, 2000UL, [Fs("/dev/sda1", ["/media/data"]), Fs("/dev/sda2")], true);
        var plan = MountLogic.ForDrive(mixed);
        Assert.Equal(["/dev/sda2"], plan.Select(p => p.Disk.Source).ToArray());
        Assert.Equal([MountAction.Mount], plan.Select(p => p.Action).ToArray());

        var allMounted = new Drive("sda", string.Empty, 2000UL, [Fs("/dev/sda1", ["/media/one"]), Fs("/dev/sda2", ["/media/two"])], true);
        var unmountPlan = MountLogic.ForDrive(allMounted);
        Assert.Equal(["/dev/sda1", "/dev/sda2"], unmountPlan.Select(p => p.Disk.Source).ToArray());
        Assert.All(unmountPlan, p => Assert.Equal(MountAction.Unmount, p.Action));
    }

    [Fact]
    public void ExcludesReservedEncryptedSwapMappedUnknownAndProtectedPaths()
    {
        var excluded = new[]
        {
            new Disk("/dev/sda1", [], string.Empty, Metadata: new BlockMetadata(PartitionType: "e3c9e316-0b5c-4db8-817d-f92df00215ae")),
            new Disk("/dev/sda2", [], "BitLocker", Metadata: new BlockMetadata("BitLocker")),
            new Disk("/dev/sda3", [], "swap", State: DiskState.Swap),
            new Disk("/dev/sda4", [], "ext4", State: DiskState.Mapped, Holders: ["dm-0"]),
            Fs("/dev/sda5", type: string.Empty),
            Fs("server:/share", ["/network"], "nfs"),
        };
        foreach (var disk in excluded)
        {
            Assert.Empty(MountLogic.ForDisk(disk));
        }

        foreach (var path in new[] { "/", "/boot", "/boot/efi", "/usr", "/var", "/home", "/run" })
        {
            Assert.Empty(MountLogic.ForDisk(Fs(paths: ["/media/bind", path])));
        }

        Assert.NotEmpty(MountLogic.ForDisk(Fs(paths: ["/home/user/external"])));
        Assert.NotEmpty(MountLogic.ForDisk(Fs(paths: ["/extendo"])));

        var drive = new Drive("sdb", string.Empty, 2000UL, [Fs("/dev/sdb2", ["/"]), Fs("/dev/sdb3", ["/media/data"])], true);
        var plan = MountLogic.ForDrive(drive);
        Assert.Single(plan);
        Assert.Equal("/dev/sdb3", plan[0].Disk.Source);
        Assert.Equal(MountAction.Unmount, plan[0].Action);
    }

    [Fact]
    public void EncodesUDisksObjectPathsSafely()
    {
        Assert.Equal("/org/freedesktop/UDisks2/block_devices/sda1", MountLogic.ObjectPath("/dev/sda1"));
        Assert.Equal("/org/freedesktop/UDisks2/block_devices/dm_2d0", MountLogic.ObjectPath("/dev/dm-0"));
        Assert.Equal("/org/freedesktop/UDisks2/block_devices/test_5fname", MountLogic.ObjectPath("/dev/test_name"));
        Assert.Throws<ArgumentException>(() => MountLogic.ObjectPath("/dev/mapper/name"));
        Assert.Throws<ArgumentException>(() => MountLogic.ObjectPath("/tmp/sda1"));
    }
}
