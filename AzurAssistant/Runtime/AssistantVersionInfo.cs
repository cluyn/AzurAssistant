using System.IO;
using System.Reflection;
using System.Text.Json;

namespace AzurAssistant.Runtime;

public sealed record AssistantVersionInfo(string ReleaseId, string BuildTimestamp)
{
    private static readonly Lazy<AssistantVersionInfo> Loaded = new(Load);
    public static AssistantVersionInfo Current => Loaded.Value;

    public string ShortBuildStamp => string.IsNullOrEmpty(BuildTimestamp) ? "" : $"构建 {BuildTimestamp}";

    public string WindowTitle => $"蔚蓝助手 {ReleaseId}";

    public string Banner => string.IsNullOrEmpty(BuildTimestamp)
        ? $"蔚蓝助手 {ReleaseId}"
        : $"蔚蓝助手 {ReleaseId}（{ShortBuildStamp}）";

    private static AssistantVersionInfo Load()
    {
        var releaseId = "v1.1";
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "release.json");
            if (File.Exists(path)
                && JsonSerializer.Deserialize<AssistantRelease>(File.ReadAllText(path)) is { } release
                && !string.IsNullOrWhiteSpace(release.ReleaseId))
            {
                releaseId = release.ReleaseId.Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }

        var assembly = typeof(AssistantVersionInfo).Assembly;
        var stamp = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attr => string.Equals(attr.Key, "BuildTimestamp", StringComparison.Ordinal))
            ?.Value?.Trim() ?? "";
        if (string.IsNullOrEmpty(stamp))
        {
            try
            {
                var location = assembly.Location;
                if (!string.IsNullOrEmpty(location) && File.Exists(location))
                    stamp = File.GetLastWriteTime(location).ToString("yyyy-MM-dd HH:mm");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new(releaseId, stamp);
    }
}
