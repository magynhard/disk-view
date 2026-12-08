using System.Diagnostics;
using System.Text.Json.Serialization;
using DiskView.Core.Updater;

namespace DiskView.Core.Cli;

public sealed class CliCommandException(string message, bool cancelled = false) : Exception(message)
{
    public bool Cancelled { get; } = cancelled;
}

public enum CliCommandScope
{
    None,
    User,
    System,
}

public sealed record CliCommandStatus(
    RuntimeKind Runtime,
    string? ExecTarget,
    string UserPath,
    bool UserInstalled,
    bool UserUpToDate,
    bool UserConflict,
    string SystemPath,
    bool SystemInstalled,
    bool SystemUpToDate,
    bool SystemConflict,
    bool UserBinInPath,
    bool AutoInstallDisabled)
{
    public bool AnyInstalled => UserInstalled || SystemInstalled;
    public bool AnyUpToDate => UserUpToDate || SystemUpToDate;
    public CliCommandScope ActiveScope =>
        SystemInstalled ? CliCommandScope.System :
        UserInstalled ? CliCommandScope.User :
        CliCommandScope.None;
}

public sealed record CliCommandActionResult(
    bool Changed,
    string? Path,
    string Message,
    CliCommandStatus Status);

public sealed record CliCommandStatusDto(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("exec_target")] string? ExecTarget,
    [property: JsonPropertyName("active_scope")] string ActiveScope,
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("up_to_date")] bool UpToDate,
    [property: JsonPropertyName("user_path")] string UserPath,
    [property: JsonPropertyName("user_installed")] bool UserInstalled,
    [property: JsonPropertyName("user_up_to_date")] bool UserUpToDate,
    [property: JsonPropertyName("user_conflict")] bool UserConflict,
    [property: JsonPropertyName("user_bin_in_path")] bool UserBinInPath,
    [property: JsonPropertyName("system_path")] string SystemPath,
    [property: JsonPropertyName("system_installed")] bool SystemInstalled,
    [property: JsonPropertyName("system_up_to_date")] bool SystemUpToDate,
    [property: JsonPropertyName("system_conflict")] bool SystemConflict,
    [property: JsonPropertyName("auto_install_disabled")] bool AutoInstallDisabled,
    [property: JsonPropertyName("changed")] bool? Changed = null,
    [property: JsonPropertyName("installed_path")] string? InstalledPath = null,
    [property: JsonPropertyName("message")] string? Message = null);

public sealed class CliCommandManager
{
    public const string CommandName = "disk-view";
    public const string ManagedMarker = "# Managed by Disk View";
    public const string FlatpakHostRootPrefix = "/run/host/root";

    private const string HelperScript = """
        set -eu
        op="$1"
        shift

        assert_under_root() {
          root="$1"
          path="$2"
          case "$path" in
            "$root"/*) ;;
            *) echo "Refusing path outside $root: $path" >&2; exit 2 ;;
          esac
          case "$path" in
            */../*|*/..|../*|..) echo "Refusing traversal path: $path" >&2; exit 2 ;;
          esac
        }

        case "$op" in
          install-cli-wrapper)
            bin_dir="$1"
            cmd_name="$2"
            runtime_kind="$3"
            exec_target="$4"

            if [ "$cmd_name" != "disk-view" ]; then
              echo "Refusing unexpected CLI command name: $cmd_name" >&2
              exit 2
            fi
            target="$bin_dir/$cmd_name"
            assert_under_root "$bin_dir" "$target"

            if [ -e "$target" ] || [ -L "$target" ]; then
              if [ -L "$target" ] || [ ! -f "$target" ] || ! grep -Fq "# Managed by Disk View" "$target" 2>/dev/null; then
                echo "Refusing to overwrite existing file at $target" >&2
                exit 5
              fi
            fi

            mkdir -p "$bin_dir"
            staged="$bin_dir/.${cmd_name}.tmp.$$"
            cleanup_cli_staged() {
              rm -f "$staged"
            }
            trap cleanup_cli_staged EXIT

            case "$runtime_kind" in
              flatpak)
                printf '%s\n' '#!/bin/sh' '# Managed by Disk View (flatpak)' 'exec flatpak run de.magynhard.DiskView "$@"' > "$staged"
                ;;
              appimage|native)
                case "$exec_target" in
                  /*) ;;
                  *) echo "Executable target must be an absolute path: $exec_target" >&2; exit 2 ;;
                esac
                if [ "$(printf '%s\n' "$exec_target" | wc -l)" -ne 1 ]; then
                  echo "Executable target must not contain newlines" >&2
                  exit 2
                fi
                escaped=$(printf '%s' "$exec_target" | sed "s/'/'\\\\''/g")
                printf '#!/bin/sh\n# Managed by Disk View (%s)\nexec '\''%s'\'' "$@"\n' "$runtime_kind" "$escaped" > "$staged"
                ;;
              *)
                echo "Unknown runtime kind: $runtime_kind" >&2
                exit 2
                ;;
            esac

            chmod 755 "$staged"
            mv -f "$staged" "$target"
            trap - EXIT
            ;;

          remove-cli-wrapper)
            bin_dir="$1"
            cmd_name="$2"

            if [ "$cmd_name" != "disk-view" ]; then
              echo "Refusing unexpected CLI command name: $cmd_name" >&2
              exit 2
            fi
            target="$bin_dir/$cmd_name"
            assert_under_root "$bin_dir" "$target"

            if [ -e "$target" ] || [ -L "$target" ]; then
              if [ -L "$target" ] || [ ! -f "$target" ] || ! grep -Fq "# Managed by Disk View" "$target" 2>/dev/null; then
                echo "Refusing to remove unmanaged file at $target" >&2
                exit 5
              fi
              rm -f "$target"
            fi
            ;;

          *)
            echo "Unknown helper operation: $op" >&2
            exit 2
            ;;
        esac
        """;

