using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using OpenCvSharp;

namespace AzurAssistant.Vision;

public sealed record CloudVisionConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("baseUrl")] public string BaseUrl { get; init; } = "";
    [JsonPropertyName("apiKey")] public string ApiKey { get; init; } = "";
    [JsonPropertyName("model")] public string Model { get; init; } = "qwen3.6-flash";
    [JsonPropertyName("fallbackBaseUrl")] public string? FallbackBaseUrl { get; init; }
    [JsonPropertyName("fallbackApiKey")] public string? FallbackApiKey { get; init; }
    [JsonPropertyName("fallbackModel")] public string? FallbackModel { get; init; }
    [JsonPropertyName("timeoutSeconds")] public int TimeoutSeconds { get; init; } = 12;
    [JsonPropertyName("minIntervalMilliseconds")] public int MinIntervalMilliseconds { get; init; } = 2500;

    [JsonIgnore]
    public bool HasPrimary => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model);

    [JsonIgnore]
    public bool HasFallback => !string.IsNullOrWhiteSpace(FallbackBaseUrl) && !string.IsNullOrWhiteSpace(FallbackApiKey) && !string.IsNullOrWhiteSpace(FallbackModel);
}

internal sealed record PopupRecoveryAdvice(string Action, ClientPoint? ClickPoint, string Reason, string ModelUsed);
internal sealed record MapPinPanelAdvice(string Panel, ClientPoint? CreateButton, ClientPoint? KiboIcon, string Reason, string ModelUsed);
internal sealed record StuckRecoveryAdvice(string Action, ClientPoint? ClickPoint, string Reason, string ModelUsed);
internal sealed record KiboInspectResult(bool Confirmed, string Confidence, string Summary, string ModelUsed);

/// <summary>
/// Low-frequency cloud VLM fallback advisor (OpenAI-compatible chat completions with native Qwen 0..1000 coordinate mapping).
/// Never invoked on the hot navigation/cruising path; triggers only on anomalies, unknown popups, stuck waypoints, or async archive tagging.
/// </summary>
internal sealed class CloudVisionAdvisor
{
    public static CloudVisionAdvisor Shared { get; } = new();

