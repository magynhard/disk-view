using System.Globalization;
using DiskView.Core.Cli;
using DiskView.Core.Models;
using DiskView.Core.Preferences;
using DiskView.Core.Storage;
using DiskView.Core.Updater;
using static DiskView.Core.I18n.I18n;

namespace DiskView;

public sealed class MainWindow
{
    public Adw.ApplicationWindow Window { get; }

    private readonly Gtk.Box _rows;
    private readonly Gtk.Label _status;
    private readonly Adw.ToastOverlay _toasts;
    private readonly Adw.Banner _updateBanner;
    private readonly Dictionary<string, Adw.ExpanderRow> _driveRows = new(StringComparer.Ordinal);
    private readonly List<Gtk.Button> _mountButtons = [];
    private readonly List<Action> _sizeUpdates = [];

    private readonly Func<Inventory> _inventoryLoader;
    private readonly Func<Disk, Gio.Cancellable?, (Usage? Usage, string? Error)> _usageLoader;
    private readonly UpdateState _updateState;
    private readonly RuntimeKind _updateRuntime;
    private readonly SoftwareCenterInfo? _softwareCenter;
    private readonly bool _autoCheckUpdates;
    private readonly Func<CancellationToken, UpdateCheckResult> _updateChecker;
    private readonly Func<UpdateReleaseInfo, string, CancellationToken, Action<UpdateProgress>, string> _updateInstaller;
    private readonly Func<SoftwareCenterInfo, bool> _softwareCenterLauncher;
    private readonly Func<string, bool> _appRelauncher;
    private readonly CliCommandManager _cliCommandManager;
    private readonly bool _autoInstallCliCommand;

    private SizeUnit _sizeUnit;
    private bool _closed;
    private bool _mountBusy;
    private bool _checkingUpdates;
    private UpdateCheckResult? _pendingUpdate;

    private CancellationTokenSource _reloadCts = new();
    private CancellationTokenSource _mountCts = new();
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateInstallCts;

