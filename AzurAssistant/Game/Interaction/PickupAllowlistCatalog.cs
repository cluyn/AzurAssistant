using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Game.Interaction;

public sealed class PickupAllowlistCatalog
{
    private static readonly string[] GameCategories = ["浆果", "药材", "花卉", "食材", "建材"];
    private static readonly Lazy<PickupAllowlistCatalog> BuiltIn = new(() =>
        Load(Path.Combine(AppContext.BaseDirectory, "assets", "realtime", "pickup-allowlist.json")));
    public static PickupAllowlistCatalog Default => BuiltIn.Value;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Categories { get; }
    private readonly FrozenSet<string> _names;
    private readonly FrozenDictionary<string, string> _aliases;

    private PickupAllowlistCatalog(Dictionary<string, string[]> categories, Dictionary<string, string> aliases)
    {
        var groups = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (group, items) in categories)
        {
            if (!ValidName(group) || group == "自定义" || items is null || items.Length == 0
                || items.Any(name => !ValidName(name) || !names.Add(name)))
                throw new InvalidDataException($"采集物白名单分类或名称无效：{group}");
            groups.Add(group, Array.AsReadOnly(items));
        }
        foreach (var (alias, name) in aliases)
            if (!ValidName(alias) || names.Contains(alias) || !names.Contains(name))
                throw new InvalidDataException($"采集物白名单别名无效：{alias}");
        Categories = new ReadOnlyDictionary<string, IReadOnlyList<string>>(groups);
        _names = names.ToFrozenSet(StringComparer.Ordinal);
        _aliases = aliases.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool ValidName(string? name) => !string.IsNullOrEmpty(name) && PickupPreferences.CleanName(name) == name;

    public static PickupAllowlistCatalog Load(string path)
    {
        var data = JsonSerializer.Deserialize<CatalogData>(File.ReadAllText(path), JsonSerializerOptions.Web);
        if (data?.SchemaVersion != 1) throw new InvalidDataException("采集物白名单版本不受支持。");
        if (data.Categories is null || !GameCategories.All(data.Categories.ContainsKey) || data.Aliases is null)
            throw new InvalidDataException("采集物白名单缺少分类或别名。");
        return new(data.Categories, data.Aliases);
    }

    private sealed record CatalogData(int SchemaVersion, Dictionary<string, string[]> Categories, Dictionary<string, string> Aliases);

    public static bool IsChestName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Contains("宝箱", StringComparison.Ordinal);

    public static bool IsEggName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var clean = CleanEggPunctuation(name);
        if (clean.Length < 2) return false;
        if (clean == EggPickupReward.ItemName) return true;
        if (clean.EndsWith('蛋') && clean.All(c => char.IsLetterOrDigit(c) || c is '·' or '-' or '（' or '）' or '(' or ')'))
            return true;
        return IsNearMysteryEgg(clean);
    }

    private static string CleanEggPunctuation(string name) =>
        name.Trim().TrimEnd('?', '？', '!', '！', '.', '。', '…');

    private static bool IsNearMysteryEgg(string clean)
    {
        const string target = EggPickupReward.ItemName;
        if (clean.Length != target.Length) return false;
        var diffs = 0;
        for (var i = 0; i < target.Length; i++)
            if (clean[i] != target[i] && ++diffs > 1) return false;
        return diffs <= 1 && (clean[^1] == '蛋' || clean.StartsWith("神秘", StringComparison.Ordinal));
    }

    public string CanonicalName(string name)
    {
        var trimmedEgg = CleanEggPunctuation(name);
        if (_names.Contains(EggPickupReward.ItemName) && (trimmedEgg == EggPickupReward.ItemName || IsNearMysteryEgg(trimmedEgg)))
            return EggPickupReward.ItemName;
        if (trimmedEgg.Length >= 2 && trimmedEgg.EndsWith('蛋'))
            return _aliases.GetValueOrDefault(trimmedEgg, trimmedEgg);
        return _aliases.GetValueOrDefault(name, name);
    }
    public bool IsOfficial(string name) => _names.Contains(CanonicalName(name));

    public bool Allows(string name, PickupPreferences preferences)
    {
        var canonical = CanonicalName(name);
        if (!preferences.IsEnabled(canonical)) return false;
        if (_names.Contains(canonical) || preferences.IsCustom(canonical)) return true;
        // Wild named kibo eggs (e.g. 柔风鹰蛋, 布鲁达蛋, 普通的恩赞奇波蛋) share the "神秘的蛋" egg allowlist toggle.
        return IsEggName(canonical) && preferences.IsEnabled(EggPickupReward.ItemName);
    }

    public PickupPreferences Normalize(PickupPreferences preferences)
    {
        string StoredName(string name) => name is "派派" or "普通派派" && _names.Contains("派派树") ? "派派树" : CanonicalName(name);
        if (!preferences.CustomNames.Any(n => _names.Contains(StoredName(n))) && !preferences.DisabledNames.Any(n => StoredName(n) != n)) return preferences;
        return new(preferences.CustomNames.Where(n => !_names.Contains(StoredName(n))).ToArray(),
            preferences.DisabledNames.Select(StoredName).ToArray());
    }
}
