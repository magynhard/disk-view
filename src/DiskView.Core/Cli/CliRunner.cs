using System.Text.Json;
using System.Text.Json.Serialization;
using DiskView.Core.Json;
using DiskView.Core.Models;
using DiskView.Core.Storage;
using DiskView.Core.Updater;

namespace DiskView.Core.Cli;

public sealed record CliCheckUpdateDto(
    [property: JsonPropertyName("current_version")] string CurrentVersion,
    [property: JsonPropertyName("latest_version")] string? LatestVersion,
    [property: JsonPropertyName("update_available")] bool UpdateAvailable,
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("can_self_update")] bool CanSelfUpdate,
    [property: JsonPropertyName("release_url")] string? ReleaseUrl,
    [property: JsonPropertyName("asset_name")] string? AssetName,
    [property: JsonPropertyName("notes")] string? Notes);

public sealed record CliSelfUpdateUpToDateDto(
    [property: JsonPropertyName("updated")] bool Updated,
    [property: JsonPropertyName("current_version")] string CurrentVersion,
    [property: JsonPropertyName("message")] string Message);

public sealed record CliSelfUpdateDoneDto(
    [property: JsonPropertyName("updated")] bool Updated,
    [property: JsonPropertyName("previous_version")] string PreviousVersion,
    [property: JsonPropertyName("new_version")] string NewVersion,
    [property: JsonPropertyName("appimage_path")] string AppImagePath);

public static class CliRunner
{
    public const string HelpText = """
        Usage: disk-view [OPTION]

        With no options, open the graphical application.

          --help                       Show this help.
          --version                    Print the version number.
          --summary                    Print a compact overview of drives and filesystems.
          --details                    Print a detailed report including all partitions,
                                       volume labels, mount points, and usage figures.
          --format=text|json           Set the output format (default: text).
          --units=gb|gib               Set size units for text output (default: gb).
          --check-update               Check GitHub Releases for a newer Disk View version.
          --self-update                Download, SHA-256 verify, and replace the running AppImage.
          --yes                        Confirm --self-update without interactive prompts.
          --cli-command                Inspect or manage the 'disk-view' shell command wrapper.
          --install                    Install or update 'disk-view' in ~/.local/bin (with --cli-command).
          --system                     Target /usr/local/bin via pkexec (with --cli-command --install).
          --remove                     Remove managed 'disk-view' wrapper(s) (with --cli-command).

        Disk View does not mount, unmount, or request elevated privileges for reports on the command line.

        Examples:
          disk-view --summary
          disk-view --details
          disk-view --details --format=json
          disk-view --details --units=gib
          disk-view --check-update --format=json
          disk-view --self-update --yes
          disk-view --cli-command --install
          disk-view --cli-command --install --system
          disk-view --cli-command --remove
        """;

