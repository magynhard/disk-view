using System.Runtime.InteropServices;
using System.Text;
using DiskView.Core.Models;

namespace DiskView.Core.Storage;

public static class UdevMetadata
{
    private static readonly string[] Properties =
    [
        "ID_FS_TYPE",
        "ID_FS_LABEL_ENC",
        "ID_FS_LABEL",
        "ID_PART_ENTRY_NAME",
        "PARTNAME",
        "ID_PART_ENTRY_TYPE",
        "ID_TYPE",
        "ID_BUS",
        "ID_ATA_SATA",
    ];

    private static readonly object LoadLock = new();
    private static bool _loaded;
    private static nint _libHandle;

    private static nint EnsureLoaded()
    {
        if (_loaded)
        {
            return _libHandle;
        }

        lock (LoadLock)
        {
            if (_loaded)
            {
                return _libHandle;
            }

            foreach (var name in new[] { "libudev.so.1", "libudev.so.0", "libudev" })
            {
                if (NativeLibrary.TryLoad(name, out var handle))
                {
                    _libHandle = handle;
                    break;
                }
            }

            _loaded = true;
            return _libHandle;
        }
    }

    // Read udev's cached identification data, without probing device contents,
    // mounting filesystems, spawning commands or requiring elevated privileges.
    public static unsafe Dictionary<string, BlockMetadata> Read(IEnumerable<string> names)
    {
        var result = new Dictionary<string, BlockMetadata>(StringComparer.Ordinal);
        var lib = EnsureLoaded();
        if (lib == 0)
        {
            return result;
        }

        if (!NativeLibrary.TryGetExport(lib, "udev_new", out var pUdevNew) ||
            !NativeLibrary.TryGetExport(lib, "udev_unref", out var pUdevUnref) ||
            !NativeLibrary.TryGetExport(lib, "udev_device_new_from_subsystem_sysname", out var pDevNew) ||
            !NativeLibrary.TryGetExport(lib, "udev_device_get_property_value", out var pDevProp) ||
            !NativeLibrary.TryGetExport(lib, "udev_device_unref", out var pDevUnref))
        {
            return result;
        }

        var udevNew = (delegate* unmanaged[Cdecl]<nint>)pUdevNew;
        var udevUnref = (delegate* unmanaged[Cdecl]<nint, nint>)pUdevUnref;
        var devNew = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, nint>)pDevNew;
        var devProp = (delegate* unmanaged[Cdecl]<nint, byte*, byte*>)pDevProp;
        var devUnref = (delegate* unmanaged[Cdecl]<nint, nint>)pDevUnref;

        var context = udevNew();
        if (context == 0)
        {
            return result;
        }

        var subsystemBytes = "block\0"u8.ToArray();
        try
        {
            fixed (byte* subsystemPtr = subsystemBytes)
            {
                foreach (var name in names)
                {
                    var nameBytes = Encoding.UTF8.GetBytes(name + "\0");
                    nint device;
                    fixed (byte* namePtr = nameBytes)
                    {
                        device = devNew(context, subsystemPtr, namePtr);
                    }

                    if (device == 0)
                    {
                        continue;
                    }

                    try
                    {
                        var props = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var key in Properties)
                        {
                            var keyBytes = Encoding.UTF8.GetBytes(key + "\0");
                            byte* valuePtr;
                            fixed (byte* keyPtr = keyBytes)
                            {
                                valuePtr = devProp(device, keyPtr);
                            }

                            if (valuePtr != null)
                            {
                                var text = Marshal.PtrToStringUTF8((nint)valuePtr);
                                if (text is not null)
                                {
                                    props[key] = text;
                                }
                            }
                        }

                        result[name] = BlockMetadata.FromProperties(props);
                    }
                    finally
                    {
                        _ = devUnref(device);
                    }
                }
            }
        }
        finally
        {
            _ = udevUnref(context);
        }

        return result;
    }
}
