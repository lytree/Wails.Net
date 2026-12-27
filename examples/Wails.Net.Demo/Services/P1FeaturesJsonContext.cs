using System.Text.Json.Serialization;

namespace Wails.Net.Demo.Services;

// Keep the pre-existing frontend JSON field names (camelCase); typed contracts
// make the same responses available in trimmed macOS builds.
internal sealed record ApplicationStatusDto
{
    public bool IsRunning { get; init; }
    public bool ShouldQuit { get; init; }
    public bool HasPostShutdownHook { get; init; }
    public bool HasShouldQuitHook { get; init; }
}

internal sealed record UpdateStatusDto
{
    public string? Version { get; init; }
    public string Provider { get; init; } = string.Empty;
    public string? DownloadUrl { get; init; }
    public string ReleaseNotes { get; init; } = string.Empty;
    public bool IsNewer { get; init; }
}

internal sealed record UpdateErrorDto(string Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ApplicationStatusDto))]
[JsonSerializable(typeof(UpdateStatusDto))]
[JsonSerializable(typeof(UpdateErrorDto))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class P1FeaturesJsonContext : JsonSerializerContext
{
}