    public static int Run(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        Func<Inventory>? inventoryLoader = null,
        Func<Disk, (Usage? Usage, string? Error)>? usageLoader = null,
        Func<UpdateCheckResult>? updateChecker = null,
        Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? updateInstaller = null,
        CliCommandManager? cliCommandManager = null)
    {
        if (args.Count == 1 && args[0] == "--help")
        {
            output.WriteLine(HelpText);
            return 0;
        }

        if (args.Count == 1 && args[0] == "--version")
        {
            output.WriteLine(VersionInfo.Version);
            return 0;
        }

        string? report = null;
        string? format = null;
        SizeUnit? units = null;
        string? updateMode = null;
        var assumeYes = false;
        var cliCommandMode = false;
        var cliInstall = false;
        var cliRemove = false;
        var cliSystem = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--summary":
                case "--details":
                    if (report is not null)
                    {
                        return UsageError(error, "Choose exactly one of --summary and --details.");
                    }

                    report = arg;
                    break;
                case "--check-update":
                case "--self-update":
                    if (updateMode is not null)
                    {
                        return UsageError(error, "Choose only one of --check-update and --self-update.");
                    }

                    updateMode = arg;
                    break;
                case "--yes":
                    assumeYes = true;
                    break;
                case "--cli-command":
                    cliCommandMode = true;
                    break;
                case "--install":
                    cliInstall = true;
                    break;
                case "--remove":
                    cliRemove = true;
                    break;
                case "--system":
                    cliSystem = true;
                    break;
                case "--format=text":
                case "--format=json":
                    if (format is not null)
                    {
                        return UsageError(error, "Specify --format only once.");
                    }

                    format = arg;
                    break;
                case "--units=gb":
                case "--units=gib":
                    if (units is not null)
                    {
                        return UsageError(error, "Specify --units only once.");
                    }

                    units = arg == "--units=gib" ? SizeUnit.Binary : SizeUnit.Decimal;
                    break;
                case "--help":
                case "--version":
                    return UsageError(error, $"{arg} must be used on its own.");
                default:
                    var message = arg.StartsWith("--format", StringComparison.Ordinal)
                        ? "Expected --format=text or --format=json."
                        : arg.StartsWith("--units", StringComparison.Ordinal)
                            ? "Expected --units=gb or --units=gib."
                            : $"Unknown option or argument: \"{arg}\".";
                    return UsageError(error, message);
            }
        }

        if (cliCommandMode)
        {
            if (report is not null || updateMode is not null)
            {
                return UsageError(error, "--cli-command cannot be combined with report or update options.");
            }

            if (units is not null)
            {
                return UsageError(error, "--units cannot be combined with --cli-command.");
            }

            if (assumeYes)
            {
                return UsageError(error, "--yes is only valid with --self-update.");
            }

            if (cliInstall && cliRemove)
            {
                return UsageError(error, "Cannot combine --install and --remove.");
            }

            if (cliSystem && !cliInstall)
            {
                return UsageError(error, "--system requires --install.");
            }

            return HandleCliCommand(
                cliInstall,
                cliRemove,
                cliSystem,
                format == "--format=json",
                output,
                error,
                cliCommandManager);
        }

        if (cliInstall || cliRemove || cliSystem)
        {
            return UsageError(error, "--install, --remove, and --system require --cli-command.");
        }

        if (updateMode is not null)
        {
            if (report is not null)
            {
                return UsageError(error, $"{updateMode} cannot be combined with {report}.");
            }

            if (units is not null)
            {
                return UsageError(error, $"--units cannot be combined with {updateMode}.");
            }

            if (assumeYes && updateMode != "--self-update")
            {
                return UsageError(error, "--yes is only valid with --self-update.");
            }

            return HandleUpdateCommand(
                updateMode == "--self-update",
                assumeYes,
                format == "--format=json",
                output,
                error,
                updateChecker,
                updateInstaller);
        }

        if (assumeYes)
        {
            return UsageError(error, "--yes is only valid with --self-update.");
        }

        if (report is null)
        {
            return UsageError(error, "Choose --summary, --details, --check-update, --self-update, or --cli-command.");
        }

        try
        {
            var details = report == "--details";
            var inventory = inventoryLoader is not null ? inventoryLoader() : Disks.Scan();
            var snapshot = CliReport.Measure(inventory, usageLoader);

            if (format == "--format=json")
            {
                output.WriteLine(CliReport.JsonReport(snapshot, details));
            }
            else
            {
                output.WriteLine(CliReport.PlainText(snapshot, details, units ?? SizeUnit.Decimal));
            }

            return 0;
        }
        catch (Exception ex)
        {
            error.WriteLine($"disk-view: Could not produce the disk report: \"{ex.Message}\"");
            return 1;
        }
    }

    private static int HandleUpdateCommand(
        bool selfUpdate,
        bool assumeYes,
        bool jsonMode,
        TextWriter output,
        TextWriter error,
        Func<UpdateCheckResult>? updateChecker,
        Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? updateInstaller)
    {
        try
        {
            var result = updateChecker is not null ? updateChecker() : Updater.Updater.CheckForUpdate();
            if (updateChecker is null)
            {
                new UpdateState().RecordUpdateCheck();
            }

            if (!selfUpdate)
            {
                if (jsonMode)
                {
                    var rel = result.Release;
                    var dto = new CliCheckUpdateDto(
                        CurrentVersion: result.CurrentVersion,
                        LatestVersion: rel?.Version,
                        UpdateAvailable: result.UpdateAvailable,
                        Runtime: result.Runtime.ToString().ToLowerInvariant(),
                        CanSelfUpdate: result.CanSelfUpdate,
                        ReleaseUrl: rel?.ReleaseUrl,
                        AssetName: rel?.AssetName,
                        Notes: rel?.Notes);
                    output.WriteLine(JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.CliCheckUpdateDto));
                }
                else if (result.UpdateAvailable && result.Release is { } rel)
                {
                    output.WriteLine($"Update available: {result.CurrentVersion} -> {rel.Version}");
                    output.WriteLine($"Release: {rel.ReleaseUrl}");
                    if (result.CanSelfUpdate)
                    {
                        output.WriteLine("Run `disk-view --self-update --yes` to download and install the AppImage update.");
                    }
                    else if (result.Runtime == RuntimeKind.Flatpak)
                    {
                        output.WriteLine($"Update via GNOME Software / Discover or `flatpak update {Updater.Updater.AppId}`.");
                    }
                }
                else
                {
                    output.WriteLine($"Disk View is up to date ({result.CurrentVersion}).");
                }

                return 0;
            }

            if (!result.UpdateAvailable || result.Release is not { } release)
            {
                if (jsonMode)
                {
                    var dto = new CliSelfUpdateUpToDateDto(false, result.CurrentVersion, "Already up to date");
                    output.WriteLine(JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.CliSelfUpdateUpToDateDto));
                }
                else
                {
                    output.WriteLine($"Disk View is already up to date ({result.CurrentVersion}).");
                }

                return 0;
            }

            if (!result.CanSelfUpdate || string.IsNullOrEmpty(result.AppImagePath))
            {
                var msg = result.Runtime == RuntimeKind.Flatpak
                    ? $"Self-update is only available for AppImage builds. Update Flatpak with `flatpak update {Updater.Updater.AppId}`."
                    : result.Runtime != RuntimeKind.AppImage
                        ? $"Self-update is only available when running the AppImage package. Release URL: {release.ReleaseUrl}"
                        : $"Release {release.Version} does not provide a matching AppImage and SHA-256 asset.";
                error.WriteLine($"disk-view: {msg}");
                return 1;
            }

            if (!assumeYes)
            {
                error.WriteLine($"disk-view: Update {result.CurrentVersion} -> {release.Version} ready. Re-run with --yes to install non-interactively.");
                return 2;
            }

            void OnProgress(UpdateProgress prog)
            {
                if (!jsonMode && !string.IsNullOrEmpty(prog.Detail))
                {
                    output.WriteLine($"{prog.Stage}: {prog.Detail}");
                }
            }

            var updatedPath = updateInstaller is not null
                ? updateInstaller(release, result.AppImagePath, OnProgress)
                : Updater.Updater.InstallAppImageUpdate(release, result.AppImagePath, OnProgress);

            if (jsonMode)
            {
                var dto = new CliSelfUpdateDoneDto(true, result.CurrentVersion, release.Version, updatedPath);
                output.WriteLine(JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.CliSelfUpdateDoneDto));
            }
            else
            {
                output.WriteLine($"Updated Disk View to {release.Version} ({updatedPath}). Restart to use the new version.");
            }

            return 0;
        }
        catch (UpdateException ex)
        {
            error.WriteLine($"disk-view: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            error.WriteLine($"disk-view: Update failed: {ex.Message}");
            return 1;
        }
    }

    private static int HandleCliCommand(
        bool installMode,
        bool removeMode,
        bool systemMode,
        bool jsonMode,
        TextWriter output,
        TextWriter error,
        CliCommandManager? cliCommandManager)
    {
        try
        {
            var manager = cliCommandManager ?? new CliCommandManager();
            CliCommandActionResult? actionResult = null;
            CliCommandStatus status;

            if (installMode)
            {
                actionResult = systemMode ? manager.InstallSystem() : manager.InstallUser();
                status = actionResult.Status;
            }
            else if (removeMode)
            {
                actionResult = manager.RemoveAll();
                status = actionResult.Status;
            }
            else
            {
                status = manager.InspectStatus();
            }

            if (jsonMode)
            {
                var dto = CliCommandManager.ToDto(status, actionResult);
                output.WriteLine(JsonSerializer.Serialize(dto, DiskViewJsonContext.Default.CliCommandStatusDto));
                return 0;
            }

            if (actionResult is not null)
            {
                output.WriteLine(actionResult.Message);
                if (installMode && !systemMode && !status.UserBinInPath)
                {
                    output.WriteLine($"Note: {Path.GetDirectoryName(status.UserPath)} is not currently in your PATH.");
                }

                return 0;
            }

            output.WriteLine($"Command:  {CliCommandManager.CommandName}");
            output.WriteLine($"Runtime:  {status.Runtime}");
            output.WriteLine($"User:     {FormatCliSlot(status.UserPath, status.UserInstalled, status.UserUpToDate, status.UserConflict)}");
            output.WriteLine($"System:   {FormatCliSlot(status.SystemPath, status.SystemInstalled, status.SystemUpToDate, status.SystemConflict)}");
            if (!status.UserBinInPath)
            {
                output.WriteLine($"PATH:     {Path.GetDirectoryName(status.UserPath)} is not in PATH");
            }

            return 0;
        }
        catch (CliCommandException ex)
        {
            var msg = ex.Cancelled ? "Authorization was cancelled." : ex.Message;
            error.WriteLine($"disk-view: {msg}");
            return 1;
        }
        catch (Exception ex)
        {
            error.WriteLine($"disk-view: {ex.Message}");
            return 1;
        }
    }

    private static string FormatCliSlot(string path, bool installed, bool upToDate, bool conflict)
    {
        if (conflict)
        {
            return $"external file at {path}";
        }

        if (!installed)
        {
            return $"not installed ({path})";
        }

        return upToDate ? $"installed ({path})" : $"outdated ({path})";
    }

    private static int UsageError(TextWriter error, string message)
    {
        error.WriteLine($"disk-view: {message}\nTry 'disk-view --help' for usage.");
        return 2;
    }
}
