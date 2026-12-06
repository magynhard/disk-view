using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DiskView.Core.Models;

namespace DiskView.Core.Storage;

public static partial class Disks
{
    public static readonly IReadOnlySet<string> NetworkFilesystems = new HashSet<string>(StringComparer.Ordinal)
    {
        "nfs",
        "nfs4",
        "cifs",
        "smb3",
        "fuse.sshfs",
        "fuse.rclone",
    };

    // Linux escapes whitespace and backslashes in mountinfo using octal sequences.
    public static string Unescape(string value) =>
        OctalEscapeRegex().Replace(value, match =>
        {
            var code = Convert.ToInt32(match.Groups[1].Value, 8);
            return ((char)code).ToString();
        });

    public static List<Mount> ParseMounts(string contents)
    {
        var mounts = new List<Mount>();
        foreach (var rawLine in contents.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var separatorIndex = line.IndexOf(" - ", StringComparison.Ordinal);
            if (separatorIndex < 0)
            {
                continue;
            }

            var left = line[..separatorIndex];
            var right = line[(separatorIndex + 3)..];
            var fields = left.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var details = right.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6 || details.Length < 3)
            {
                continue;
            }

            mounts.Add(new Mount(
                DeviceId: fields[2],
                Source: Unescape(details[1]),
                Path: Unescape(fields[4]),
                Filesystem: details[0]));
        }

