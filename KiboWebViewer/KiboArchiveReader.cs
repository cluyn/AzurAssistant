using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;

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
    IReadOnlyList<KiboPictureDto> Pictures,
    bool Caught,
    string? CaughtAt,
    bool? AiConfirmed = null,
    string? AiSummary = null);

public sealed record KiboDateSummaryDto(string Date, int Count);

public sealed record KiboArchiveResponse(
    IReadOnlyList<KiboDateSummaryDto> Dates,
    string? SelectedDate,
    int TotalCount,
    int UncaughtCount,
    int CaughtCount,
    IReadOnlyList<KiboCardDto> Cards,
    string ServerTime);

public sealed class KiboCaughtStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _caught = new(StringComparer.Ordinal);

    private sealed class CaughtStateFile
    {
        [JsonPropertyName("caught")]
        public Dictionary<string, string>? Caught { get; set; }
    }

    public KiboCaughtStore(string filePath)
    {
        _filePath = filePath;
        LoadInitial();
    }

    public string FilePath => _filePath;

    public static string GetDefaultCaughtPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "AzurAssistant", "kibo-caught.json");
    }

    public static string ResolveCaughtPath(string? configPath)
    {
        var envPath = Environment.GetEnvironmentVariable("KIBO_CAUGHT_FILE");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath.Trim();

        if (!string.IsNullOrWhiteSpace(configPath))
        {
            var dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(dir))
                return Path.Combine(dir, "kibo-caught.json");
        }

        return GetDefaultCaughtPath();
    }

    public IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, string>(_caught, StringComparer.Ordinal);
        }
    }

    public string? SetCaught(string cardId, bool caught)
    {
        lock (_gate)
        {
            string? caughtAt;
            if (caught)
            {
                if (!_caught.TryGetValue(cardId, out caughtAt) || string.IsNullOrWhiteSpace(caughtAt))
                {
                    caughtAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    _caught[cardId] = caughtAt;
                }
            }
            else
            {
                _caught.Remove(cardId);
                caughtAt = null;
            }

            SaveLocked();
            return caughtAt;
        }
    }

    private void LoadInitial()
    {
        if (!File.Exists(_filePath))
            return;

        try
        {
            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
                return;

            var parsed = JsonSerializer.Deserialize<CaughtStateFile>(json);
            if (parsed?.Caught is null)
                return;

            foreach (var (key, value) in parsed.Caught)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                    _caught[key] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"读取捕获状态文件失败 ({_filePath}): {ex.Message}");
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var model = new CaughtStateFile
        {
            Caught = new Dictionary<string, string>(_caught, StringComparer.Ordinal)
        };
        var json = JsonSerializer.Serialize(model, JsonOptions);
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }
}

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

    private sealed class AiNoteEntry
    {
        [JsonPropertyName("confirmed")] public bool Confirmed { get; set; }
        [JsonPropertyName("summary")] public string? Summary { get; set; }
    }

    private static IReadOnlyDictionary<string, AiNoteEntry>? LoadAiNotes(string markerRoot)
    {
        var path = Path.Combine(markerRoot, "kibo-ai-notes.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, AiNoteEntry>>(File.ReadAllText(path, Encoding.UTF8));
        }
        catch { return null; }
    }

    public static KiboArchiveResponse Read(
        string markerRoot,
        string? filterDate = null,
        IReadOnlyDictionary<string, string>? caughtMap = null)
    {
        var nowText = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (!Directory.Exists(markerRoot))
            return new([], filterDate, 0, 0, 0, [], nowText);

        var aiNotes = LoadAiNotes(markerRoot);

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
            var dayCards = ReadDay(day.Folder, day.Date!.Value, caughtMap, aiNotes).ToArray();
            if (dayCards.Length == 0) continue;
            dates.Add(new(day.FolderName, dayCards.Length));
            total += dayCards.Length;
            if (string.IsNullOrEmpty(filterDate) || string.Equals(filterDate, day.FolderName, StringComparison.Ordinal))
                allCards.AddRange(dayCards);
        }

        var caughtCount = allCards.Count(c => c.Caught);
        var uncaughtCount = allCards.Count - caughtCount;

        return new(dates, string.IsNullOrEmpty(filterDate) ? null : filterDate, total, uncaughtCount, caughtCount, allCards, nowText);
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

    private static IEnumerable<KiboCardDto> ReadDay(string folder, DateOnly date,
        IReadOnlyDictionary<string, string>? caughtMap,
        IReadOnlyDictionary<string, AiNoteEntry>? aiNotes)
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
            var caughtAt = caughtMap is not null && caughtMap.TryGetValue(id, out var ts) && !string.IsNullOrWhiteSpace(ts)
                ? ts
                : null;
            AiNoteEntry? aiNote = null;
            aiNotes?.TryGetValue($"{dateText}/{group[0].Name}", out aiNote);
            yield return new KiboCardDto(
                id,
                group[0].Name,
                dateText,
                timeText,
                $"{dateText} {timeText}",
                pictures,
                caughtAt is not null,
                caughtAt,
                aiNote is not null ? aiNote.Confirmed : null,
                aiNote?.Summary);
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
