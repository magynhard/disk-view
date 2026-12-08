using System.Text.Json.Serialization;
using DiskView.Core.Cli;
using DiskView.Core.Updater;

namespace DiskView.Core.Json;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(UpdateStateData))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(GitHubReleaseAssetDto))]
[JsonSerializable(typeof(CliCheckUpdateDto))]
[JsonSerializable(typeof(CliSelfUpdateUpToDateDto))]
[JsonSerializable(typeof(CliSelfUpdateDoneDto))]
[JsonSerializable(typeof(CliCommandStatusDto))]
[JsonSerializable(typeof(SummaryReportDto))]
[JsonSerializable(typeof(DetailsReportDto))]
public sealed partial class DiskViewJsonContext : JsonSerializerContext;