    public MainWindow(Adw.Application app, MainWindowOptions? options = null)
    {
        options ??= new MainWindowOptions();
        _inventoryLoader = options.InventoryLoader ?? Disks.Scan;
        _usageLoader = options.UsageLoader ?? CliReport.QueryUsage;
        _updateState = options.UpdateState ?? new UpdateState();
        _updateRuntime = options.UpdateRuntime ?? Updater.DetectRuntime();
        _softwareCenter = options.SoftwareCenter ?? (_updateRuntime == RuntimeKind.Flatpak ? Updater.DetectSoftwareCenter() : null);
        _autoCheckUpdates = options.AutoCheckUpdates;
        var rt = _updateRuntime;
        _updateChecker = options.UpdateChecker ?? (ct => Updater.CheckForUpdate(runtime: rt, cancellationToken: ct));
        _updateInstaller = options.UpdateInstaller ?? ((rel, target, ct, onProg) => Updater.InstallAppImageUpdate(rel, target, onProg, ct));
        _softwareCenterLauncher = options.SoftwareCenterLauncher ?? Updater.LaunchSoftwareCenter;
        _appRelauncher = options.AppRelauncher ?? Updater.RelaunchAppImage;
        _cliCommandManager = options.CliCommandManager ?? new CliCommandManager(runtime: _updateRuntime);
        _autoInstallCliCommand = options.AutoInstallCliCommand;

        _sizeUnit = UserPreferences.LoadSizeUnit();

        Window = Adw.ApplicationWindow.New(app);
        Window.SetTitle("Disk View");
        Window.SetDefaultSize(800, 540);
        Window.SetSizeRequest(700, 400);

        var display = Gdk.Display.GetDefault();
        if (display is not null)
        {
            Styles.Install(display);
        }

        SetupActions(app);

        var header = Adw.HeaderBar.New();
        var refreshBtn = Gtk.Button.NewFromIconName("view-refresh-symbolic");
        refreshBtn.SetTooltipText(Translate("Refresh"));
        refreshBtn.SetActionName("win.refresh");

        var menuBtn = Gtk.MenuButton.New();
        menuBtn.SetIconName("open-menu-symbolic");
        menuBtn.SetPrimary(true);
        menuBtn.SetTooltipText(Translate("Main menu"));
        var menuModel = Gio.Menu.New();
        menuModel.Append(Translate("Refresh"), "win.refresh");
        menuModel.Append(Translate("CLI Command…"), "win.cli-command");
        if (_updateRuntime != RuntimeKind.Flatpak || _softwareCenter is not null)
        {
            menuModel.Append(Translate("Check for Updates"), "win.check-updates");
        }

        menuModel.Append(Translate("About Disk View"), "win.about");
        menuModel.Append(Translate("Close"), "win.close");
        menuBtn.SetMenuModel(menuModel);
        header.PackEnd(menuBtn);
        header.PackEnd(refreshBtn);

        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        content.SetMarginTop(12);
        content.SetMarginBottom(12);
        content.SetMarginStart(16);
        content.SetMarginEnd(16);

        var heading = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var title = CreateLabel(Translate("Drives & Partitions"), "title-2");
        title.SetHexpand(true);
        title.SetValign(Gtk.Align.Center);
        heading.Append(title);

        var units = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        units.AddCssClass("linked");
        units.SetTooltipText(Translate("Size units"));
        units.SetValign(Gtk.Align.Center);

        var binary = Gtk.ToggleButton.NewWithLabel("GiB");
        binary.SetTooltipText(Translate("Gibibytes (GiB)"));
        var decimalBtn = Gtk.ToggleButton.NewWithLabel("GB");
        decimalBtn.SetTooltipText(Translate("Gigabytes (GB)"));
        decimalBtn.SetGroup(binary);
        binary.SetActive(_sizeUnit == SizeUnit.Binary);
        decimalBtn.SetActive(_sizeUnit == SizeUnit.Decimal);

        foreach (var (button, unit) in new[] { (binary, SizeUnit.Binary), (decimalBtn, SizeUnit.Decimal) })
        {
            button.OnToggled += (_, _) =>
            {
                if (button.GetActive())
                {
                    _sizeUnit = unit;
                    foreach (var update in _sizeUpdates)
                    {
                        update();
                    }

                    UserPreferences.SaveSizeUnit(unit);
                }
            };
            units.Append(button);
        }

        heading.Append(units);
        content.Append(heading);

        var explanation = CreateLabel(Translate("Used space · refreshes automatically every 15 seconds"), "dim-label");
        explanation.SetWrap(true);
        content.Append(explanation);

        _rows = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        content.Append(_rows);

        _status = Gtk.Label.New(string.Empty);
        _status.SetXalign(0.0f);
        _status.SetWrap(true);
        _status.AddCssClass("dim-label");
        _status.AddCssClass("caption");
        content.Append(_status);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);
        scroll.SetChild(content);

        _updateBanner = Adw.Banner.New(string.Empty);
        _updateBanner.SetName("update-banner");
        _updateBanner.SetUseMarkup(false);
        _updateBanner.SetRevealed(false);
        _updateBanner.OnButtonClicked += (_, _) =>
        {
            if (_pendingUpdate is { } pending)
            {
                OpenUpdateDialog(pending);
            }
        };
        StyleBannerButton(_updateBanner, "suggested-action");

        var page = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        page.Append(_updateBanner);
        page.Append(scroll);

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(header);
        toolbar.SetContent(page);

        _toasts = Adw.ToastOverlay.New();
        _toasts.SetChild(toolbar);
        Window.SetContent(_toasts);

        Window.OnCloseRequest += (_, _) =>
        {
            _closed = true;
            _reloadCts.Cancel();
            _mountCts.Cancel();
            _updateCheckCts?.Cancel();
            _updateInstallCts?.Cancel();
            return false;
        };

        if (options.EnableAutoRefresh)
        {
            GLib.Functions.TimeoutAddSeconds(GLib.Constants.PRIORITY_DEFAULT, 15, () =>
            {
                if (_closed)
                {
                    return false;
                }

                Reload();
                return true;
            });
        }

