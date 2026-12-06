using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DiskView.Core.Json;
using DiskView.Core.Subprocess;

namespace DiskView.Core.Updater;

public sealed class GitHubReleaseAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAssetDto>? Assets { get; set; }
}

public static partial class Updater
{
    public const string AppId = VersionInfo.AppId;
    public const string GitHubRepo = VersionInfo.GitHubRepo;
    public static readonly string LatestReleaseApiUrl = $"https://api.github.com/repos/{GitHubRepo}/releases/latest";
    public static readonly string ReleasesPageUrl = $"https://github.com/{GitHubRepo}/releases";
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
    public static readonly string UserAgent = $"Disk-View/{VersionInfo.Version}";

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private const string ReplaceAppImageScript = """
        set -eu
        src_file="$1"
        target_file="$2"
        mode="$3"

        case "$src_file" in
          /*) ;;
          *) echo "Source path must be absolute: $src_file" >&2; exit 2 ;;
        esac
        case "$target_file" in
          /*) ;;
          *) echo "Target path must be absolute: $target_file" >&2; exit 2 ;;
        esac
        case "$src_file" in
          */../*|*/..|../*|..) echo "Refusing traversal path: $src_file" >&2; exit 2 ;;
        esac
        case "$target_file" in
          */../*|*/..|../*|..) echo "Refusing traversal path: $target_file" >&2; exit 2 ;;
        esac
        case "$mode" in
          [0-7][0-7][0-7]|[0-7][0-7][0-7][0-7]) ;;
          *) echo "Invalid file mode: $mode" >&2; exit 2 ;;
        esac

        if [ ! -f "$src_file" ] || [ -L "$src_file" ]; then
          echo "Source file is missing or invalid: $src_file" >&2
          exit 3
        fi
        if [ ! -f "$target_file" ] || [ -L "$target_file" ]; then
          echo "Target AppImage does not exist as a regular file: $target_file" >&2
          exit 3
        fi

        target_dir="$(dirname "$target_file")"
        staged="$target_dir/.$(basename "$target_file").updating.$$"
        cleanup_staged() {
          rm -f "$staged"
        }
        trap cleanup_staged EXIT
        cp -f "$src_file" "$staged"
        chmod "$mode" "$staged"
        mv -f "$staged" "$target_file"
        trap - EXIT
        rm -f "$src_file"
        """;

    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.Timeout = TimeSpan.FromMinutes(10);
        return client;
    }

    public static string CurrentArch =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";

    public static bool IsSandboxed() => File.Exists("/.flatpak-info");

    public static bool IsHostSpawnAvailable()
    {
        if (!IsSandboxed())
        {
            return false;
        }

        if (SubprocessRunner.FindExecutable("flatpak-spawn") is null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLATPAK_BUILDER_BUILDDIR")))
        {
            return false;
        }

        try
        {
            var info = File.ReadAllText("/.flatpak-info");
            return FlatpakSpawnPermissionRegex().IsMatch(info);
        }
        catch
        {
            return false;
        }
    }

    public static RuntimeKind DetectRuntime(string? appImageEnv = null, bool? sandboxed = null)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        if (isSandboxed)
        {
            return RuntimeKind.Flatpak;
        }

        var rawEnv = appImageEnv ?? Environment.GetEnvironmentVariable("APPIMAGE");
        return ResolveAppImagePath(rawEnv) is not null ? RuntimeKind.AppImage : RuntimeKind.Native;
    }

    public static string? ResolveAppImagePath(string? appImageEnv = null)
    {
        var raw = (appImageEnv ?? Environment.GetEnvironmentVariable("APPIMAGE"))?.Trim();
        if (string.IsNullOrEmpty(raw) || !File.Exists(raw))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(raw);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName ?? Path.GetFullPath(raw);
        }
        catch
        {
            return File.Exists(raw) ? Path.GetFullPath(raw) : null;
        }
    }

    public static SoftwareCenterInfo? DetectSoftwareCenter(
        bool? sandboxed = null,
        bool? hostSpawn = null,
        string hostRootPrefix = "/run/host/root")
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        var hasHostSpawn = hostSpawn ?? IsHostSpawnAvailable();
        (string Label, string Bin, string[] Args)[] candidates =
        [
            ("GNOME Software", "gnome-software", [$"--details={AppId}"]),
            ("Discover", "plasma-discover", [$"appstream://{AppId}"]),
        ];

        try
        {
            foreach (var (label, bin, args) in candidates)
            {
                if (isSandboxed)
                {
                    if (!hasHostSpawn)
                    {
                        continue;
                    }

                    string[] hostPaths = [$"/usr/bin/{bin}", $"/usr/local/bin/{bin}", $"/run/current-system/sw/bin/{bin}"];
                    var found = hostPaths.Any(hostPath => SubprocessRunner.IsExecutable($"{hostRootPrefix}{hostPath}"));
                    if (!found)
                    {
                        var res = SubprocessRunner.Run(
                            ["flatpak-spawn", "--host", "/bin/sh", "-c", "command -v \"$1\" >/dev/null 2>&1", "--", bin],
                            new Dictionary<string, string> { ["LC_ALL"] = "C", ["LANG"] = "C" },
                            timeout: TimeSpan.FromSeconds(2));
                        found = res.Success;
                    }

                    if (found)
                    {
                        var cmd = new List<string> { "flatpak-spawn", "--host", bin };
                        cmd.AddRange(args);
                        return new SoftwareCenterInfo(label, cmd);
                    }
                }
                else
                {
                    var path = SubprocessRunner.FindExecutable(bin);
                    if (path is not null)
                    {
                        var cmd = new List<string> { path };
                        cmd.AddRange(args);
                        return new SoftwareCenterInfo(label, cmd);
                    }
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static bool LaunchSoftwareCenter(SoftwareCenterInfo info)
    {
        if (info.Command.Count == 0)
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = info.Command[0],
                UseShellExecute = false,
            };
            for (var i = 1; i < info.Command.Count; i++)
            {
                startInfo.ArgumentList.Add(info.Command[i]);
            }

            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsCheckDue(string? lastCheckedAt, DateTimeOffset? now = null, TimeSpan? interval = null)
    {
        var raw = lastCheckedAt?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last))
        {
            return true;
        }

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var cooldown = interval ?? AutoCheckInterval;
        return (currentTime - last) >= cooldown;
    }

    public static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var idx = 0;
        while (value >= 1024.0 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }

        return idx == 0
            ? $"{bytes} B"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[idx]}";
    }

    public static IReadOnlyList<int> ParseVersionTuple(string raw)
    {
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var core = cleaned.Split('-', 2)[0].Split('+', 2)[0];
        var parts = new List<int>();
        foreach (var segment in core.Split('.'))
        {
            var match = LeadingDigitsRegex().Match(segment);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                parts.Add(num);
            }
        }

        return parts.Count == 0 ? [0] : parts;
    }

    public static bool IsVersionNewer(string candidate, string current)
    {
        var candClean = candidate.Trim().TrimStart('v', 'V');
        var currClean = current.Trim().TrimStart('v', 'V');
        if (string.IsNullOrEmpty(candClean) || candClean == currClean)
        {
            return false;
        }

        var a = ParseVersionTuple(candClean);
        var b = ParseVersionTuple(currClean);
        var maxLen = Math.Max(a.Count, b.Count);
        for (var i = 0; i < maxLen; i++)
        {
            var va = i < a.Count ? a[i] : 0;
            var vb = i < b.Count ? b[i] : 0;
            if (va > vb)
            {
                return true;
            }

            if (va < vb)
            {
                return false;
            }
        }

        var candPre = candClean.Contains('-');
        var currPre = currClean.Contains('-');
        return !candPre && currPre;
    }

    public static bool IsAllowedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "github.com" || host == "api.github.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static UpdateReleaseInfo? ParseGitHubRelease(string jsonText, string? arch = null, bool allowAnyHttps = false)
    {
        arch ??= CurrentArch;
        try
        {
            var parsed = JsonSerializer.Deserialize(jsonText, DiskViewJsonContext.Default.GitHubReleaseDto);
            if (parsed is null || parsed.Draft || parsed.Prerelease)
            {
                return null;
            }

            var tag = parsed.TagName?.Trim();
            if (string.IsNullOrEmpty(tag))
            {
                return null;
            }

            var version = tag.TrimStart('v', 'V').Trim();
            if (string.IsNullOrEmpty(version))
            {
                return null;
            }

            var rawHtml = parsed.HtmlUrl?.Trim();
            var htmlAllowed = !string.IsNullOrEmpty(rawHtml) &&
                (allowAnyHttps ? rawHtml.StartsWith("https://", StringComparison.Ordinal) : IsAllowedDownloadUrl(rawHtml));
            var releaseUrl = htmlAllowed ? rawHtml! : $"{ReleasesPageUrl}/tag/{tag}";
            var notes = (parsed.Body ?? string.Empty).Trim();

            string? assetName = null;
            string? assetUrl = null;
            string? sha256Url = null;
            ulong assetSize = 0;

            if (parsed.Assets is { Count: > 0 } assets)
            {
                var expectedSuffix = $"-{arch}.appimage";
                var chosen = assets.FirstOrDefault(item =>
                    (item.Name ?? string.Empty).EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase));

                if (chosen is not null)
                {
                    var candName = chosen.Name;
                    var candUrl = chosen.BrowserDownloadUrl;
                    var urlOk = !string.IsNullOrEmpty(candUrl) &&
                        (allowAnyHttps
                            ? (candUrl.StartsWith("https://", StringComparison.Ordinal) || candUrl.StartsWith("http://", StringComparison.Ordinal))
                            : IsAllowedDownloadUrl(candUrl));
                    if (!string.IsNullOrEmpty(candName) && urlOk)
                    {
                        assetName = candName;
                        assetUrl = candUrl;
                        assetSize = chosen.Size > 0 ? (ulong)chosen.Size : 0UL;

                        var shaAsset = assets.FirstOrDefault(item =>
                            string.Equals(item.Name, $"{candName}.sha256", StringComparison.OrdinalIgnoreCase));
                        if (shaAsset is not null)
                        {
                            var candShaUrl = shaAsset.BrowserDownloadUrl;
                            var shaOk = !string.IsNullOrEmpty(candShaUrl) &&
                                (allowAnyHttps
                                    ? (candShaUrl.StartsWith("https://", StringComparison.Ordinal) || candShaUrl.StartsWith("http://", StringComparison.Ordinal))
                                    : IsAllowedDownloadUrl(candShaUrl));
                            if (shaOk)
                            {
                                sha256Url = candShaUrl;
                            }
                        }
                    }
                }
            }

            return new UpdateReleaseInfo(
                Version: version,
                TagName: tag,
                ReleaseUrl: releaseUrl,
                Notes: notes,
                AssetName: assetName,
                AssetUrl: assetUrl,
                Sha256Url: sha256Url,
                AssetSize: assetSize);
        }
        catch (Exception ex) when (ex is not UpdateException)
        {
            throw new UpdateException($"Failed to parse release metadata: {ex.Message}");
        }
    }

    public static string? ParseSha256File(string content, string? expectedFilename = null)
    {
        var entries = new List<(string Hex, string? Filename)>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            var match = Sha256LineRegex().Match(line);
            if (match.Success)
            {
                var hex = match.Groups[1].Value.ToLowerInvariant();
                var fname = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;
                entries.Add((hex, fname));
            }
        }

        if (entries.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(expectedFilename))
        {
            var targetBase = Path.GetFileName(expectedFilename);
            foreach (var (hex, fname) in entries)
            {
                if (!string.IsNullOrEmpty(fname) && string.Equals(Path.GetFileName(fname), targetBase, StringComparison.OrdinalIgnoreCase))
                {
                    return hex;
                }
            }
        }

        return entries[0].Hex;
    }

    public static string ComputeSha256(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexStringLower(hash);
        }
        catch (Exception ex)
        {
            throw new UpdateException($"Failed to compute SHA-256 checksum: {ex.Message}");
        }
    }

    public static bool VerifySha256(string filePath, string expectedHex)
    {
        var expected = expectedHex.Trim().ToLowerInvariant();
        if (!Sha256HexRegex().IsMatch(expected))
        {
            return false;
        }

        try
        {
            return string.Equals(ComputeSha256(filePath), expected, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static UpdateCheckResult CheckForUpdate(
        string? currentVersion = null,
        string? apiUrl = null,
        string? arch = null,
        RuntimeKind? runtime = null,
        string? appImagePath = null,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 8,
        Func<string, string>? fetcher = null,
        HttpClient? httpClient = null)
    {
        var curr = currentVersion ?? VersionInfo.Version;
        var url = apiUrl ?? LatestReleaseApiUrl;
        var resolvedArch = arch ?? CurrentArch;
        var resolvedRuntime = runtime ?? DetectRuntime();
        var resolvedPath = appImagePath ?? ResolveAppImagePath();

        var jsonText = fetcher is not null
            ? fetcher(url)
            : FetchText(url, timeoutSeconds, cancellationToken, httpClient);

        var release = ParseGitHubRelease(jsonText, resolvedArch, allowAnyHttps: fetcher is not null || httpClient is not null);
        var available = release is not null && IsVersionNewer(release.Version, curr);

        return new UpdateCheckResult(
            CurrentVersion: curr,
            UpdateAvailable: available,
            Release: release,
            Runtime: resolvedRuntime,
            AppImagePath: resolvedPath);
    }

    public static string InstallAppImageUpdate(
        UpdateReleaseInfo release,
        string targetAppImage,
        Action<UpdateProgress>? onProgress = null,
        CancellationToken cancellationToken = default,
        Action<string, string>? downloader = null,
        Func<string, string>? textFetcher = null,
        HttpClient? httpClient = null)
    {
        var assetUrl = release.AssetUrl;
        var sha256Url = release.Sha256Url;
        if (string.IsNullOrEmpty(assetUrl))
        {
            throw new UpdateException($"This release does not provide an AppImage package for {CurrentArch}.");
        }

        if (string.IsNullOrEmpty(sha256Url))
        {
            throw new UpdateException("This release is missing the SHA-256 checksum file required for verification.");
        }

        var resolvedTarget = ResolveAppImagePath(targetAppImage);
        if (resolvedTarget is null)
        {
            throw new UpdateException($"Current AppImage file was not found: {targetAppImage}");
        }

        if (downloader is null && httpClient is null)
        {
            if (!IsAllowedDownloadUrl(assetUrl))
            {
                throw new UpdateException($"Refusing untrusted download URL: {assetUrl}");
            }

            if (!IsAllowedDownloadUrl(sha256Url))
            {
                throw new UpdateException($"Refusing untrusted checksum URL: {sha256Url}");
            }
        }

        onProgress?.Invoke(new UpdateProgress("downloading", 0.02, "Fetching SHA-256 checksum..."));
        var shaText = textFetcher is not null
            ? textFetcher(sha256Url)
            : FetchText(sha256Url, 15, cancellationToken, httpClient);
        var expectedSha = ParseSha256File(shaText, release.AssetName);
        if (expectedSha is null)
        {
            throw new UpdateException("Could not parse SHA-256 checksum from release metadata.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("Update cancelled.");
        }

        var targetDir = Path.GetDirectoryName(resolvedTarget) ?? Path.GetTempPath();
        var stagingDir = IsDirectoryWritable(targetDir) ? targetDir : Path.GetTempPath();
        var tmpFile = Path.Combine(stagingDir, $".disk-view-update-{Environment.ProcessId}-{Random.Shared.Next(100_000)}.AppImage");

        try
        {
            onProgress?.Invoke(new UpdateProgress("downloading", 0.05, $"Downloading {release.AssetName ?? "AppImage"}..."));
            if (downloader is not null)
            {
                downloader(assetUrl, tmpFile);
                onProgress?.Invoke(new UpdateProgress("downloading", 0.85, "Download complete."));
            }
            else
            {
                DownloadFile(assetUrl, tmpFile, pct =>
                {
                    var frac = Math.Clamp(0.05 + (pct / 100.0) * 0.80, 0.05, 0.85);
                    onProgress?.Invoke(new UpdateProgress("downloading", frac, $"{Math.Round(pct):0}%"));
                }, cancellationToken, httpClient);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new UpdateException("Update cancelled.");
            }

            if (!File.Exists(tmpFile) || new FileInfo(tmpFile).Length == 0)
            {
                throw new UpdateException("Downloaded AppImage file is missing or empty.");
            }

            onProgress?.Invoke(new UpdateProgress("verifying", 0.88, "Verifying SHA-256 checksum..."));
            if (!VerifySha256(tmpFile, expectedSha))
            {
                throw new UpdateException("SHA-256 checksum verification failed. The downloaded file was discarded.");
            }

            onProgress?.Invoke(new UpdateProgress("installing", 0.95, "Replacing AppImage..."));
            var existingMode = GetExistingFileMode(resolvedTarget);
            ReplaceAppImage(tmpFile, resolvedTarget, existingMode);

            onProgress?.Invoke(new UpdateProgress("done", 1.0, $"Updated to {release.Version}."));
            return resolvedTarget;
        }
        finally
        {
            try
            {
                if (File.Exists(tmpFile))
                {
                    File.Delete(tmpFile);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    public static void ReplaceAppImage(string sourceFile, string targetFile, int mode = 0x1ED) // 0o755
    {
        if (!File.Exists(sourceFile) || new FileInfo(sourceFile).LinkTarget is not null)
        {
            throw new UpdateException($"Source file does not exist: {sourceFile}");
        }

        if (!File.Exists(targetFile) || new FileInfo(targetFile).LinkTarget is not null)
        {
            throw new UpdateException($"Target AppImage does not exist: {targetFile}");
        }

        var targetDir = Path.GetDirectoryName(targetFile) ?? string.Empty;
        if (IsDirectoryWritable(targetDir))
        {
            var staged = Path.Combine(targetDir, $".{Path.GetFileName(targetFile)}.updating.{Environment.ProcessId}");
            try
            {
                if (string.Equals(Path.GetDirectoryName(sourceFile), targetDir, StringComparison.Ordinal))
                {
                    File.Move(sourceFile, staged, overwrite: true);
                }
                else
                {
                    File.Copy(sourceFile, staged, overwrite: true);
                    try
                    {
                        File.Delete(sourceFile);
                    }
                    catch
                    {
                        // Ignore cleanup error.
                    }
                }

                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(staged, (UnixFileMode)mode);
                }

                File.Move(staged, targetFile, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(staged))
                    {
                        File.Delete(staged);
                    }
                }
                catch
                {
                    // Ignore cleanup error.
                }
            }
        }
        else
        {
            var pkexec = FindPkexec();
            if (pkexec is null)
            {
                throw new UpdateException($"Polkit (pkexec) is required to update {targetFile}.");
            }

            var octalMode = Convert.ToString(mode, 8);
            var result = SubprocessRunner.Run(
                [pkexec, "--disable-internal-agent", "/bin/sh", "-s", "--", sourceFile, targetFile, octalMode],
                new Dictionary<string, string> { ["LC_ALL"] = "C", ["LANG"] = "C" },
                stdinData: ReplaceAppImageScript);

            if (result.Success)
            {
                return;
            }

            if (result.ExitStatus is 126 or 127)
            {
                throw new UpdateException("Authorization was cancelled.");
            }

            var detail = result.Stderr.Trim();
            if (string.IsNullOrEmpty(detail))
            {
                detail = result.Stdout.Trim();
            }

            throw new UpdateException(string.IsNullOrEmpty(detail) ? $"AppImage replacement failed (exit {result.ExitStatus})." : detail);
        }
    }

    public static bool RelaunchAppImage(string path)
    {
        var resolved = ResolveAppImagePath(path);
        if (resolved is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = resolved,
                UseShellExecute = false,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FetchText(
        string url,
        int timeoutSeconds = 10,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var client = httpClient ?? SharedHttpClient;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException($"Network request failed (HTTP {(int)response.StatusCode}).");
            }

            return response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("Update cancelled.");
        }
        catch (OperationCanceledException)
        {
            throw new UpdateException("Network request timed out.");
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateException($"Network request failed: {ex.Message}");
        }
    }

    public static void DownloadFile(
        string url,
        string destPath,
        Action<double>? onPercent = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var client = httpClient ?? SharedHttpClient;
        try
        {
            using var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException($"Download failed (HTTP {(int)response.StatusCode}).");
            }

            var totalLength = response.Content.Headers.ContentLength;
            using var contentStream = response.Content.ReadAsStreamAsync(cancellationToken).GetAwaiter().GetResult();
            using var fileStream = File.Create(destPath);

            var buffer = new byte[65_536];
            long totalRead = 0;
            var lastReportedPct = -1.0;

            int bytesRead;
            while ((bytesRead = contentStream.ReadAsync(buffer, cancellationToken).GetAwaiter().GetResult()) > 0)
            {
                fileStream.Write(buffer, 0, bytesRead);
                totalRead += bytesRead;
                if (totalLength is > 0)
                {
                    var pct = Math.Clamp((double)totalRead / totalLength.Value * 100.0, 0.0, 100.0);
                    if (pct - lastReportedPct >= 1.0 || pct >= 100.0)
                    {
                        lastReportedPct = pct;
                        onPercent?.Invoke(pct);
                    }
                }
            }

            if (lastReportedPct < 100.0)
            {
                onPercent?.Invoke(100.0);
            }
        }
        catch (OperationCanceledException)
        {
            throw new UpdateException("Update cancelled.");
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateException($"Download failed: {ex.Message}");
        }
    }

    private static string? FindPkexec()
    {
        foreach (var candidate in new[] { "/usr/bin/pkexec", "/bin/pkexec", "/run/wrappers/bin/pkexec" })
        {
            if (SubprocessRunner.IsExecutable(candidate))
            {
                return candidate;
            }
        }

        return SubprocessRunner.FindExecutable("pkexec");
    }

    private static int GetExistingFileMode(string path)
    {
        const int defaultMode = 0x1ED; // 0o755
        if (!OperatingSystem.IsLinux())
        {
            return defaultMode;
        }

        try
        {
            return (((int)File.GetUnixFileMode(path)) & 0xFFF) | defaultMode;
        }
        catch
        {
            return defaultMode;
        }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        var probe = Path.Combine(dir, $".disk-view-write-test-{Environment.ProcessId}-{Random.Shared.Next(100_000)}");
        try
        {
            using (File.Create(probe))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex(@"^org\.freedesktop\.Flatpak=talk$", RegexOptions.Multiline)]
    private static partial Regex FlatpakSpawnPermissionRegex();

    [GeneratedRegex(@"^(\d+)")]
    private static partial Regex LeadingDigitsRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})(?:\s+\*?(.+))?$")]
    private static partial Regex Sha256LineRegex();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256HexRegex();
}
