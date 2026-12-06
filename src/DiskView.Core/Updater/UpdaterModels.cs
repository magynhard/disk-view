namespace DiskView.Core.Updater;

public sealed class UpdateException(string message) : Exception(message);

public enum RuntimeKind
{
    AppImage,
    Flatpak,
    Native,
}

public sealed record SoftwareCenterInfo(
    string Name,
    IReadOnlyList<string> Command);

public sealed record UpdateReleaseInfo(
    string Version,
    string TagName,
    string ReleaseUrl,
    string Notes,
    string? AssetName,
    string? AssetUrl,
    string? Sha256Url,
    ulong AssetSize = 0)
{
    public bool CanSelfUpdate => !string.IsNullOrEmpty(AssetUrl) && !string.IsNullOrEmpty(Sha256Url);
}

public sealed record UpdateCheckResult(
    string CurrentVersion,
    bool UpdateAvailable,
    UpdateReleaseInfo? Release,
    RuntimeKind Runtime,
    string? AppImagePath)
{
    public bool CanSelfUpdate =>
        Runtime == RuntimeKind.AppImage &&
        UpdateAvailable &&
        !string.IsNullOrEmpty(AppImagePath) &&
        Release?.CanSelfUpdate == true;
}

public sealed record UpdateProgress(
    string Stage,
    double Fraction,
    string Detail = "");