        Reload();
        ScheduleDailyUpdateCheck();
        ScheduleAutoCliCommandSync();
    }

    public void Present() => Window.Present();

    public void Reload()
    {
        if (_mountBusy || _closed)
        {
            return;
        }

        _reloadCts.Cancel();
        _reloadCts.Dispose();
        _reloadCts = new CancellationTokenSource();
        var token = _reloadCts.Token;

        try
        {
            var inventory = _inventoryLoader();
            var expanded = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (name, row) in _driveRows)
            {
                expanded[name] = row.GetExpanded();
            }

            _driveRows.Clear();
            _mountButtons.Clear();
            _sizeUpdates.Clear();

            while (_rows.GetFirstChild() is { } child)
            {
                _rows.Remove(child);
            }

            foreach (var drive in inventory.Drives)
            {
                AddDrive(drive, token, expanded.GetValueOrDefault(drive.Name, false));
            }

            if (inventory.OtherFilesystems.Count > 0)
            {
                _rows.Append(CreateLabel(Translate("Other filesystems / Network"), "heading"));
                foreach (var disk in inventory.OtherFilesystems)
                {
                    var group = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
                    AddFilesystem(group, disk, token, indented: false, _ => { });
                    AppendFrame(group);
                }
            }

            var count = inventory.Drives.Count;
            _status.SetText(Translate(
                "%{drives} · Updated %{time}",
                ("drives", TranslateCount("%{count} drive", "%{count} drives", count)),
                ("time", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.SetText(Translate("Could not read drives: %{error}", ("error", ex.Message)));
        }
    }

    public void HandleCheckUpdatesAction()
    {
        if (_updateRuntime == RuntimeKind.Flatpak)
        {
            if (_softwareCenter is { } sc && !_softwareCenterLauncher(sc))
            {
                ShowToast(Translate("Could not open %{app}.", ("app", sc.Name)));
            }

            return;
        }

        TriggerUpdateCheck(manual: true);
    }

    public void TriggerUpdateCheck(bool manual)
    {
        if (_checkingUpdates)
        {
            if (manual)
            {
                ShowToast(Translate("Checking for updates…"));
            }

            return;
        }

        _checkingUpdates = true;
        _updateCheckCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        var token = cts.Token;
        if (manual)
        {
            ShowToast(Translate("Checking for updates…"));
        }

        _ = Task.Run(() =>
        {
            UpdateCheckResult? outcome = null;
            Exception? failure = null;
            try
            {
                outcome = _updateChecker(token);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
            {
                if (_closed)
                {
                    return false;
                }

                _checkingUpdates = false;
                _updateCheckCts = null;

                if (outcome is not null)
                {
                    _updateState.RecordUpdateCheck();
                    if (outcome.UpdateAvailable && outcome.Release is { } rel)
                    {
                        _pendingUpdate = outcome;
                        _updateBanner.SetTitle(Translate("Version %{version} is available", ("version", rel.Version)));
                        _updateBanner.SetButtonLabel(Translate("Update…"));
                        StyleBannerButton(_updateBanner, "suggested-action");
                        _updateBanner.SetRevealed(true);
                        if (manual)
                        {
                            OpenUpdateDialog(outcome);
                        }
                    }
                    else
                    {
                        _pendingUpdate = null;
                        _updateBanner.SetRevealed(false);
                        if (manual)
                        {
                            ShowToast(Translate("Disk View is up to date (%{version}).", ("version", outcome.CurrentVersion)));
                        }
                    }
                }
                else if (manual && !token.IsCancellationRequested)
                {
                    ShowToast(Translate("Could not check for updates: %{reason}", ("reason", failure?.Message ?? string.Empty)));
                }

                return false;
            });
        });
    }

    private void SetupActions(Adw.Application app)
    {
        var refresh = Gio.SimpleAction.New("refresh", null);
        refresh.OnActivate += (_, _) => Reload();
        Window.AddAction(refresh);

        var cliCommand = Gio.SimpleAction.New("cli-command", null);
        cliCommand.OnActivate += (_, _) => CliCommandDialog.Present(Window, _cliCommandManager, () => _closed, ShowToast);
        Window.AddAction(cliCommand);

        var checkUpdates = Gio.SimpleAction.New("check-updates", null);
        checkUpdates.OnActivate += (_, _) => HandleCheckUpdatesAction();
        Window.AddAction(checkUpdates);

        var about = Gio.SimpleAction.New("about", null);
        about.OnActivate += (_, _) => ShowAbout();
        Window.AddAction(about);

        var close = Gio.SimpleAction.New("close", null);
        close.OnActivate += (_, _) => Window.Close();
        Window.AddAction(close);

        app.SetAccelsForAction("win.refresh", ["<Primary>r"]);
        app.SetAccelsForAction("win.about", ["F1"]);
        app.SetAccelsForAction("win.close", ["<Primary>w"]);
    }

    private void ShowAbout()
    {
        var about = Adw.AboutDialog.New();
        about.SetApplicationName("Disk View");
        about.SetApplicationIcon(Metadata.AppId);
        about.SetVersion(Metadata.Version);
        about.SetDeveloperName(Metadata.Author);
        about.SetDevelopers([$"{Metadata.Author} <{Metadata.AuthorEmail}>"]);
        about.SetWebsite($"https://github.com/{Metadata.GitHubRepo}");
        about.SetIssueUrl($"https://github.com/{Metadata.GitHubRepo}/issues");
        about.SetComments(Translate("Drives, partitions and disk usage at a glance.\nBuilt with C#, GTK4 and libadwaita."));
        about.SetLicenseType(Gtk.License.MitX11);
        about.SetCopyright($"© 2026 {Metadata.Author}");
        about.Present(Window);
    }

    private static Gtk.Label CreateLabel(string text, string? style = null)
    {
        var widget = Gtk.Label.New(text);
        widget.SetXalign(0.0f);
        if (!string.IsNullOrEmpty(style))
        {
            widget.AddCssClass(style);
        }

        return widget;
    }

    private void AppendFrame(Gtk.Widget child)
    {
        var frame = Gtk.Frame.New(null);
        frame.SetChild(child);
        _rows.Append(frame);
    }

    private static (Gtk.Box Box, Gtk.ProgressBar Bar, Gtk.Label Info, Gtk.Box Line, Gtk.Label Details) UsageRow(
        string title,
        string metadata,
        bool indented = false)
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 5);
        box.SetMarginTop(10);
        box.SetMarginBottom(10);
        box.SetMarginStart(indented ? 32 : 12);
        box.SetMarginEnd(12);

        var line = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var name = CreateLabel(title, "heading");
        name.SetHexpand(true);
        name.SetEllipsize(Pango.EllipsizeMode.End);
        name.SetTooltipText(title);
        line.Append(name);

        var details = CreateLabel(metadata, "dim-label");
        details.AddCssClass("caption");
        line.Append(details);
        box.Append(line);

        var bar = Gtk.ProgressBar.New();
        box.Append(bar);

        var info = CreateLabel(Translate("Reading …"), "caption");
        info.SetWrap(true);
        box.Append(info);

        return (box, bar, info, line, details);
    }

    private string FormatBytes(ulong bytes) => ByteFormatter.FormatBytes(bytes, _sizeUnit);

    private void TrackSizeUpdate(Action update)
    {
        _sizeUpdates.Add(update);
        update();
    }

    private Gtk.Button MountButton(
        IReadOnlyList<MountRequest> requests,
        bool collective = false,
        bool systemFilesystem = false,
        bool mounted = false)
    {
        var unmount = requests.Count > 0 ? requests[0].Action == MountAction.Unmount : mounted;
        var button = Gtk.Button.NewFromIconName(unmount ? "media-eject-symbolic" : "media-playback-start-symbolic");
        button.AddCssClass("flat");
        button.SetValign(Gtk.Align.Center);
        button.SetSensitive(requests.Count > 0 && !_mountBusy);
        button.SetTooltipText(
            systemFilesystem
                ? Translate("System filesystems cannot be unmounted here.")
                : requests.Count == 0
                    ? Translate("No mountable filesystem")
                    : collective
                        ? (unmount ? Translate("Unmount all filesystems") : Translate("Mount all filesystems"))
                        : (unmount ? Translate("Unmount filesystem") : Translate("Mount filesystem")));
        button.OnClicked += (_, _) => StartMount(requests, button);
        _mountButtons.Add(button);
        return button;
    }

    private void StartMount(IReadOnlyList<MountRequest> requests, Gtk.Button button)
    {
        if (_mountBusy || _closed || requests.Count == 0)
        {
            return;
        }

        _mountBusy = true;
        foreach (var widget in _mountButtons)
        {
            widget.SetSensitive(false);
        }

        var spinner = Gtk.Spinner.New();
        spinner.Start();
        button.SetChild(spinner);
        _status.SetText(requests[0].Action == MountAction.Mount
            ? Translate("Mounting filesystems …")
            : Translate("Unmounting filesystems …"));

        var token = _mountCts.Token;
        _ = Task.Run(() =>
        {
            var errors = new MountService().RunSync(requests, token);
            GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
            {
                _mountBusy = false;
                if (_closed)
                {
                    return false;
                }

                Reload();
                if (errors.Count == 0)
                {
                    _toasts.AddToast(Adw.Toast.New(Translate("Filesystem operation completed")));
                }
                else
                {
                    var dialog = Adw.AlertDialog.New(
                        Translate("Filesystem operation failed"),
                        Translate("The following operations failed:\n%{errors}", ("errors", string.Join('\n', errors))));
                    dialog.AddResponse("close", Translate("Close"));
                    dialog.SetDefaultResponse("close");
                    dialog.SetCloseResponse("close");
                    dialog.Present(Window);
                }

                return false;
            });
        });
    }

    private static void SetBar(Gtk.ProgressBar bar, double fraction)
    {
        bar.SetFraction(fraction);
        if (fraction >= 0.9)
        {
            bar.AddCssClass("disk-usage-critical");
        }
        else
        {
            bar.RemoveCssClass("disk-usage-critical");
        }
    }

    private void AddDrive(Drive drive, CancellationToken token, bool expanded)
    {
        var title = string.IsNullOrEmpty(drive.Model) ? drive.Name : $"{drive.Name} · {drive.Model}";
        var media = drive.MediaDescription;
        if (!string.IsNullOrEmpty(media))
        {
            title += $" · {media}";
        }

        var filesystems = drive.Filesystems
            .Select(d => Disks.FilesystemName(d.Filesystem))
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (filesystems.Count > 0)
        {
            title += " · " + string.Join(", ", filesystems);
        }

        if (!drive.Partitioned && drive.Filesystems.Count > 0 && drive.Filesystems[0].Paths.Count > 0)
        {
            title += $" · {string.Join(", ", drive.Filesystems[0].Paths)}";
        }

        var row = Adw.ExpanderRow.New();
        row.SetTitle(title);
        row.SetUseMarkup(false);
        row.SetSubtitleLines(3);
        row.SetTitleLines(1);

        var icon = drive.Connection is "USB" or "SD/MMC"
            ? "drive-removable-media-symbolic"
            : drive.Rotational == false
                ? "drive-harddisk-solidstate-symbolic"
                : "drive-harddisk-symbolic";
        row.AddPrefix(Gtk.Image.NewFromIconName(icon));

        var bar = Gtk.ProgressBar.New();
        bar.SetSizeRequest(90, -1);
        bar.SetValign(Gtk.Align.Center);
        row.AddSuffix(bar);

        var requests = MountLogic.ForDrive(drive);
        var systemFilesystem = requests.Count == 0 && drive.Filesystems.Any(d => MountLogic.IsProtected(d.Paths));
        var anyMounted = drive.Filesystems.Any(d => d.Paths.Count > 0);
        row.AddSuffix(MountButton(requests, collective: true, systemFilesystem: systemFilesystem, mounted: anyMounted));

        _driveRows[drive.Name] = row;
        var usages = new Usage?[drive.Filesystems.Count];
        TrackSizeUpdate(() => UpdateSummary(drive, usages, bar, row));

        for (var i = 0; i < drive.Filesystems.Count; i++)
        {
            var index = i;
            var disk = drive.Filesystems[i];
            if (drive.Partitioned)
            {
                var partition = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
                AddFilesystem(partition, disk, token, indented: true, usage =>
                {
                    usages[index] = usage;
                    UpdateSummary(drive, usages, bar, row);
                });
                row.AddRow(partition);
            }
            else if (disk.Paths.Count == 0)
            {
                TrackSizeUpdate(() =>
                {
                    var capacity = Translate("%{size} total", ("size", FormatBytes(drive.Capacity)));
                    var status = Translate("%{state} · Usage unknown", ("state", DiskStatus(disk)));
                    row.SetSubtitle($"{capacity}\n{status}");
                });
            }
            else
            {
                // A filesystem directly on a disk does not need a duplicate child row.
                QueryUsageAsync(disk, token, (usage, error) =>
                {
                    usages[index] = usage;
                    UpdateSummary(drive, usages, bar, row);
                    TrackSizeUpdate(() =>
                    {
                        var parts = new[] { string.Join(", ", disk.Paths), disk.Filesystem, error, row.GetSubtitle() ?? string.Empty }
                            .Where(s => !string.IsNullOrEmpty(s));
                        row.SetTooltipText(string.Join(" · ", parts));
                    });
                });
            }
        }

        row.SetEnableExpansion(drive.Partitioned);
        row.SetExpanded(expanded && drive.Partitioned);

        var group = Adw.PreferencesGroup.New();
        group.Add(row);
        _rows.Append(group);
    }

    private void UpdateSummary(Drive drive, Usage?[] usages, Gtk.ProgressBar bar, Adw.ExpanderRow row)
    {
        var summary = Summary.ForDrive(drive, usages);
        SetBar(bar, summary.Fraction);

        string text;
        if (summary.KnownCount == 0)
        {
            text = drive.Filesystems.All(d => d.Paths.Count == 0) &&
                   drive.Filesystems.Any(d => d.State == DiskState.NotMounted && !string.IsNullOrEmpty(d.Filesystem))
                ? Translate("Not mounted · usage unavailable")
                : Translate("Usage unknown · no measurable filesystems");
        }
        else
        {
            var pct = Math.Round(summary.Fraction * 100.0, 1, MidpointRounding.AwayFromZero);
            text = summary.IsComplete
                ? Translate("%{size} used (%{percent} %%)", ("size", FormatBytes(summary.Used)), ("percent", pct))
                : Translate("At least %{size} used (%{percent} %%)", ("size", FormatBytes(summary.Used)), ("percent", pct));
            text += "\n" + Translate("%{size} available", ("size", FormatBytes(summary.Available)));
            if (summary.Reserved > 0)
            {
                text += " · " + Translate("%{size} reserved", ("size", FormatBytes(summary.Reserved)));
            }

            if (!summary.IsComplete)
            {
                text += " · " + Translate("%{known}/%{total} measured", ("known", summary.KnownCount), ("total", summary.FilesystemCount));
            }
        }

        var capacity = Translate("%{size} total", ("size", FormatBytes(drive.Capacity)));
        var subtitle = $"{capacity} · {text}";
        row.SetSubtitle(subtitle);

        var tooltip = subtitle + "\n" + Translate("Usage is relative to the full drive capacity. Unmounted or multi-device filesystems are excluded from the total. Unpartitioned space is not available filesystem space.");
        if (drive.Filesystems.Any(d => !d.IsMeasurable))
        {
            tooltip += "\n" + Translate("Microsoft reserved partitions have no filesystem and are excluded from usage totals.");
        }

        row.SetTooltipText(tooltip);
        bar.SetTooltipText(tooltip);
    }

    private void AddFilesystem(Gtk.Box group, Disk disk, CancellationToken token, bool indented, Action<Usage?> onUsage)
    {
        var name = disk.Source.StartsWith("/dev/", StringComparison.Ordinal) ? Path.GetFileName(disk.Source) : disk.Source;
        var role = PartitionRoleLabel(disk.EffectiveMetadata.Role);
        var descParts = new[] { disk.EffectiveMetadata.Label, role }
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var description = descParts.Count > 0 ? string.Join(" · ", descParts) : disk.EffectiveMetadata.PartitionName;
        var title = string.Join(" · ", new[] { name, description, string.Join(", ", disk.Paths) }.Where(s => !string.IsNullOrEmpty(s)));

        var (box, bar, info, line, details) = UsageRow(title, string.Empty, indented);
        TrackSizeUpdate(() =>
        {
            var metaParts = new[]
            {
                Disks.FilesystemName(disk.Filesystem),
                disk.Capacity is { } cap ? FormatBytes(cap) : string.Empty,
            }.Where(s => !string.IsNullOrEmpty(s));
            details.SetText(string.Join(" · ", metaParts));
        });

        line.Append(MountButton(
            MountLogic.ForDisk(disk),
            systemFilesystem: MountLogic.IsProtected(disk.Paths),
            mounted: disk.Paths.Count > 0));

        var tooltipParts = new[] { title, disk.Source, role, disk.EffectiveMetadata.PartitionName, disk.EffectiveMetadata.PartitionType }
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal);
        box.SetTooltipText(string.Join('\n', tooltipParts));
        group.Append(box);

        if (disk.Paths.Count == 0)
        {
            bar.SetVisible(false);
            info.SetText(!disk.IsMeasurable
                ? Translate("Reserved partition · no filesystem")
                : Translate("%{state} · Usage unknown", ("state", DiskStatus(disk))));
            if (disk.IsMeasurable && disk.State == DiskState.NotMounted)
            {
                info.SetTooltipText(Translate("Mount this filesystem to read its disk usage."));
            }

            return;
        }

        QueryUsageAsync(disk, token, (usage, error) =>
        {
            if (usage is { } measured)
            {
                TrackSizeUpdate(() =>
                {
                    SetBar(bar, measured.Fraction);
                    var pct = Math.Round(measured.Fraction * 100.0, 1, MidpointRounding.AwayFromZero);
                    var text = Translate("%{size} used (%{percent} %%)", ("size", FormatBytes(measured.Used)), ("percent", pct));
                    text += " · " + Translate("%{size} available", ("size", FormatBytes(measured.Available)));
                    if (disk.Capacity is null)
                    {
                        text += " · " + Translate("%{size} total", ("size", FormatBytes(measured.Total)));
                    }

                    if (measured.Reserved > 0)
                    {
                        text += " · " + Translate("%{size} reserved", ("size", FormatBytes(measured.Reserved)));
                    }

                    info.SetText(text);
                    var size = Translate("%{size} filesystem size", ("size", FormatBytes(measured.Total)));
                    info.SetTooltipText($"{disk.Source} · {size}\n{text}");
                });
            }
            else
            {
                bar.SetVisible(false);
                info.SetText(Translate("Usage unavailable"));
                info.SetTooltipText(error);
            }

            onUsage(usage);
        });
    }

    private static string DiskStatus(Disk disk) => disk.State switch
    {
        DiskState.NotMounted => Translate("Not mounted"),
        DiskState.Mapped => Translate("Used by %{devices}", ("devices", string.Join(", ", disk.EffectiveHolders))),
        DiskState.Swap => Translate("Swap (active)"),
        DiskState.Locked => Translate("Encrypted (locked)"),
        _ => Translate("Not mounted"),
    };

    private static string PartitionRoleLabel(PartitionRole role) => role switch
    {
        PartitionRole.MicrosoftReserved => Translate("Microsoft reserved (MSR)"),
        PartitionRole.MicrosoftData => Translate("Microsoft basic data"),
        PartitionRole.WindowsRecovery => Translate("Windows recovery"),
        PartitionRole.EfiSystem => Translate("EFI system partition"),
        _ => string.Empty,
    };

    private void QueryUsageAsync(Disk disk, CancellationToken token, Action<Usage?, string> onResult)
    {
        _ = Task.Run(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var cancellable = Gio.Cancellable.New();
            using var reg = token.Register(() =>
            {
                try
                {
                    cancellable.Cancel();
                }
                catch
                {
                }
            });

            var (usage, error) = _usageLoader(disk, cancellable);
            if (token.IsCancellationRequested || cancellable.IsCancelled())
            {
                return;
            }

            GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
            {
                if (_closed || token.IsCancellationRequested)
                {
                    return false;
                }

                onResult(usage, error ?? string.Empty);
                return false;
            });
        });
    }

    private static void StyleBannerButton(Gtk.Widget widget, string cssClass)
    {
        if (widget is Gtk.Button)
        {
            widget.AddCssClass(cssClass);
        }

        var child = widget.GetFirstChild();
        while (child is not null)
        {
            StyleBannerButton(child, cssClass);
            child = child.GetNextSibling();
        }
    }

    private void ShowToast(string message)
    {
        var toast = Adw.Toast.New(message);
        toast.SetTimeout(4);
        _toasts.AddToast(toast);
    }

    private void ScheduleDailyUpdateCheck()
    {
        if (!_autoCheckUpdates || _updateRuntime != RuntimeKind.AppImage)
        {
            return;
        }

        if (!Updater.IsCheckDue(_updateState.LastUpdateCheckAt))
        {
            return;
        }

        TriggerUpdateCheck(manual: false);
    }

    private void ScheduleAutoCliCommandSync()
    {
        if (!_autoInstallCliCommand)
        {
            return;
        }

        var manager = _cliCommandManager;
        _ = Task.Run(() => manager.SyncOnStartup());
    }

    private void OpenUpdateDialog(UpdateCheckResult result)
    {
        UpdateDialogs.PresentUpdateDialog(
            Window,
            result,
            () => _closed,
            _updateInstaller,
            _appRelauncher,
            cts => _updateInstallCts = cts,
            () =>
            {
                _pendingUpdate = null;
                _updateBanner.SetRevealed(false);
            },
            ShowToast);
    }
}
