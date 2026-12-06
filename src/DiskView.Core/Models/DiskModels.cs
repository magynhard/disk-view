using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DiskView.Core.Models;

public enum DiskState
{
    NotMounted,
    Mapped,
    Swap,
    Locked,
}

public enum PartitionRole
{
    Unknown,
    MicrosoftReserved,
    MicrosoftData,
    WindowsRecovery,
    EfiSystem,
}

public enum SizeUnit
{
    Binary,
    Decimal,
}

public enum MountAction
{
    Mount,
    Unmount,
}

public sealed partial record BlockMetadata(
    string Filesystem = "",
    string Label = "",
    string PartitionName = "",
    string PartitionType = "",
    string DeviceType = "",
    string Connection = "")
{
    public static BlockMetadata Empty { get; } = new();

    public static BlockMetadata FromProperties(IReadOnlyDictionary<string, string> properties)
    {
        var encodedLabel = properties.GetValueOrDefault("ID_FS_LABEL_ENC") ?? string.Empty;
        var encodedName = properties.GetValueOrDefault("ID_PART_ENTRY_NAME") ?? string.Empty;
        var bus = properties.GetValueOrDefault("ID_BUS");
        var connection = bus switch
        {
            "usb" => "USB",
            "nvme" => "NVMe",
            "mmc" => "SD/MMC",
            "sata" => "SATA",
            "ata" => properties.GetValueOrDefault("ID_ATA_SATA") == "1" ? "SATA" : string.Empty,
            _ => string.Empty,
        };

        return new BlockMetadata(
            Filesystem: properties.GetValueOrDefault("ID_FS_TYPE") ?? string.Empty,
            Label: string.IsNullOrEmpty(encodedLabel)
                ? (properties.GetValueOrDefault("ID_FS_LABEL") ?? string.Empty)
                : Decode(encodedLabel),
            PartitionName: string.IsNullOrEmpty(encodedName)
                ? (properties.GetValueOrDefault("PARTNAME") ?? string.Empty)
                : Decode(encodedName),
            PartitionType: properties.GetValueOrDefault("ID_PART_ENTRY_TYPE") ?? string.Empty,
            DeviceType: properties.GetValueOrDefault("ID_TYPE") ?? string.Empty,
            Connection: connection);
    }

    // udev encodes bytes, not Unicode codepoints. Decode only once, then
    // interpret the complete byte sequence as UTF-8 (including non-ASCII labels).
    public static string Decode(string value)
    {
        var rawBytes = Encoding.UTF8.GetBytes(value);
        using var ms = new MemoryStream(rawBytes.Length);
        var index = 0;
        while (index < rawBytes.Length)
        {
            if (index + 3 < rawBytes.Length && rawBytes[index] == (byte)'\\' && rawBytes[index + 1] == (byte)'x')
            {
                var hi = HexNibble(rawBytes[index + 2]);
                var lo = HexNibble(rawBytes[index + 3]);
                if (hi >= 0 && lo >= 0)
                {
                    ms.WriteByte((byte)((hi << 4) | lo));
                    index += 4;
                    continue;
                }
            }

            ms.WriteByte(rawBytes[index]);
            index++;
        }

        var decoded = Encoding.UTF8.GetString(ms.ToArray());
        return ControlCharsRegex().Replace(decoded, " ");
    }

    public PartitionRole Role => PartitionType.ToLowerInvariant() switch
    {
        "e3c9e316-0b5c-4db8-817d-f92df00215ae" => PartitionRole.MicrosoftReserved,
        "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7" or "0x7" or "0x07" => PartitionRole.MicrosoftData,
        "de94bba4-06d1-4d40-a16a-bfd50179d6ac" or "0x27" => PartitionRole.WindowsRecovery,
        "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" or "0xef" => PartitionRole.EfiSystem,
        _ => PartitionRole.Unknown,
    };

    public bool IsEncrypted => Filesystem.ToLowerInvariant() is "bitlocker" or "crypto_bitlk" or "crypto_luks";

    private static int HexNibble(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1,
    };

    [GeneratedRegex(@"[\x00-\x1f\x7f]")]
    private static partial Regex ControlCharsRegex();
}

public sealed record Mount(
    string DeviceId,
    string Source,
    string Path,
    string Filesystem);

public sealed record Disk(
    string Source,
    IReadOnlyList<string> Paths,
    string Filesystem,
    ulong? Capacity = null,
    DiskState State = DiskState.NotMounted,
    string? DeviceId = null,
    IReadOnlyList<string>? Holders = null,
    BlockMetadata? Metadata = null)
{
    public IReadOnlyList<string> EffectiveHolders => Holders ?? [];
    public BlockMetadata EffectiveMetadata => Metadata ?? BlockMetadata.Empty;

    public bool IsMeasurable =>
        EffectiveMetadata.Role != PartitionRole.MicrosoftReserved || !string.IsNullOrEmpty(Filesystem);
}