    private readonly string _userBinDir;
    private readonly string _systemBinDir;
    private readonly string _optOutPath;
    private readonly RuntimeKind _runtime;
    private readonly string? _execTarget;
    private readonly string? _pathEnvOverride;

    public static string DefaultUserBinDir()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(home, ".local", "bin");
    }

    public static string DefaultOptOutPath()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(configHome))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home))
            {
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            configHome = Path.Combine(home, ".config");
        }

        return Path.Combine(configHome, "disk-view", "cli-command-disabled");
    }

    public CliCommandManager(
        string? userBinDir = null,
        string? systemBinDir = null,
        string? optOutPath = null,
        RuntimeKind? runtime = null,
        string? execTarget = null,
        string? pathEnvOverride = null)
    {
        _userBinDir = userBinDir ?? DefaultUserBinDir();
        _systemBinDir = systemBinDir ?? "/usr/local/bin";
        _optOutPath = optOutPath ?? DefaultOptOutPath();
        _runtime = runtime ?? Updater.Updater.DetectRuntime();
        _execTarget = execTarget ?? ResolveCurrentExecTarget(_runtime);
        _pathEnvOverride = pathEnvOverride;
    }

    public string UserCommandPath => Path.Combine(_userBinDir, CommandName);
    public string SystemCommandPath => Path.Combine(_systemBinDir, CommandName);
    public RuntimeKind Runtime => _runtime;
    public string? ExecTarget => _execTarget;

    public bool AutoInstallDisabled => File.Exists(_optOutPath);

    public static string? ResolveCurrentExecTarget(RuntimeKind runtime) => runtime switch
    {
        RuntimeKind.Flatpak => null,
        RuntimeKind.AppImage => Updater.Updater.ResolveAppImagePath(),
        _ => Environment.ProcessPath,
    };

    public static string ShellSingleQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static string BuildWrapperContent(RuntimeKind runtime, string? execTarget)
    {
        if (runtime == RuntimeKind.Flatpak)
        {
            return $"#!/bin/sh\n{ManagedMarker} (flatpak)\nexec flatpak run {VersionInfo.AppId} \"$@\"\n";
        }

        if (string.IsNullOrWhiteSpace(execTarget) || !execTarget.StartsWith('/') || execTarget.Contains('\n') || execTarget.Contains('\r'))
        {
            throw new CliCommandException("Could not determine the executable path for the CLI command.");
        }

        var kindLabel = runtime == RuntimeKind.AppImage ? "appimage" : "native";
        return $"#!/bin/sh\n{ManagedMarker} ({kindLabel})\nexec {ShellSingleQuote(execTarget)} \"$@\"\n";
    }

    public static bool IsManagedWrapper(string path)
    {
        try
        {
            if (IsSymlink(path) || !File.Exists(path) || Directory.Exists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length > 8192)
            {
                return false;
            }

            return File.ReadAllText(path).Contains(ManagedMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static void WriteWrapperFile(string targetPath, RuntimeKind runtime, string? execTarget)
    {
        if (PathExistsOrSymlink(targetPath) && !IsManagedWrapper(targetPath))
        {
            throw new CliCommandException($"Refusing to overwrite existing file at {targetPath}.");
        }

        var content = BuildWrapperContent(runtime, execTarget);
        var dir = Path.GetDirectoryName(targetPath)
            ?? throw new CliCommandException($"Invalid target path: {targetPath}");
        Directory.CreateDirectory(dir);

        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.tmp.{Environment.ProcessId}.{Random.Shared.Next(10_000)}");
        try
        {
            File.WriteAllText(tmpPath, content);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
            {
                File.SetUnixFileMode(
                    tmpPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
    }

    public static bool RemoveManagedWrapperFile(string targetPath)
    {
        if (!PathExistsOrSymlink(targetPath))
        {
            return false;
        }

        if (!IsManagedWrapper(targetPath))
        {
            throw new CliCommandException($"Refusing to remove unmanaged file at {targetPath}.");
        }

        File.Delete(targetPath);
        return true;
    }

    public CliCommandStatus InspectStatus()
    {
        var expected = TryBuildExpectedContent();
        var (userInstalled, userUpToDate, userConflict) = InspectPath(UserCommandPath, expected);
        var (sysInstalled, sysUpToDate, sysConflict) = InspectPath(ResolveInspectableSystemPath(), expected);

        var userBinInPath = IsDirInPath(_userBinDir, _runtime, _pathEnvOverride);
        return new CliCommandStatus(
            Runtime: _runtime,
            ExecTarget: _execTarget,
            UserPath: UserCommandPath,
            UserInstalled: userInstalled,
            UserUpToDate: userUpToDate,
            UserConflict: userConflict,
            SystemPath: SystemCommandPath,
            SystemInstalled: sysInstalled,
            SystemUpToDate: sysUpToDate,
            SystemConflict: sysConflict,
            UserBinInPath: userBinInPath,
            AutoInstallDisabled: AutoInstallDisabled);
    }

    public bool SyncOnStartup()
    {
        if (_runtime == RuntimeKind.Native || AutoInstallDisabled)
        {
            return false;
        }

        try
        {
            var status = InspectStatus();
            if (status.UserConflict)
            {
                return false;
            }

            if (status.UserInstalled && status.UserUpToDate)
            {
                return false;
            }

            if (!status.UserInstalled && status.SystemInstalled && status.SystemUpToDate)
            {
                return false;
            }

            WriteWrapperFile(UserCommandPath, _runtime, _execTarget);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public CliCommandActionResult InstallUser()
    {
        WriteWrapperFile(UserCommandPath, _runtime, _execTarget);
        SetAutoInstallDisabled(false);
        var status = InspectStatus();
        return new CliCommandActionResult(
            Changed: true,
            Path: UserCommandPath,
            Message: $"Installed CLI command at {UserCommandPath}",
            Status: status);
    }

    public CliCommandActionResult InstallSystem()
    {
        if (_runtime != RuntimeKind.Flatpak &&
            (string.IsNullOrWhiteSpace(_execTarget) || !_execTarget.StartsWith('/') || _execTarget.Contains('\n') || _execTarget.Contains('\r')))
        {
            throw new CliCommandException("Executable target must be a valid absolute path.");
        }

        if (IsDirWritable(_systemBinDir))
        {
            WriteWrapperFile(SystemCommandPath, _runtime, _execTarget);
        }
        else
        {
            var kindArg = _runtime switch
            {
                RuntimeKind.Flatpak => "flatpak",
                RuntimeKind.AppImage => "appimage",
                _ => "native",
            };
            RunPrivileged(["install-cli-wrapper", _systemBinDir, CommandName, kindArg, _execTarget ?? string.Empty]);
        }

        try
        {
            if (IsManagedWrapper(UserCommandPath))
            {
                File.Delete(UserCommandPath);
            }
        }
        catch
        {
        }

        SetAutoInstallDisabled(false);
        var status = InspectStatus();
        return new CliCommandActionResult(
            Changed: true,
            Path: SystemCommandPath,
            Message: $"Installed CLI command at {SystemCommandPath}",
            Status: status);
    }

    public CliCommandActionResult RemoveAll()
    {
        var removedAny = false;
        if (IsManagedWrapper(UserCommandPath))
        {
            removedAny |= RemoveManagedWrapperFile(UserCommandPath);
        }

        if (IsManagedWrapper(ResolveInspectableSystemPath()))
        {
            if (IsDirWritable(_systemBinDir))
            {
                removedAny |= RemoveManagedWrapperFile(SystemCommandPath);
            }
            else
            {
                RunPrivileged(["remove-cli-wrapper", _systemBinDir, CommandName]);
                removedAny = true;
            }
        }

        SetAutoInstallDisabled(true);
        var status = InspectStatus();
        var msg = removedAny
            ? "Removed managed CLI command."
            : "No managed CLI command was installed.";
        return new CliCommandActionResult(
            Changed: removedAny,
            Path: null,
            Message: msg,
            Status: status);
    }

    public static CliCommandStatusDto ToDto(CliCommandStatus status, CliCommandActionResult? actionResult = null) =>
        new(
            Command: CommandName,
            Runtime: status.Runtime.ToString().ToLowerInvariant(),
            ExecTarget: status.ExecTarget,
            ActiveScope: status.ActiveScope.ToString().ToLowerInvariant(),
            Installed: status.AnyInstalled,
            UpToDate: status.AnyUpToDate,
            UserPath: status.UserPath,
            UserInstalled: status.UserInstalled,
            UserUpToDate: status.UserUpToDate,
            UserConflict: status.UserConflict,
            UserBinInPath: status.UserBinInPath,
            SystemPath: status.SystemPath,
            SystemInstalled: status.SystemInstalled,
            SystemUpToDate: status.SystemUpToDate,
            SystemConflict: status.SystemConflict,
            AutoInstallDisabled: status.AutoInstallDisabled,
            Changed: actionResult?.Changed,
            InstalledPath: actionResult?.Path,
            Message: actionResult?.Message);

    private void SetAutoInstallDisabled(bool disabled)
    {
        try
        {
            if (disabled)
            {
                var dir = Path.GetDirectoryName(_optOutPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(_optOutPath, "1\n");
            }
            else if (File.Exists(_optOutPath))
            {
                File.Delete(_optOutPath);
            }
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    private string ResolveInspectableSystemPath()
    {
        if (PathExistsOrSymlink(SystemCommandPath))
        {
            return SystemCommandPath;
        }

        if (_runtime == RuntimeKind.Flatpak && SystemCommandPath.StartsWith('/'))
        {
            var hostMapped = FlatpakHostRootPrefix + SystemCommandPath;
            if (PathExistsOrSymlink(hostMapped))
            {
                return hostMapped;
            }
        }

        return SystemCommandPath;
    }

    private string? TryBuildExpectedContent()
    {
        try
        {
            return BuildWrapperContent(_runtime, _execTarget);
        }
        catch
        {
            return null;
        }
    }

    private static (bool Installed, bool UpToDate, bool Conflict) InspectPath(string path, string? expectedContent)
    {
        if (!PathExistsOrSymlink(path))
        {
            return (false, false, false);
        }

        if (!IsManagedWrapper(path))
        {
            return (false, false, true);
        }

        var upToDate = false;
        if (expectedContent is not null)
        {
            try
            {
                upToDate = string.Equals(File.ReadAllText(path), expectedContent, StringComparison.Ordinal);
            }
            catch
            {
                upToDate = false;
            }
        }

        return (true, upToDate, false);
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            try
            {
                return new FileInfo(path).LinkTarget is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool PathExistsOrSymlink(string path) =>
        File.Exists(path) || Directory.Exists(path) || IsSymlink(path);

    private static bool IsDirWritable(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return false;
        }

        var probe = Path.Combine(dir, $".disk-view-write-test-{Environment.ProcessId}-{Random.Shared.Next(100_000)}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDirInPath(string dir, RuntimeKind runtime, string? pathEnvOverride)
    {
        if (runtime == RuntimeKind.Flatpak && pathEnvOverride is null)
        {
            return true;
        }

        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return false;
        }

        var normalized = dir.TrimEnd('/');
        foreach (var entry in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.TrimEnd('/') == normalized)
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindExecutable(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private void RunPrivileged(IReadOnlyList<string> helperArgs)
    {
        var sandboxed = File.Exists("/.flatpak-info");
        var pkexec = sandboxed
            ? (File.Exists($"{FlatpakHostRootPrefix}/usr/bin/pkexec") ? "/usr/bin/pkexec" : File.Exists($"{FlatpakHostRootPrefix}/bin/pkexec") ? "/bin/pkexec" : null)
            : (FindExecutable("pkexec") ?? (File.Exists("/usr/bin/pkexec") ? "/usr/bin/pkexec" : null));

        if (pkexec is null)
        {
            throw new CliCommandException($"Polkit (pkexec) is required to modify {_systemBinDir}.");
        }

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["LANG"] = "C";

        if (sandboxed)
        {
            var spawn = FindExecutable("flatpak-spawn")
                ?? throw new CliCommandException($"flatpak-spawn is required to modify {_systemBinDir} from Flatpak.");
            psi.FileName = spawn;
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("--watch-bus");
            psi.ArgumentList.Add("--env=LC_ALL=C");
            psi.ArgumentList.Add("--env=LANG=C");
            psi.ArgumentList.Add(pkexec);
        }
        else
        {
            psi.FileName = pkexec;
        }

        psi.ArgumentList.Add("--disable-internal-agent");
        psi.ArgumentList.Add("/bin/sh");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("--");
        foreach (var arg in helperArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new CliCommandException("Could not start privileged helper process.");
        proc.StandardInput.Write(HelperScript);
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode == 0)
        {
            return;
        }

        if (proc.ExitCode is 126 or 127)
        {
            throw new CliCommandException("Authorization was cancelled.", cancelled: true);
        }

        var detail = stderr.Trim();
        if (string.IsNullOrEmpty(detail))
        {
            detail = stdout.Trim();
        }

        throw new CliCommandException(string.IsNullOrEmpty(detail) ? $"Privileged operation failed (exit {proc.ExitCode})." : detail);
    }
}
