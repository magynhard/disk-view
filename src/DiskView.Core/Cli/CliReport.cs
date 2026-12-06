using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DiskView.Core.Json;
using DiskView.Core.Models;
using DiskView.Core.Storage;

namespace DiskView.Core.Cli;

public sealed record UsageDto(
    [property: JsonPropertyName("total_bytes")] ulong TotalBytes,
    [property: JsonPropertyName("used_bytes")] ulong UsedBytes,
    [property: JsonPropertyName("free_bytes")] ulong FreeBytes,
    [property: JsonPropertyName("available_bytes")] ulong AvailableBytes,
    [property: JsonPropertyName("reserved_bytes")] ulong ReservedBytes,
    [property: JsonPropertyName("used_percent")] double UsedPercent);

public sealed record SummaryDto(
    [property: JsonPropertyName("capacity_bytes")] ulong CapacityBytes,
    [property: JsonPropertyName("used_bytes")] ulong UsedBytes,
    [property: JsonPropertyName("available_bytes")] ulong AvailableBytes,
    [property: JsonPropertyName("reserved_bytes")] ulong ReservedBytes,
    [property: JsonPropertyName("used_percent")] double UsedPercent,
    [property: JsonPropertyName("known_filesystems")] int KnownFilesystems,
    [property: JsonPropertyName("measurable_filesystems")] int MeasurableFilesystems,
    [property: JsonPropertyName("complete")] bool Complete);

public sealed record DriveSummaryDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("device")] string Device,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("media")] string Media,
    [property: JsonPropertyName("rotational")] bool? Rotational,
    [property: JsonPropertyName("partitioned")] bool Partitioned,
    [property: JsonPropertyName("capacity_bytes")] ulong CapacityBytes,
    [property: JsonPropertyName("filesystems")] IReadOnlyList<string> Filesystems,
    [property: JsonPropertyName("summary")] SummaryDto Summary);

public sealed record DriveDetailsDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("device")] string Device,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("media")] string Media,
    [property: JsonPropertyName("rotational")] bool? Rotational,
    [property: JsonPropertyName("partitioned")] bool Partitioned,
    [property: JsonPropertyName("capacity_bytes")] ulong CapacityBytes,
    [property: JsonPropertyName("filesystems")] IReadOnlyList<string> Filesystems,
    [property: JsonPropertyName("summary")] SummaryDto Summary,
    [property: JsonPropertyName("partitions")] IReadOnlyList<FilesystemDetailsDto> Partitions);

public sealed record OtherSummaryDto(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("filesystem")] string Filesystem,
    [property: JsonPropertyName("mount_points")] IReadOnlyList<string> MountPoints,
    [property: JsonPropertyName("usage")] UsageDto? Usage);

public sealed record FilesystemDetailsDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("device_id")] string? DeviceId,
    [property: JsonPropertyName("filesystem")] string Filesystem,
    [property: JsonPropertyName("raw_filesystem")] string RawFilesystem,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("partition_name")] string PartitionName,
    [property: JsonPropertyName("partition_type")] string PartitionType,
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("mounted")] bool Mounted,
    [property: JsonPropertyName("measurable")] bool Measurable,
    [property: JsonPropertyName("mount_points")] IReadOnlyList<string> MountPoints,
    [property: JsonPropertyName("holders")] IReadOnlyList<string> Holders,
    [property: JsonPropertyName("capacity_bytes")] ulong? CapacityBytes,
    [property: JsonPropertyName("usage")] UsageDto? Usage,
    [property: JsonPropertyName("usage_error")] string? UsageError);

public sealed record SummaryReportDto(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("report")] string Report,
    [property: JsonPropertyName("drives")] IReadOnlyList<DriveSummaryDto> Drives,
    [property: JsonPropertyName("other_filesystems")] IReadOnlyList<OtherSummaryDto> OtherFilesystems);

public sealed record DetailsReportDto(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("report")] string Report,
    [property: JsonPropertyName("drives")] IReadOnlyList<DriveDetailsDto> Drives,
    [property: JsonPropertyName("other_filesystems")] IReadOnlyList<FilesystemDetailsDto> OtherFilesystems);

public static partial class CliReport
{
    public const int SchemaVersion = 1;

