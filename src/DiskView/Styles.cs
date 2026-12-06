namespace DiskView;

public static class Styles
{
    private static Gtk.CssProvider? _provider;

    public static void Install(Gdk.Display display)
    {
        var css = Metadata.LoadStyleSheet();
        var provider = Gtk.CssProvider.New();
        provider.LoadFromString(css);
        Gtk.StyleContext.AddProviderForDisplay(display, provider, Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION);
        _provider = provider;
    }
}