        return mounts;
    }

    public static bool IsVisible(Mount mount)
    {
        if (mount.Filesystem == "squashfs" || mount.Source.StartsWith("/dev/loop", StringComparison.Ordinal))
        {
            return false;
        }

        return mount.Path == "/"
            || mount.Source.StartsWith("/dev/", StringComparison.Ordinal)
            || NetworkFilesystems.Contains(mount.Filesystem);
    }

    public static List<Disk> MountedDisks(IEnumerable<Mount> mounts)
    {
        return mounts
            .Where(IsVisible)
            .GroupBy(m => (m.DeviceId, m.Filesystem))
            .Select(group =>
            {
                var first = group.First();
                var paths = group
                    .Select(m => m.Path)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(p => p.Length)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToList();
                return new Disk(first.Source, paths, first.Filesystem, DeviceId: first.DeviceId);
            })
            .OrderBy(d => d.Paths.Contains("/", StringComparer.Ordinal) ? 0 : 1)
            .ThenBy(d => d.Paths[0], StringComparer.Ordinal)
            .ToList();
    }

    public static Inventory Scan()
    {
        var mounts = ParseMounts(ReadPseudoTextFile(PlatformPaths.MountInfo()));
        var mounted = MountedDisks(mounts);
        var swapsText = ReadPseudoTextFile(PlatformPaths.HostPath("/proc/swaps"));
        var swaps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in swapsText.Split('\n').Skip(1))
        {
            var first = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
            {
                swaps.Add(Unescape(first));
            }
        }

        return Hierarchy(BlockDevices(), mounted, swaps);
    }

    public static List<BlockDevice> BlockDevices()
    {
        var blockPath = PlatformPaths.HostPath("/sys/class/block");
        var names = Directory.EnumerateFileSystemEntries(blockPath)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && !IgnoredBlockRegex().IsMatch(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var metadata = UdevMetadata.Read(names);
        var devices = new List<BlockDevice>();

        foreach (var name in names)
        {
            var basePath = Path.Combine(blockPath, name);
            try
            {
                var sizeRaw = ReadPseudoTextFile(Path.Combine(basePath, "size")).Trim();
                if (!ulong.TryParse(sizeRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var sectors))
                {
                    continue;
                }

                var capacity = sectors * 512UL;
                if (capacity == 0)
                {
                    continue;
                }

                var partitionNumber = 0;
                var partFile = Path.Combine(basePath, "partition");
                if (File.Exists(partFile))
                {
                    _ = int.TryParse(ReadPseudoTextFile(partFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out partitionNumber);
                }

                string? parent = null;
                if (partitionNumber > 0)
                {
                    var realBase = PlatformPaths.ResolveRealPath(basePath);
                    var realDir = realBase is not null ? Path.GetDirectoryName(realBase) : null;
                    parent = realDir is not null ? Path.GetFileName(realDir) : null;
                }

                var model = string.Empty;
                try
                {
                    model = ReadPseudoTextFile(Path.Combine(basePath, "device", "model")).Trim();
                }
                catch (IOException)
                {
                    // Missing model file is normal for some virtual or USB devices.
                }
                catch (UnauthorizedAccessException)
                {
                }

                var details = metadata.GetValueOrDefault(name) ?? BlockMetadata.Empty;
                bool? rotational = null;
                if (parent is null &&
                    details.DeviceType != "cd" &&
                    (details.DeviceType == "disk" || Directory.Exists(Path.Combine(basePath, "device")) || File.Exists(Path.Combine(basePath, "device"))))
                {
                    try
                    {
                        rotational = ReadPseudoTextFile(Path.Combine(basePath, "queue", "rotational")).Trim() switch
                        {
                            "0" => false,
                            "1" => true,
                            _ => null,
                        };
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                var devId = ReadPseudoTextFile(Path.Combine(basePath, "dev")).Trim();
                var holdersDir = Path.Combine(basePath, "holders");
                var holders = Directory.Exists(holdersDir)
                    ? Directory.EnumerateFileSystemEntries(holdersDir)
                        .Select(Path.GetFileName)
                        .Where(h => !string.IsNullOrEmpty(h))
                        .Select(h => h!)
                        .OrderBy(h => h, StringComparer.Ordinal)
                        .ToList()
                    : [];

                devices.Add(new BlockDevice(name, devId, capacity, parent, partitionNumber, model, holders, details, rotational));
            }
            catch (IOException)
            {
                // Removable devices may disappear between directory listing and reading.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return devices;
    }

    // Use sysfs relationships, not device-name suffixes: NVMe and MMC partition
    // names differ from sdX, and partitions must be sorted numerically.
    public static Inventory Hierarchy(
        IReadOnlyList<BlockDevice> blocks,
        IReadOnlyList<Disk> mounted,
        IReadOnlySet<string>? swaps = null)
    {
        var swapSet = swaps ?? new HashSet<string>(StringComparer.Ordinal);
        var claimed = new HashSet<int>();
        var drives = new List<Drive>();

        foreach (var drive in blocks.Where(b => b.Parent is null).OrderBy(b => b.Name, StringComparer.Ordinal))
        {
            var partitions = blocks
                .Where(b => b.Parent == drive.Name)
                .OrderBy(b => b.PartitionNumber)
                .ToList();
            var leaves = partitions.Count == 0 ? [drive] : partitions;
            var filesystems = new List<Disk>(leaves.Count);

            foreach (var block in leaves)
            {
                var source = $"/dev/{block.Name}";
                var matchedIndex = -1;
                for (var i = 0; i < mounted.Count; i++)
                {
                    if (mounted[i].DeviceId == block.DeviceId || CanonicalPath(mounted[i].Source) == source)
                    {
                        matchedIndex = i;
                        break;
                    }
                }

                if (matchedIndex >= 0)
                {
                    claimed.Add(matchedIndex);
                    var disk = mounted[matchedIndex];
                    var filesystem = string.IsNullOrEmpty(block.EffectiveMetadata.Filesystem)
                        ? disk.Filesystem
                        : block.EffectiveMetadata.Filesystem;
                    filesystems.Add(new Disk(
                        source,
                        disk.Paths,
                        filesystem,
                        block.Capacity,
                        DeviceId: block.DeviceId,
                        Metadata: block.EffectiveMetadata));
                }
                else
                {
                    DiskState state;
                    if (block.EffectiveHolders.Count > 0)
                    {
                        state = DiskState.Mapped;
                    }
                    else if (swapSet.Contains(source))
                    {
                        state = DiskState.Swap;
                    }
                    else if (block.EffectiveMetadata.IsEncrypted)
                    {
                        state = DiskState.Locked;
                    }
                    else
                    {
                        state = DiskState.NotMounted;
                    }

                    filesystems.Add(new Disk(
                        source,
                        [],
                        block.EffectiveMetadata.Filesystem,
                        block.Capacity,
                        state,
                        block.DeviceId,
                        block.EffectiveHolders,
                        block.EffectiveMetadata));
                }
            }

            var connection = drive.EffectiveMetadata.Connection;
            if (string.IsNullOrEmpty(connection))
            {
                // Kernel names identify these device classes even without cached udev data.
                if (NvmeNameRegex().IsMatch(drive.Name))
                {
                    connection = "NVMe";
                }
                else if (MmcNameRegex().IsMatch(drive.Name))
                {
                    connection = "SD/MMC";
                }
            }

            drives.Add(new Drive(
                drive.Name,
                drive.Model,
                drive.Capacity,
                filesystems,
                partitions.Count > 0,
                drive.Rotational,
                connection));
        }

        var others = new List<Disk>();
        for (var i = 0; i < mounted.Count; i++)
        {
            if (!claimed.Contains(i))
            {
                others.Add(mounted[i]);
            }
        }

        return new Inventory(drives, others);
    }

    public static string FilesystemName(string filesystem) => filesystem.ToLowerInvariant() switch
    {
        "ntfs" or "ntfs3" => "NTFS",
        "exfat" => "exFAT",
        "vfat" or "fat" or "msdos" => "FAT",
        "bitlocker" or "crypto_bitlk" => "BitLocker",
        "crypto_luks" => "LUKS",
        _ => filesystem,
    };

    // Read Linux pseudo-files (/proc, /sys) sequentially without trusting st_size.
    public static string ReadPseudoTextFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string CanonicalPath(string path)
    {
        if (!path.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return path;
        }

        try
        {
            var resolved = PlatformPaths.ResolveRealPath(PlatformPaths.HostPath(path));
            if (resolved is null)
            {
                return path;
            }

            if (PlatformPaths.IsSandboxed() && resolved.StartsWith(PlatformPaths.HostRoot + "/", StringComparison.Ordinal))
            {
                return resolved[PlatformPaths.HostRoot.Length..];
            }

            return resolved;
        }
        catch
        {
            return path;
        }
    }

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscapeRegex();

    [GeneratedRegex(@"^(?:loop|ram|zram)\d+$")]
    private static partial Regex IgnoredBlockRegex();

    [GeneratedRegex(@"^nvme\d+(?:c\d+)?n\d+$")]
    private static partial Regex NvmeNameRegex();

    [GeneratedRegex(@"^mmcblk\d+$")]
    private static partial Regex MmcNameRegex();
}