    public static (Usage? Usage, string? Error) QueryUsage(Disk disk, Gio.Cancellable? cancellable = null)
    {
        if (disk.Paths.Count == 0)
        {
            return (null, null);
        }

        try
        {
            var file = Gio.Functions.FileNewForPath(PlatformPaths.HostPath(disk.Paths[0]));
            using var attributes = file.QueryFilesystemInfo("filesystem::size,filesystem::free,filesystem::used", cancellable);
            if (!attributes.HasAttribute("filesystem::size") || !attributes.HasAttribute("filesystem::free"))
            {
                return (null, "The filesystem does not report disk usage.");
            }

            var total = attributes.GetAttributeUint64("filesystem::size");
            var available = Math.Min(attributes.GetAttributeUint64("filesystem::free"), total);
            // GIO reports available space as free; used excludes reserved blocks.
            var free = attributes.HasAttribute("filesystem::used")
                ? total - Math.Min(attributes.GetAttributeUint64("filesystem::used"), total)
                : available;
            return (new Usage(total, free, available), null);
        }
        catch (Exception ex)
        {
            return (null, string.IsNullOrEmpty(ex.Message) ? "Could not read filesystem." : ex.Message);
        }
    }

    public static ReportSnapshot Measure(
        Inventory inventory,
        Func<Disk, (Usage? Usage, string? Error)>? usageLoader = null)
    {
        var loader = usageLoader ?? (disk => QueryUsage(disk));

        var drives = new List<DriveMeasurement>(inventory.Drives.Count);
        foreach (var drive in inventory.Drives)
        {
            var measurements = new List<DiskMeasurement>(drive.Filesystems.Count);
            var usages = new List<Usage?>(drive.Filesystems.Count);
            foreach (var disk in drive.Filesystems)
            {
                var (usage, err) = loader(disk);
                measurements.Add(new DiskMeasurement(disk, usage, err));
                usages.Add(usage);
            }

            var summary = Summary.ForDrive(drive, usages);
            drives.Add(new DriveMeasurement(drive, summary, measurements));
        }

        var others = new List<DiskMeasurement>(inventory.OtherFilesystems.Count);
        foreach (var disk in inventory.OtherFilesystems)
        {
            var (usage, err) = loader(disk);
            others.Add(new DiskMeasurement(disk, usage, err));
        }

        return new ReportSnapshot(drives, others);
    }

    public static string PlainText(ReportSnapshot snapshot, bool details, SizeUnit sizeUnit = SizeUnit.Decimal)
    {
        var title = details ? "Disk View — Detailed report" : "Disk View — Summary";
        var lines = new List<string>
        {
            title,
            new string('=', title.Length),
            string.Empty,
            "Drives",
            "------",
        };

        if (snapshot.Drives.Count == 0)
        {
            lines.Add(string.Empty);
            lines.Add("  No drives detected");
        }
        else
        {
            foreach (var entry in snapshot.Drives)
            {
                lines.Add(string.Empty);
                if (details)
                {
                    AppendDriveDetails(lines, entry, sizeUnit);
                }
                else
                {
                    AppendDriveSummary(lines, entry, sizeUnit);
                }
            }
        }

        if (snapshot.OtherFilesystems.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Other filesystems / Network");
            lines.Add("---------------------------");
            foreach (var entry in snapshot.OtherFilesystems)
            {
                lines.Add(string.Empty);
                if (details)
                {
                    AppendFilesystemDetails(lines, entry, sizeUnit, "  ");
                }
                else
                {
                    AppendOtherSummary(lines, entry, sizeUnit);
                }
            }
        }

        return ControlCharsRegex().Replace(string.Join('\n', lines), string.Empty);
    }

