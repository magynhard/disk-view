using DiskView.Core.Cli;
using DiskView.Core.Models;
using DiskView.Core.Updater;

namespace DiskView;

public sealed record MainWindowOptions(
    Func<Inventory>? InventoryLoader = null,
    Func<Disk, Gio.Cancellable?, (Usage? Usage, string? Error)>? UsageLoader = null,
    UpdateState? UpdateState = null,
    RuntimeKind? UpdateRuntime = null,
    SoftwareCenterInfo? SoftwareCenter = null,
    bool AutoCheckUpdates = true,
    Func<CancellationToken, UpdateCheckResult>? UpdateChecker = null,
    Func<UpdateReleaseInfo, string, CancellationToken, Action<UpdateProgress>, string>? UpdateInstaller = null,
    Func<SoftwareCenterInfo, bool>? SoftwareCenterLauncher = null,
    Func<string, bool>? AppRelauncher = null,
    bool EnableAutoRefresh = true,
    CliCommandManager? CliCommandManager = null,
    bool AutoInstallCliCommand = true);