    private static readonly string[] ForbiddenReasonWords =
        ["购买", "充值", "消费", "氪金", "删除", "销毁", "注销", "退出游戏", "卸载", "传送", "创建并追踪"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _rateGate = new(1, 1);
    private readonly object _configGate = new();
    private readonly string _configPath;
    private readonly string? _fallbackConfigPath;
    private string? _loadedPath;
    private DateTime _configMtimeUtc = DateTime.MinValue;
    private CloudVisionConfig? _cachedConfig;
    private TimeSpan _lastCallAt = TimeSpan.MinValue;

    public CloudVisionAdvisor(string? configPath = null, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            _configPath = Path.Combine(AssistantPaths.Current.UserDirectory, "ai-vision.json");
            var localApp = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AzurAssistant", "ai-vision.json");
            _fallbackConfigPath = string.Equals(_configPath, localApp, StringComparison.OrdinalIgnoreCase) ? null : localApp;
        }
        else
        {
            _configPath = configPath;
            _fallbackConfigPath = null;
        }
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public string ConfigPath => _configPath;

    public CloudVisionConfig? CurrentConfig => LoadConfig();

    public bool IsAvailable(TaskContext? context = null)
    {
        if (context is { EnableCloudVisionAi: false }) return false;
        var cfg = LoadConfig();
        return cfg is { Enabled: true } && (cfg.HasPrimary || cfg.HasFallback);
    }

    public string StatusSummary
    {
        get
        {
            var cfg = LoadConfig();
            if (cfg is null) return $"未配置云端视觉配置文件（{Path.GetFileName(_configPath)}）";
            if (!cfg.Enabled) return "已在 ai-vision.json 中关闭";
            if (!cfg.HasPrimary && !cfg.HasFallback) return "配置缺少 API 地址或密钥";
            var primary = cfg.HasPrimary ? cfg.Model : cfg.FallbackModel;
            var backup = cfg.HasPrimary && cfg.HasFallback ? $" + {cfg.FallbackModel} 容灾" : "";
            return $"已就绪（{primary}{backup}）";
        }
    }

    internal static ClientPoint MapNormalizedPoint(double nx, double ny, int refWidth = 1920, int refHeight = 1080)
    {
        // Guard against models occasionally returning pixel coordinates directly instead of 0..1000.
        if (nx > 1000 || ny > 1000)
        {
            return new ClientPoint(
                Math.Clamp((int)Math.Round(nx), 0, refWidth - 1),
                Math.Clamp((int)Math.Round(ny), 0, refHeight - 1));
        }
        return new ClientPoint(
            Math.Clamp((int)Math.Round(nx * refWidth / 1000.0), 0, refWidth - 1),
            Math.Clamp((int)Math.Round(ny * refHeight / 1000.0), 0, refHeight - 1));
    }

    internal static bool IsSafePoint(ClientPoint pt) => pt.X is >= 24 and <= 1896 && pt.Y is >= 24 and <= 1056;

    internal static bool ContainsForbiddenIntent(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        foreach (var word in ForbiddenReasonWords)
            if (reason.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public async Task<PopupRecoveryAdvice?> AdvisePopupRecoveryAsync(FrameSnapshot frame, bool acceptHomeCenter,
        CancellationToken token, TaskContext? context = null)
    {
        if (!IsAvailable(context)) return null;
        var targetDesc = acceptHomeCenter ? "大世界、主菜单或家园中枢" : "大世界或主菜单";
        var prompt =
            $"你在分析游戏《蓝色星原》1920x1080截图（已缩放发送，请务必返回 0 到 1000 的归一化坐标 [nx, ny]）。" +
            $"自动化任务遇到了未知弹窗、公告、奖励结算、剧情对话或非预期界面，目标是安全回到{targetDesc}。" +
            "严格禁止点击购买/充值/消耗/删除/注销/退出游戏/传送等危险按钮；只允许关闭弹窗(×)、确认普通提示、点击空白处收起奖励或跳过对话。" +
            "仅输出严格 JSON：{\"action\":\"click|press_escape|none\",\"point\":[nx,ny],\"reason\":\"简短中文说明\"}。" +
            "若无需点击或不确定则 action 为 press_escape 或 none，point 设为 null。";
        var result = await QueryJsonAsync(frame, prompt, token, respectCooldown: true).ConfigureAwait(false);
        if (result is null) return null;
        using var doc = result.Value.Document;
        var root = doc.RootElement;
        var action = GetString(root, "action")?.ToLowerInvariant() ?? "none";
        var reason = GetString(root, "reason") ?? "";
        if (ContainsForbiddenIntent(reason)) return new("none", null, "拦截潜在高风险操作：" + reason, result.Value.Model);
        var pt = ReadNormalizedPoint(root, "point");
        if (action == "click")
        {
            if (pt is not { } safe || !IsSafePoint(safe))
                return new("press_escape", null, "坐标越界，降级为按 Esc：" + reason, result.Value.Model);
            return new("click", safe, reason, result.Value.Model);
        }
        return action == "press_escape"
            ? new("press_escape", null, reason, result.Value.Model)
            : new("none", null, reason, result.Value.Model);
    }

    public async Task<MapPinPanelAdvice?> AdviseMapPinPanelAsync(FrameSnapshot frame, CancellationToken token, TaskContext? context = null)
    {
        if (!IsAvailable(context)) return null;
        const string prompt =
            "你在分析游戏《蓝色星原》冒险地图 1920x1080 截图（请务必返回 0 到 1000 的归一化坐标 [nx, ny]）。" +
            "判断右侧是否打开了「标记点 / 创建标注」面板。" +
            "若右侧是传送锚点/传送详情（含「传送」字样）则 panel=\"teleport\"；" +
            "若是已有标记点详情（含「删除」「追踪」）则 panel=\"existing_pin\"；" +
            "若标注数已满(例如 50/50)则 panel=\"limit_reached\"；" +
            "若右侧确为新建标记点面板，则 panel=\"pin_create\"，并给出右下角纯「创建」按钮中心 create_button=[nx,ny]（绝对不能选左侧「创建并追踪」！）和第一行第2个兔子/奇波图标中心 kibo_icon=[nx,ny]；" +
            "若右侧无面板则 panel=\"none\"。" +
            "仅输出严格 JSON：{\"panel\":\"pin_create|limit_reached|teleport|existing_pin|none\",\"create_button\":[nx,ny],\"kibo_icon\":[nx,ny],\"reason\":\"简短说明\"}。";
        var result = await QueryJsonAsync(frame, prompt, token, respectCooldown: false).ConfigureAwait(false);
        if (result is null) return null;
        using var doc = result.Value.Document;
        var root = doc.RootElement;
        var panel = GetString(root, "panel")?.ToLowerInvariant() ?? "none";
        var reason = GetString(root, "reason") ?? "";
        if (panel != "pin_create")
            return new(panel, null, null, reason, result.Value.Model);

        var createBtn = ReadNormalizedPoint(root, "create_button");
        var kiboIcon = ReadNormalizedPoint(root, "kibo_icon");
        // Hard geometric safety zone: "创建" is strictly bottom-right (X >= 1660), NEVER "创建并追踪" (X ~ 1550).
        if (createBtn is not { X: >= 1660 and <= 1910, Y: >= 920 and <= 1060 })
            return new("none", null, null, $"AI 返回的创建按钮坐标超出安全区（{createBtn}）", result.Value.Model);
        if (kiboIcon is not { X: >= 1450 and <= 1890, Y: >= 160 and <= 420 })
            kiboIcon = null;
        return new("pin_create", createBtn, kiboIcon, reason, result.Value.Model);
    }

    public async Task<StuckRecoveryAdvice?> AdviseStuckRecoveryAsync(FrameSnapshot frame, bool flying,
        CancellationToken token, TaskContext? context = null)
    {
        if (!IsAvailable(context)) return null;
        var modeDesc = flying ? "正在飞行坐骑上前进" : "正在地面奔跑/骑行前进";
        var prompt =
            $"你在分析游戏《蓝色星原》1920x1080截图（请返回 0 到 1000 归一化坐标）。角色{modeDesc}但持续卡住未接近目标。" +
            "请判断卡住原因并给出唯一一个最安全的脱困动作：" +
            "1) 若画面被意外弹窗/菜单/教学/对话遮挡，可点击安全关闭按钮返回 dismiss_ui 并提供 point=[nx,ny]，或返回 press_escape；" +
            "2) 若角色正前方被峭壁/树干/建筑/栏杆顶住，右侧较空旷返回 strafe_right，左侧较空旷返回 strafe_left，上方可拉高越过返回 ascend；" +
            "3) 若无法判断或严重卡死返回 skip。" +
            "仅输出严格 JSON：{\"action\":\"dismiss_ui|press_escape|strafe_left|strafe_right|ascend|skip\",\"point\":[nx,ny],\"reason\":\"简短中文说明\"}。";
        var result = await QueryJsonAsync(frame, prompt, token, respectCooldown: true).ConfigureAwait(false);
        if (result is null) return null;
        using var doc = result.Value.Document;
        var root = doc.RootElement;
        var action = GetString(root, "action")?.ToLowerInvariant() ?? "skip";
        var reason = GetString(root, "reason") ?? "";
        var pt = ReadNormalizedPoint(root, "point");
        if (action == "dismiss_ui")
        {
            if (ContainsForbiddenIntent(reason) || pt is not { } safe || !IsSafePoint(safe))
                return new("press_escape", null, reason, result.Value.Model);
            return new("dismiss_ui", safe, reason, result.Value.Model);
        }
        if (action is "press_escape" or "strafe_left" or "strafe_right" or "ascend")
            return new(action, null, reason, result.Value.Model);
        return new("skip", null, reason, result.Value.Model);
    }

    public async Task<KiboInspectResult?> InspectSpecialKiboAsync(FrameSnapshot frame, CancellationToken token, TaskContext? context = null)
    {
        if (!IsAvailable(context)) return null;
        const string prompt =
            "你在复核游戏《蓝色星原》自动扫图截下的「特殊奇波/闪光蛋」现场截图。" +
            "请判断画面中是否真的出现了特殊奇波标识（头顶闪亮特殊奇波图标/异色奇波/特殊蛋图标），还是普通地形/UI反光误判。" +
            "仅输出严格 JSON：{\"confirmed\":true|false,\"confidence\":\"high|medium|low\",\"summary\":\"15字内简短描述（如：草坡上方可见特殊奇波头标）\"}。";
        var result = await QueryJsonAsync(frame, prompt, token, respectCooldown: false).ConfigureAwait(false);
        if (result is null) return null;
        using var doc = result.Value.Document;
        var root = doc.RootElement;
        var confirmed = root.TryGetProperty("confirmed", out var cEl) && cEl.ValueKind == JsonValueKind.True;
        var confidence = GetString(root, "confidence")?.ToLowerInvariant() ?? "medium";
        var summary = GetString(root, "summary") ?? (confirmed ? "AI 确认发现特殊奇波" : "AI 提示可能为误报");
        return new(confirmed, confidence, summary, result.Value.Model);
    }

    private async Task<(JsonDocument Document, string Model)?> QueryJsonAsync(FrameSnapshot frame, string prompt,
        CancellationToken token, bool respectCooldown)
    {
        var cfg = LoadConfig();
        if (cfg is null || !cfg.Enabled || (!cfg.HasPrimary && !cfg.HasFallback)) return null;

        await _rateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (respectCooldown)
            {
                var now = Stopwatch.GetElapsedTime(0);
                var minInterval = TimeSpan.FromMilliseconds(Math.Clamp(cfg.MinIntervalMilliseconds, 500, 15000));
                if (_lastCallAt != TimeSpan.MinValue && now - _lastCallAt < minInterval)
                    return null;
            }
            _lastCallAt = Stopwatch.GetElapsedTime(0);
        }
        finally { _rateGate.Release(); }

        var jpegBase64 = EncodeJpegBase64(frame, targetWidth: 960, targetHeight: 540, quality: 72);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 4, 30));

        if (cfg.HasPrimary)
        {
            var doc = await SendOnceAsync(cfg.BaseUrl, cfg.ApiKey, cfg.Model, jpegBase64, prompt, timeout, token).ConfigureAwait(false);
            if (doc is not null) return (doc, cfg.Model);
        }
        if (cfg.HasFallback)
        {
            var doc = await SendOnceAsync(cfg.FallbackBaseUrl!, cfg.FallbackApiKey!, cfg.FallbackModel!, jpegBase64, prompt, timeout, token).ConfigureAwait(false);
            if (doc is not null) return (doc, cfg.FallbackModel!);
        }
        return null;
    }