    public static string JsonReport(ReportSnapshot snapshot, bool details)
    {
        if (details)
        {
            var dto = new DetailsReportDto(
                SchemaVersion: SchemaVersion,
                Report: "details",
                Drives: snapshot.Drives.Select(ToDriveDetailsDto).ToList(),
                OtherFilesystems: snapshot.OtherFilesystems.Select(ToFilesystemDetailsDto).ToList());
            return JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.DetailsReportDto);
        }
        else
        {
            var dto = new SummaryReportDto(
                SchemaVersion: SchemaVersion,
                Report: "summary",
                Drives: snapshot.Drives.Select(ToDriveSummaryDto).ToList(),
                OtherFilesystems: snapshot.OtherFilesystems.Select(ToOtherSummaryDto).ToList());
            return JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.SummaryReportDto);
        }
    }

    private static void AppendDriveSummary(List<string> lines, DriveMeasurement entry, SizeUnit sizeUnit)
    {
        var drive = entry.Drive;
        var headingParts = new List<string> { drive.Name };
        if (!string.IsNullOrEmpty(drive.Model))
        {
            headingParts.Add(drive.Model);
        }

        var media = drive.MediaDescription;
        if (!string.IsNullOrEmpty(media))
        {
            headingParts.Add(media);
        }

        lines.Add($"  {string.Join(" · ", headingParts)}");
        lines.Add($"    Capacity: {ByteFormatter.FormatBytes(drive.Capacity, sizeUnit)}");
        lines.Add($"    Usage: {FormatDriveSummary(entry, sizeUnit)}");
        var fsList = drive.Filesystems
            .Select(d => Disks.FilesystemName(d.Filesystem))
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (fsList.Count > 0)
        {
            lines.Add($"    Filesystems: {string.Join(", ", fsList)}");
        }

        if (!drive.Partitioned && drive.Filesystems.Count > 0 && drive.Filesystems[0].Paths.Count > 0)
        {
            lines.Add($"    Mount points: {string.Join(", ", drive.Filesystems[0].Paths)}");
        }
    }

    private static void AppendDriveDetails(List<string> lines, DriveMeasurement entry, SizeUnit sizeUnit)
    {
        var drive = entry.Drive;
        var heading = string.IsNullOrEmpty(drive.Model) ? drive.Name : $"{drive.Name} · {drive.Model}";
        lines.Add($"  {heading}");
        lines.Add($"    Device: /dev/{drive.Name}");
        var media = drive.MediaDescription;
        if (!string.IsNullOrEmpty(media))
        {
            lines.Add($"    Media: {media}");
        }

        lines.Add($"    Capacity: {ByteFormatter.FormatBytes(drive.Capacity, sizeUnit)}");
        lines.Add($"    Partitioned: {(drive.Partitioned ? "Yes" : "No")}");
        lines.Add($"    Summary: {FormatDriveSummary(entry, sizeUnit)}");

        if (drive.Partitioned)
        {
            lines.Add("    Partitions:");
            foreach (var fs in entry.Filesystems)
            {
                AppendFilesystemDetails(lines, fs, sizeUnit, "      ");
            }
        }
        else if (entry.Filesystems.Count > 0)
        {
            AppendSingleFilesystemFields(lines, entry.Filesystems[0], sizeUnit, "    ");
        }
    }

    private static void AppendOtherSummary(List<string> lines, DiskMeasurement entry, SizeUnit sizeUnit)
    {
        var disk = entry.Disk;
        var fsName = Disks.FilesystemName(disk.Filesystem);
        var headingParts = new List<string> { disk.Source };
        if (disk.Paths.Count > 0)
        {
            headingParts.Add(string.Join(", ", disk.Paths));
        }

        if (!string.IsNullOrEmpty(fsName))
        {
            headingParts.Add(fsName);
        }

        lines.Add($"  {string.Join(" · ", headingParts)}");
        lines.Add($"    Usage: {FormatFilesystemUsage(entry, sizeUnit)}");
    }

    private static void AppendFilesystemDetails(List<string> lines, DiskMeasurement entry, SizeUnit sizeUnit, string indent)
    {
        var disk = entry.Disk;
        var name = disk.Source.StartsWith("/dev/", StringComparison.Ordinal) ? Path.GetFileName(disk.Source) : disk.Source;
        var role = RoleLabel(disk.EffectiveMetadata.Role);
        var descParts = new[] { disk.EffectiveMetadata.Label, role }
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var description = descParts.Count > 0 ? string.Join(" · ", descParts) : disk.EffectiveMetadata.PartitionName;
        var titleParts = new[] { name, description, string.Join(", ", disk.Paths) }
            .Where(s => !string.IsNullOrEmpty(s));
        lines.Add($"{indent}{string.Join(" · ", titleParts)}");
        AppendSingleFilesystemFields(lines, entry, sizeUnit, $"{indent}  ");
    }

    private static void AppendSingleFilesystemFields(List<string> lines, DiskMeasurement entry, SizeUnit sizeUnit, string indent)
    {
        var disk = entry.Disk;
        var meta = disk.EffectiveMetadata;
        lines.Add($"{indent}Source: {disk.Source}");
        var fsName = Disks.FilesystemName(disk.Filesystem);
        if (!string.IsNullOrEmpty(fsName))
        {
            lines.Add($"{indent}Filesystem: {fsName}");
        }

        if (!string.IsNullOrEmpty(meta.Label))
        {
            lines.Add($"{indent}Label: {meta.Label}");
        }

        var role = RoleLabel(meta.Role);
        if (!string.IsNullOrEmpty(role))
        {
            lines.Add($"{indent}Role: {role}");
        }

        if (!string.IsNullOrEmpty(meta.PartitionName) && meta.PartitionName != meta.Label)
        {
            lines.Add($"{indent}Partition name: {meta.PartitionName}");
        }

        if (!string.IsNullOrEmpty(meta.PartitionType))
        {
            lines.Add($"{indent}Partition type: {meta.PartitionType}");
        }

        if (disk.Capacity is { } cap)
        {
            lines.Add($"{indent}Capacity: {ByteFormatter.FormatBytes(cap, sizeUnit)}");
        }

        if (disk.Paths.Count == 0)
        {
            lines.Add($"{indent}State: {DiskStateLabel(disk)}");
        }
        else
        {
            lines.Add($"{indent}Mount points: {string.Join(", ", disk.Paths)}");
            lines.Add($"{indent}Usage: {FormatFilesystemUsage(entry, sizeUnit)}");
        }
    }

    private static string FormatDriveSummary(DriveMeasurement entry, SizeUnit sizeUnit)
    {
        var drive = entry.Drive;
        var summary = entry.Summary;
        if (summary.KnownCount == 0)
        {
            if (drive.Filesystems.All(d => d.Paths.Count == 0) &&
                drive.Filesystems.Any(d => d.State == DiskState.NotMounted && !string.IsNullOrEmpty(d.Filesystem)))
            {
                return "Not mounted · usage unavailable";
            }

            return "Usage unknown · no measurable filesystems";
        }

        var percent = FormatPercent(summary.Fraction * 100.0);
        var usedStr = ByteFormatter.FormatBytes(summary.Used, sizeUnit);
        var availStr = ByteFormatter.FormatBytes(summary.Available, sizeUnit);
        var parts = new List<string>
        {
            summary.IsComplete ? $"{usedStr} used ({percent} %)" : $"At least {usedStr} used ({percent} %)",
            $"{availStr} available",
        };
        if (summary.Reserved > 0)
        {
            parts.Add($"{ByteFormatter.FormatBytes(summary.Reserved, sizeUnit)} reserved");
        }

        if (!summary.IsComplete)
        {
            parts.Add($"{summary.KnownCount}/{summary.FilesystemCount} measured");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatFilesystemUsage(DiskMeasurement entry, SizeUnit sizeUnit)
    {
        if (entry.Usage is { } usage)
        {
            var percent = FormatPercent(usage.Fraction * 100.0);
            var parts = new List<string>
            {
                $"{ByteFormatter.FormatBytes(usage.Used, sizeUnit)} used ({percent} %)",
                $"{ByteFormatter.FormatBytes(usage.Available, sizeUnit)} available",
            };
            if (entry.Disk.Capacity is null)
            {
                parts.Add($"{ByteFormatter.FormatBytes(usage.Total, sizeUnit)} total");
            }

            if (usage.Reserved > 0)
            {
                parts.Add($"{ByteFormatter.FormatBytes(usage.Reserved, sizeUnit)} reserved");
            }

            return string.Join(" · ", parts);
        }

        return !string.IsNullOrEmpty(entry.Error)
            ? $"Usage unavailable ({entry.Error})"
            : "Usage unavailable";
    }

    private static string FormatPercent(double value) =>
        Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);

    private static string DiskStateLabel(Disk disk)
    {
        if (!disk.IsMeasurable)
        {
            return "Reserved partition · no filesystem";
        }

        return disk.State switch
        {
            DiskState.NotMounted => "Not mounted",
            DiskState.Mapped => $"Used by {string.Join(", ", disk.EffectiveHolders)}",
            DiskState.Swap => "Swap (active)",
            DiskState.Locked => "Encrypted (locked)",
            _ => "Not mounted",
        };
    }

    private static string DiskStateId(Disk disk)
    {
        if (disk.Paths.Count > 0)
        {
            return "mounted";
        }

        if (!disk.IsMeasurable)
        {
            return "reserved";
        }

        return disk.State switch
        {
            DiskState.NotMounted => "not_mounted",
            DiskState.Mapped => "mapped",
            DiskState.Swap => "swap",
            DiskState.Locked => "locked",
            _ => "not_mounted",
        };
    }

    private static string RoleLabel(PartitionRole role) => role switch
    {
        PartitionRole.MicrosoftReserved => "Microsoft reserved (MSR)",
        PartitionRole.MicrosoftData => "Microsoft basic data",
        PartitionRole.WindowsRecovery => "Windows recovery",
        PartitionRole.EfiSystem => "EFI system partition",
        _ => string.Empty,
    };

    private static string? RoleId(PartitionRole role) => role switch
    {
        PartitionRole.MicrosoftReserved => "microsoft_reserved",
        PartitionRole.MicrosoftData => "microsoft_data",
        PartitionRole.WindowsRecovery => "windows_recovery",
        PartitionRole.EfiSystem => "efi_system",
        _ => null,
    };

    private static UsageDto? ToUsageDto(Usage? usage) =>
        usage is null
            ? null
            : new UsageDto(
                usage.Total,
                usage.Used,
                usage.Free,
                usage.Available,
                usage.Reserved,
                Math.Round(usage.Fraction * 100.0, 1, MidpointRounding.AwayFromZero));

    private static SummaryDto ToSummaryDto(Summary summary) =>
        new(
            summary.Capacity,
            summary.Used,
            summary.Available,
            summary.Reserved,
            Math.Round(summary.Fraction * 100.0, 1, MidpointRounding.AwayFromZero),
            summary.KnownCount,
            summary.FilesystemCount,
            summary.IsComplete);

    private static DriveSummaryDto ToDriveSummaryDto(DriveMeasurement entry)
    {
        var drive = entry.Drive;
        return new DriveSummaryDto(
            Name: drive.Name,
            Device: $"/dev/{drive.Name}",
            Model: drive.Model,
            Connection: drive.Connection,
            Media: drive.MediaDescription,
            Rotational: drive.Rotational,
            Partitioned: drive.Partitioned,
            CapacityBytes: drive.Capacity,
            Filesystems: drive.Filesystems
                .Select(d => Disks.FilesystemName(d.Filesystem))
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            Summary: ToSummaryDto(entry.Summary));
    }

    private static DriveDetailsDto ToDriveDetailsDto(DriveMeasurement entry)
    {
        var baseDto = ToDriveSummaryDto(entry);
        return new DriveDetailsDto(
            baseDto.Name,
            baseDto.Device,
            baseDto.Model,
            baseDto.Connection,
            baseDto.Media,
            baseDto.Rotational,
            baseDto.Partitioned,
            baseDto.CapacityBytes,
            baseDto.Filesystems,
            baseDto.Summary,
            entry.Filesystems.Select(ToFilesystemDetailsDto).ToList());
    }

    private static OtherSummaryDto ToOtherSummaryDto(DiskMeasurement entry) =>
        new(
            entry.Disk.Source,
            Disks.FilesystemName(entry.Disk.Filesystem),
            entry.Disk.Paths,
            ToUsageDto(entry.Usage));

    private static FilesystemDetailsDto ToFilesystemDetailsDto(DiskMeasurement entry)
    {
        var disk = entry.Disk;
        var meta = disk.EffectiveMetadata;
        var name = disk.Source.StartsWith("/dev/", StringComparison.Ordinal) ? Path.GetFileName(disk.Source) : disk.Source;
        return new FilesystemDetailsDto(
            Name: name,
            Source: disk.Source,
            DeviceId: disk.DeviceId,
            Filesystem: Disks.FilesystemName(disk.Filesystem),
            RawFilesystem: disk.Filesystem,
            Label: meta.Label,
            PartitionName: meta.PartitionName,
            PartitionType: meta.PartitionType,
            Role: RoleId(meta.Role),
            State: DiskStateId(disk),
            Mounted: disk.Paths.Count > 0,
            Measurable: disk.IsMeasurable,
            MountPoints: disk.Paths,
            Holders: disk.EffectiveHolders,
            CapacityBytes: disk.Capacity,
            Usage: ToUsageDto(entry.Usage),
            UsageError: entry.Error);
    }

    [GeneratedRegex(@"[\x00-\x09\x0b-\x1f\x7f-\x9f]")]
    private static partial Regex ControlCharsRegex();
}
