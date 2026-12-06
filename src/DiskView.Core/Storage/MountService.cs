using System.Text;
using System.Text.RegularExpressions;
using DiskView.Core.Models;
using static DiskView.Core.I18n.I18n;

namespace DiskView.Core.Storage;

public sealed partial class MountService
{
    private const int DBusTimeoutMs = 120_000;

    public List<string> RunSync(IReadOnlyList<MountRequest> requests, CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        if (requests.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return errors;
        }

        var cancellable = Gio.Cancellable.New();
        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                cancellable.Cancel();
            }
            catch
            {
                // Ignore race during cancellation.
            }
        });

        Gio.DBusConnection connection;
        try
        {
            connection = Gio.Functions.BusGetSync(Gio.BusType.System, cancellable);
        }
        catch (Exception ex)
        {
            errors.Add(CleanErrorText(ex));
            return errors;
        }

        foreach (var request in requests)
        {
            if (cancellationToken.IsCancellationRequested || cancellable.IsCancelled())
            {
                break;
            }

            var path = MountLogic.ObjectPath(request.Disk.Source);
            List<string>? points = null;
            try
            {
                using var getAllParams = GLib.Variant.Parse(null, "('org.freedesktop.UDisks2.Filesystem',)", null, null);
                using var reply = connection.CallSync(
                    "org.freedesktop.UDisks2",
                    path,
                    "org.freedesktop.DBus.Properties",
                    "GetAll",
                    getAllParams,
                    null,
                    Gio.DBusCallFlags.AllowInteractiveAuthorization,
                    DBusTimeoutMs,
                    cancellable);

                using var props = reply.GetChildValue(0);
                points = ReadMountPoints(props);

                if (!MountLogic.IsEligible(request.Disk) || MountLogic.IsProtected(points))
                {
                    throw new InvalidOperationException(Translate("This filesystem cannot be mounted or unmounted here."));
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{request.Disk.Source}: {CleanErrorText(ex)}");
                continue;
            }

            if (points is not null &&
                ((request.Action == MountAction.Mount) == (points.Count == 0)) &&
                !MountLogic.IsProtected(points) &&
                MountLogic.IsEligible(request.Disk))
            {
                var method = request.Action == MountAction.Mount ? "Mount" : "Unmount";
                var dismissed = false;
                try
                {
                    // No force or no-user-interaction flags: UDisks/polkit provides the
                    // normal system authorization flow and rejects busy filesystems.
                    using var options = GLib.Variant.Parse(null, "(@a{sv} {},)", null, null);
                    using var _ = connection.CallSync(
                        "org.freedesktop.UDisks2",
                        path,
                        "org.freedesktop.UDisks2.Filesystem",
                        method,
                        options,
                        null,
                        Gio.DBusCallFlags.AllowInteractiveAuthorization,
                        DBusTimeoutMs,
                        cancellable);
                }
                catch (Exception ex)
                {
                    errors.Add($"{request.Disk.Source}: {CleanErrorText(ex)}");
                    dismissed = (ex.Message ?? string.Empty).Contains("org.freedesktop.UDisks2.Error.NotAuthorizedDismissed", StringComparison.Ordinal);
                }

                if (dismissed)
                {
                    // Do not immediately open another authorization dialog after the
                    // user explicitly dismissed the current one.
                    break;
                }
            }
        }

        return errors;
    }

    private static List<string> ReadMountPoints(GLib.Variant properties)
    {
        var points = properties.LookupValue("MountPoints", null);
        if (points is null || points.Handle.IsInvalid)
        {
            throw new InvalidOperationException(Translate("The filesystem is no longer available."));
        }

        using (points)
        {
            var count = (int)points.NChildren();
            var result = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                using var entry = points.GetChildValue((nuint)i);
                var len = (int)entry.NChildren();
                using var ms = new MemoryStream(len);
                for (var j = 0; j < len; j++)
                {
                    using var byteVariant = entry.GetChildValue((nuint)j);
                    var b = byteVariant.GetByte();
                    if (b != 0)
                    {
                        ms.WriteByte(b);
                    }
                }

                result.Add(Encoding.UTF8.GetString(ms.ToArray()));
            }

            return result;
        }
    }

    private static string CleanErrorText(Exception ex)
    {
        var raw = string.IsNullOrEmpty(ex.Message) ? Translate("UDisks2 is unavailable.") : ex.Message;
        return DBusErrorPrefixRegex().Replace(raw, string.Empty);
    }

    [GeneratedRegex(@"^GDBus\.Error:[^:]+:\s*")]
    private static partial Regex DBusErrorPrefixRegex();
}