    private async Task<JsonDocument?> SendOnceAsync(string baseUrl, string apiKey, string model,
        string jpegBase64, string prompt, TimeSpan timeout, CancellationToken token)
    {
        var endpoint = baseUrl.TrimEnd('/') + "/chat/completions";
        var payload = new
        {
            model,
            enable_thinking = false,
            temperature = 0,
            max_tokens = 200,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{jpegBase64}" } },
                        new { type = "text", text = prompt }
                    }
                }
            }
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var envelope = JsonDocument.Parse(body);
            if (!envelope.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;
            var content = choices[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(content)) return null;
            return ParseStrictJson(content);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    internal static JsonDocument? ParseStrictJson(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonDocument.Parse(text[start..(end + 1)]); }
        catch (JsonException) { return null; }
    }

    internal static unsafe string EncodeJpegBase64(FrameSnapshot frame, int targetWidth = 960, int targetHeight = 540, int quality = 72)
    {
        fixed (byte* ptr = frame.Pixels.Span)
        {
            using var bgra = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)ptr);
            using var bgr = new Mat();
            Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
            using var resized = new Mat();
            Cv2.Resize(bgr, resized, new Size(targetWidth, targetHeight), interpolation: InterpolationFlags.Area);
            Cv2.ImEncode(".jpg", resized, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, quality));
            return Convert.ToBase64String(bytes);
        }
    }

    private CloudVisionConfig? LoadConfig()
    {
        lock (_configGate)
        {
            try
            {
                var path = File.Exists(_configPath)
                    ? _configPath
                    : _fallbackConfigPath is not null && File.Exists(_fallbackConfigPath)
                        ? _fallbackConfigPath
                        : null;
                if (path is null)
                {
                    _cachedConfig = null;
                    _loadedPath = null;
                    _configMtimeUtc = DateTime.MinValue;
                    return null;
                }
                var mtime = File.GetLastWriteTimeUtc(path);
                if (_cachedConfig is not null && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) && mtime == _configMtimeUtc)
                    return _cachedConfig;
                var json = File.ReadAllText(path, Encoding.UTF8);
                _cachedConfig = JsonSerializer.Deserialize<CloudVisionConfig>(json, JsonOptions);
                _loadedPath = path;
                _configMtimeUtc = mtime;
                return _cachedConfig;
            }
            catch
            {
                return _cachedConfig;
            }
        }
    }

    private static string? GetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static ClientPoint? ReadNormalizedPoint(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 2)
            return null;
        if (!el[0].TryGetDouble(out var nx) || !el[1].TryGetDouble(out var ny)) return null;
        if (!double.IsFinite(nx) || !double.IsFinite(ny)) return null;
        return MapNormalizedPoint(nx, ny);
    }
}

