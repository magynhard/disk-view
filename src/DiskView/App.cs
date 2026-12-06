using DiskView.Core.I18n;

namespace DiskView;

public sealed class DiskViewApp
{
    public Adw.Application Application { get; }
    public MainWindow? ActiveMainWindow { get; private set; }

    public DiskViewApp(MainWindowOptions? options = null)
    {
        I18n.Setup();
        Metadata.RegisterResources();

        Application = Adw.Application.New(Metadata.AppId, Gio.ApplicationFlags.FlagsNone);
        Application.OnActivate += (_, _) =>
        {
            I18n.BindToolkitDomains();
            var display = Gdk.Display.GetDefault();
            if (display is not null)
            {
                var theme = Gtk.IconTheme.GetForDisplay(display);
                theme.AddResourcePath("/de/magynhard/DiskView/icons");
            }

            Gtk.Window.SetDefaultIconName(Metadata.AppId);

            if (Application.GetActiveWindow() is { } existing)
            {
                existing.Present();
                return;
            }

            ActiveMainWindow = new MainWindow(Application, options);
            ActiveMainWindow.Present();
        };
    }

    public int Run(string[] args) => Application.RunWithSynchronizationContext(args);
}
