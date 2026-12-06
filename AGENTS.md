# Disk View

C# (.NET 10) + GTK4/libadwaita disk usage overview for Linux (ported from the
legacy Crystal codebase preserved on `legacy-cr`). Use English for code,
documentation, release notes and commit messages. Follow the existing
conventional commit style. Default branch: `master`; application ID:
`de.magynhard.DiskView`.

## Architecture & Development

- `src/DiskView.Core/`: GTK-free domain models, read-only Linux storage
  discovery, UDisks2 mount/unmount service, CLI, preferences, i18n and updater.
  May reference `GirCore.Gio-2.0` (GLib/GIO D-Bus and filesystem usage queries)
  but MUST NEVER reference `GirCore.Gtk-4.0` or `GirCore.Adw-1`, so headless CLI
  and unit tests work without a display server.
  - `Models/DiskModels.cs`: immutable records (`Drive`, `Disk`, `BlockDevice`,
    `BlockMetadata`, `Usage`, `Summary`, `Inventory`) and `ByteFormatter`.
  - `Storage/Disks.cs`: mountinfo parsing, sysfs hierarchy, swaps and usage
    totals; reads `/proc` and `/sys` sequentially without trusting `st_size`.
  - `Storage/UdevMetadata.cs`: cached `libudev` identification via
    `NativeLibrary.TryLoad`; do not probe raw devices.
  - `Storage/PlatformPaths.cs`: native/Flatpak host-path mapping and POSIX
    `realpath(3)`.
  - `Storage/MountLogic.cs` & `Storage/MountService.cs`: system-path protection,
    collective drive mount/unmount planning, and sequential UDisks2 D-Bus calls
    with normal polkit authorization.
  - `Preferences/Preferences.cs`: atomic unit persistence (`GB`/`GiB`) under the
    application's XDG config directory.
  - `I18n/I18n.cs`: gettext integration via `[LibraryImport]` against
    `libc`/`libintl` (`setlocale`, `bindtextdomain`, `bind_textdomain_codeset`,
    `dgettext`, `dngettext`) supporting `%{name}` placeholders and `%%` escaping
    for all 44 `.po` catalogs in `po/LINGUAS`.
  - `Json/DiskViewJsonContext.cs`: `System.Text.Json` source generator context
    (`[JsonSerializable]`).
  - `Updater/`: runtime detection (`AppImage`, `Flatpak`, `Native`), 24-hour
    startup cooldown, GitHub Releases check and streaming downloads via `.NET
    HttpClient`, `SHA256` verification, atomic `$APPIMAGE` replacement (in-process
    or via `pkexec`), relaunch, and host GNOME Software / Discover detection for
    Flatpak builds.
  - `Cli/CliReport.cs` & `Cli/CliRunner.cs`: non-interactive CLI (`--help`,
    `--version`, `--summary`, `--details`, `--format=text|json`,
    `--units=gb|gib`, `--check-update`, `--self-update --yes`).
- `src/DiskView/`: native GTK4/libadwaita GUI and application entry point
  (`App.cs`, `MainWindow.cs`, `UpdateDialogs.cs`, `Metadata.cs`, `Styles.cs`).
- `tests/DiskView.Tests/`: deterministic xUnit unit tests (including 10-language
  gettext catalog and plural form checks).
- `tests/DiskView.SmokeTests/`: Xvfb GTK4/libadwaita GUI smoke test.
- `Directory.Build.props` (`<Version>`) and `src/DiskView.Core/VersionInfo.cs`
  are the version sources. Keep the newest AppStream release in
  `data/de.magynhard.DiskView.metainfo.xml` synchronized.

Relevant checks:

```sh
make build
make test
make test-packaging
make test-ui
dotnet format DiskView.sln --verify-no-changes
make validate-metadata
python3 scripts/packaging.py verify
git diff --check
```

Preserve asynchronous queries, cancellation and expanded groups. Changing
display units must only reformat measured bytes, not rescan devices. Test UI
changes with a graphical session or Xvfb; isolate `XDG_CONFIG_HOME` when testing
preferences. Mount/unmount actions use UDisks2 and normal polkit authorization.

## GTK4 & Gir.Core Binding Conventions (Mandatory)

### Strictly GTK4 + latest Gir.Core — NEVER GTK3 / GtkSharp

- **ALWAYS** use the latest stable **`GirCore.Adw-1`** NuGet package (and its
  transitive `GirCore.Gtk-4.0`, `GirCore.Gio-2.0`, `GirCore.Gdk-4.0`,
  `GirCore.GLib-2.0` packages) targeting GTK4 and libadwaita 1.
- **NEVER** install, reference, or import legacy GTK3 or **GtkSharp** packages
  (`GtkSharp`, `GdkSharp`, `GLibSharp`, `AtkSharp`, `PangoSharp`, `CairoSharp`)
  or use GTK3-era APIs (`PackStart`, `PackEnd`, `Add`, `ShowAll`,
  `MessageDialog`, `Dialog.Run`, `Application.Invoke`).
- Target classic `.NET 10` (`net10.0`) without NativeAOT (`PublishAot` is not
  used).

### Golden rule for Gir.Core API lookups: do not guess

Inspect actual exported Gir.Core types and member signatures under
`~/.nuget/packages/gircore.*/0.8.1/lib/net10.0/*.dll` before making fixes.

### Required conventions

1. **GTK4 + libadwaita only:** Use `box.Append(widget)`,
   `window.SetContent(widget)`, `container.SetChild(widget)`, and
   `Adw.AlertDialog` / `Adw.Dialog` instead of deprecated GTK3 APIs.
2. **Thread safety:** GTK4 is not thread-safe. Never touch widgets from
   `Task.Run` or thread-pool callbacks; marshal every UI update back to the GTK
   main loop via `GLib.Functions.IdleAdd`.
3. **Linux pseudo-files & native env vars:** Never use `File.ReadAllBytes` on
   `/sys/` or `/proc/` files; read sequentially via `FileStream`/`StreamReader`.
   Keep `GirCoreInit` (`GLib`/`GObject`/`Gio.Module.Initialize()`) in
   `DiskView.Core`. Call libc `setenv(3)` / `unsetenv(3)` in addition to
   `Environment.SetEnvironmentVariable` whenever native libraries (`libintl`)
   must observe updated environment variables in-process.

## Releases

The full process is in [doc/packaging.md](doc/packaging.md#github-releases).
Never create tags, GitHub releases, or Flatpak repository publications unless
explicitly requested.