/// <summary>Thread-safe store for async AI verification badges under 特殊标记\kibo-ai-notes.json (consumed by KiboWebViewer).</summary>
internal static class KiboAiNoteStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public sealed record NoteEntry(
        [property: JsonPropertyName("confirmed")] bool Confirmed,
        [property: JsonPropertyName("confidence")] string Confidence,
        [property: JsonPropertyName("summary")] string Summary,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("updatedAt")] string UpdatedAt);

    public static void Save(string markerRoot, string dateFolder, string stem, KiboInspectResult result)
    {
        var key = $"{dateFolder}/{stem}";
        var filePath = Path.Combine(markerRoot, "kibo-ai-notes.json");
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(markerRoot);
                Dictionary<string, NoteEntry> notes = new(StringComparer.Ordinal);
                if (File.Exists(filePath))
                {
                    var existing = JsonSerializer.Deserialize<Dictionary<string, NoteEntry>>(File.ReadAllText(filePath, Encoding.UTF8));
                    if (existing is not null) notes = new(existing, StringComparer.Ordinal);
                }
                notes[key] = new NoteEntry(
                    result.Confirmed,
                    result.Confidence,
                    result.Summary,
                    result.ModelUsed,
                    DateTimeOffset.Now.ToString("O"));
                var temp = $"{filePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(temp, JsonSerializer.Serialize(notes, JsonOptions), Utf8NoBom);
                    File.Move(temp, filePath, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            catch { }
        }
    }
}