public sealed record BlockDevice(
    string Name,
    string DeviceId,
    ulong Capacity,
    string? Parent = null,
    int PartitionNumber = 0,
    string Model = "",
    IReadOnlyList<string>? Holders = null,
    BlockMetadata? Metadata = null,
    bool? Rotational = null)
{
    public IReadOnlyList<string> EffectiveHolders => Holders ?? [];
    public BlockMetadata EffectiveMetadata => Metadata ?? BlockMetadata.Empty;
}

public sealed record Drive(
    string Name,
    string Model,
    ulong Capacity,
    IReadOnlyList<Disk> Filesystems,
    bool Partitioned,
    bool? Rotational = null,
    string Connection = "")
{
    public string MediaDescription
    {
        get
        {
            // USB bridges and card readers often report misleading rotational flags.
            if (Connection is "USB" or "SD/MMC")
            {
                return Connection;
            }

            var media = Rotational switch
            {
                true => "HDD",
                false => "SSD",
                null => string.Empty,
            };

            if (string.IsNullOrEmpty(media))
            {
                return Connection;
            }

            if (string.IsNullOrEmpty(Connection))
            {
                return media;
            }

            return $"{media} · {Connection}";
        }
    }
}

public sealed record Inventory(
    IReadOnlyList<Drive> Drives,
    IReadOnlyList<Disk> OtherFilesystems);

public sealed record Usage(ulong Total, ulong Free, ulong Available)
{
    public ulong Used
    {
        get
        {
            var clampedFree = Math.Min(Free, Total);
            return Total - clampedFree;
        }
    }

    public ulong Reserved
    {
        get
        {
            var clampedFree = Math.Min(Free, Total);
            var clampedAvail = Math.Min(Available, clampedFree);
            return clampedFree - clampedAvail;
        }
    }

    public double Fraction => Total == 0 ? 0.0 : (double)Used / Total;
}

public sealed record Summary(
    ulong Capacity,
    ulong Used,
    ulong Available,
    ulong Reserved,
    int KnownCount,
    int FilesystemCount)
{
    public static Summary ForDrive(Drive drive, IReadOnlyList<Usage?> usages)
    {
        // A pooled filesystem may report the capacity of several devices. Do not
        // attribute its entire usage to one smaller physical partition.
        ulong used = 0;
        ulong available = 0;
        ulong reserved = 0;
        var knownCount = 0;

        for (var i = 0; i < usages.Count && i < drive.Filesystems.Count; i++)
        {
            var usage = usages[i];
            if (usage is null)
            {
                continue;
            }

            var disk = drive.Filesystems[i];
            if (!disk.IsMeasurable)
            {
                continue;
            }

            var limit = disk.Capacity ?? drive.Capacity;
            if (usage.Total > limit)
            {
                continue;
            }

            used += usage.Used;
            available += Math.Min(usage.Available, usage.Total);
            reserved += usage.Reserved;
            knownCount++;
        }

        var measurableCount = drive.Filesystems.Count(d => d.IsMeasurable);
        return new Summary(drive.Capacity, used, available, reserved, knownCount, measurableCount);
    }

    public bool IsComplete => KnownCount == FilesystemCount;

    public double Fraction => Capacity == 0 ? 0.0 : Math.Clamp((double)Used / Capacity, 0.0, 1.0);
}

public sealed record MountRequest(Disk Disk, MountAction Action);

public sealed record DiskMeasurement(Disk Disk, Usage? Usage = null, string? Error = null);

public sealed record DriveMeasurement(
    Drive Drive,
    Summary Summary,
    IReadOnlyList<DiskMeasurement> Filesystems);

public sealed record ReportSnapshot(
    IReadOnlyList<DriveMeasurement> Drives,
    IReadOnlyList<DiskMeasurement> OtherFilesystems);

public static class ByteFormatter
{
    private static readonly string[] BinaryUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string[] DecimalUnits = ["B", "kB", "MB", "GB", "TB", "PB", "EB"];

    public static string FormatBytes(ulong bytes, SizeUnit sizeUnit = SizeUnit.Binary)
    {
        var units = sizeUnit == SizeUnit.Binary ? BinaryUnits : DecimalUnits;
        var baseValue = sizeUnit == SizeUnit.Binary ? 1024.0 : 1000.0;
        double value = bytes;
        var unit = 0;
        while (value >= baseValue && unit < units.Length - 1)
        {
            value /= baseValue;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString(CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
