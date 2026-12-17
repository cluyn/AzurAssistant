using System.Globalization;
using System.Text.RegularExpressions;

namespace KiboWebViewer;

public sealed record KiboPictureDto(
    string Date,
    string FileName,
    string? Label,
    long VersionTicks,
    long SizeBytes,
    string ThumbUrl,
    string ViewUrl,
    string RawUrl);

public sealed record KiboCardDto(
    string Id,
    string Name,
    string Date,
    string Time,
    string Timestamp,
    IReadOnlyList<KiboPictureDto> Pictures);

public sealed record KiboDateSummaryDto(string Date, int Count);

public sealed record KiboArchiveResponse(
    IReadOnlyList<KiboDateSummaryDto> Dates,
    string? SelectedDate,
    int TotalCount,
    IReadOnlyList<KiboCardDto> Cards,
    string ServerTime);

public static class KiboArchiveReader
{
    private static readonly Regex FileNameRegex = new(
        @"^(特殊奇波[零一二三四五六七八九十百千万亿]*)([0-9]{2}-[0-9]{2}-[0-9]{2})(-地图)?\.png$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DateFolderRegex = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private sealed record Shot(string Path, string FileName, string Name, TimeOnly Time, bool IsMap, bool Numbered, long VersionTicks, long SizeBytes);

    public static string GetDefaultMarkerRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "AzurAssistant", "logs", "特殊标记");
    }

    public static KiboArchiveResponse Read(string markerRoot, string? filterDate = null)
    {
        var nowText = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (!Directory.Exists(markerRoot))
            return new([], filterDate, 0, [], nowText);

        var dayFolders = Directory.EnumerateDirectories(markerRoot)
            .Select(folder => (Folder: folder, FolderName: Path.GetFileName(folder), Date: ReadDate(Path.GetFileName(folder))))
            .Where(d => d.Date.HasValue)
            .OrderByDescending(d => d.Date!.Value)
            .ToArray();

        var dates = new List<KiboDateSummaryDto>(dayFolders.Length);
        var allCards = new List<KiboCardDto>();
        var total = 0;

        foreach (var day in dayFolders)
        {
            var dayCards = ReadDay(day.Folder, day.Date!.Value).ToArray();
            if (dayCards.Length == 0) continue;
            dates.Add(new(day.FolderName, dayCards.Length));
            total += dayCards.Length;
            if (string.IsNullOrEmpty(filterDate) || string.Equals(filterDate, day.FolderName, StringComparison.Ordinal))
                allCards.AddRange(dayCards);
        }

        return new(dates, string.IsNullOrEmpty(filterDate) ? null : filterDate, total, allCards, nowText);
    }

    public static string? ResolveSafeImagePath(string markerRoot, string date, string fileName)
    {
        if (!DateFolderRegex.IsMatch(date) || !ReadDate(date).HasValue) return null;
        if (string.IsNullOrWhiteSpace(fileName)
            || Path.GetFileName(fileName) != fileName
            || !FileNameRegex.IsMatch(fileName))
            return null;

        var fullRoot = Path.GetFullPath(markerRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, date, fileName));
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;

        return File.Exists(candidate) ? candidate : null;
    }

    private static DateOnly? ReadDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static IEnumerable<KiboCardDto> ReadDay(string folder, DateOnly date)
    {
        var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(folder, "特殊奇波*.png"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var groups = files
            .Select(Parse)
            .OfType<Shot>()
            .GroupBy(shot => shot.Numbered ? shot.Name : shot.Path, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups
            .Select(items => items.OrderBy(shot => shot.IsMap).ThenBy(shot => shot.Time).ToArray())
            .OrderByDescending(items => items[0].Time))
        {
            if (group.Length == 2 && !group[1].IsMap && group[1].Time - group[0].Time > TimeSpan.FromHours(12))
                Array.Reverse(group);

            var pictures = group.Select((shot, index) =>
            {
                var label = shot.IsMap || index == 1 ? "地图" : group.Length > 1 ? "现场" : null;
                var encodedFile = Uri.EscapeDataString(shot.FileName);
                var baseUrl = $"/api/image/{dateText}/{encodedFile}";
                var ver = shot.VersionTicks;
                return new KiboPictureDto(
                    dateText,
                    shot.FileName,
                    label,
                    ver,
                    shot.SizeBytes,
                    $"{baseUrl}?mode=thumb&v={ver}",
                    $"{baseUrl}?mode=view&v={ver}",
                    $"{baseUrl}?mode=raw&v={ver}");
            }).ToArray();

            var timeText = group[0].Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var id = $"{dateText}/{group[0].Name}/{timeText}";
            yield return new KiboCardDto(
                id,
                group[0].Name,
                dateText,
                timeText,
                $"{dateText} {timeText}",
                pictures);
        }
    }

    private static Shot? Parse(string path)
    {
        var fileName = Path.GetFileName(path);
        var match = FileNameRegex.Match(fileName);
        if (!match.Success || !TimeOnly.TryParseExact(match.Groups[2].Value, "HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
            return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0) return null;
            var name = match.Groups[1].Value;
            return new Shot(path, fileName, name, time, match.Groups[3].Success, name.Length > "特殊奇波".Length,
                info.LastWriteTimeUtc.Ticks, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
