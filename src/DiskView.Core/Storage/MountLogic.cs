using System.Globalization;
using System.Text;
using DiskView.Core.Models;

namespace DiskView.Core.Storage;

public static class MountLogic
{
    public static readonly IReadOnlySet<string> SystemPaths = new HashSet<string>(StringComparer.Ordinal)
    {
        "/",
        "/boot",
        "/boot/efi",
        "/efi",
        "/usr",
        "/var",
        "/home",
        "/etc",
        "/run",
        "/dev",
        "/proc",
        "/sys",
    };

    public static bool IsProtected(IEnumerable<string> paths) =>
        paths.Any(path => SystemPaths.Contains(path) || path.StartsWith("/boot/", StringComparison.Ordinal));

    public static bool IsEligible(Disk disk)
    {
        var dir = Path.GetDirectoryName(disk.Source);
        return dir == "/dev" &&
            disk.Source != "/dev/" &&
            !string.IsNullOrEmpty(disk.Filesystem) &&
            disk.Filesystem != "swap" &&
            disk.IsMeasurable &&
            !disk.EffectiveMetadata.IsEncrypted &&
            disk.State is not (DiskState.Locked or DiskState.Swap or DiskState.Mapped) &&
            disk.EffectiveHolders.Count == 0 &&
            !IsProtected(disk.Paths);
    }

    public static List<MountRequest> ForDisk(Disk disk)
    {
        if (!IsEligible(disk))
        {
            return [];
        }

        return [new MountRequest(disk, disk.Paths.Count == 0 ? MountAction.Mount : MountAction.Unmount)];
    }

    // A mixed drive mounts only its remaining filesystems. Only a drive with
    // all eligible filesystems mounted switches to the collective unmount action.
    public static List<MountRequest> ForDrive(Drive drive)
    {
        var disks = drive.Filesystems.Where(IsEligible).ToList();
        var action = disks.Any(d => d.Paths.Count == 0) ? MountAction.Mount : MountAction.Unmount;
        return disks
            .Where(d => (action == MountAction.Mount) == (d.Paths.Count == 0))
            .Select(d => new MountRequest(d, action))
            .ToList();
    }

    public static string ObjectPath(string source)
    {
        if (Path.GetDirectoryName(source) != "/dev" || source == "/dev/")
        {
            throw new ArgumentException("Expected a local block device", nameof(source));
        }

        var name = Path.GetFileName(source);
        var bytes = Encoding.UTF8.GetBytes(name);
        var sb = new StringBuilder(bytes.Length + 40);
        sb.Append("/org/freedesktop/UDisks2/block_devices/");
        foreach (var b in bytes)
        {
            if ((b >= (byte)'a' && b <= (byte)'z') ||
                (b >= (byte)'A' && b <= (byte)'Z') ||
                (b >= (byte)'0' && b <= (byte)'9'))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('_');
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }
}
