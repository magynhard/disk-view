using System.Runtime.CompilerServices;

namespace DiskView.Core;

internal static class GirCoreInit
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        GLib.Module.Initialize();
        GObject.Module.Initialize();
        Gio.Module.Initialize();
    }
}
