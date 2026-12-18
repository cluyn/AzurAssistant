using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal enum PinPanelAction { None, Confirm, AbortForbidden, LimitReached }

internal sealed record PinPanelDecision(PinPanelAction Action, ClientPoint? ClickPoint, string Reason, ClientPoint? IconPoint = null);

internal sealed class RouteMarkerFound(NavigationObservation world, FrameSnapshot detected, bool egg, bool kibo,
    MapPosition? detectedPosition = null) : Exception
{
    public NavigationObservation World { get; } = world;
    public FrameSnapshot Detected { get; } = detected;
    public bool Egg { get; } = egg;
    public bool Kibo { get; } = kibo;
    public MapPosition? DetectedPosition { get; } = detectedPosition ?? world.Position;
}

internal sealed class RouteMarkers(bool eggs, bool kibo, string? logDirectory,
    Func<RouteMarkerFound, RouteMarkerFound?>? onConfirmed = null, RouteMarkers.Counter? specialCount = null) : IDisposable
{
    internal sealed class Counter(TimeSpan clearDelay)
    {
        private int _confirmed, _candidate = -1;
        private TimeSpan _since, _last;
        private readonly object _gate = new();
        public bool Observe(int current, TimeSpan time, bool newObservationSeries = false)
        {
            lock (_gate)
            {
                if (time <= _last && _candidate >= 0) return false;
                var interrupted = time - _last >= TimeSpan.FromSeconds(2);
                _last = time;
                if (_candidate != current || interrupted || newObservationSeries)
                {
                    _candidate = current;
                    _since = time;
                    return false;
                }
                if (current < _confirmed && time - _since < clearDelay) return false;
                var rose = current > _confirmed;
                _confirmed = current;
                return rose;
            }
        }
    }
    private readonly Counter _eggs = new(TimeSpan.Zero), _kibo = specialCount ?? new(TimeSpan.FromSeconds(10));
    private readonly WorldMarkerReader _reader = new(eggs, kibo);
    private TimeSpan _last;
    private Task<(int Eggs, int Kibo)>? _reading;
    private NavigationObservation? _sample;
    public void Observe(NavigationObservation world)
    {
        if (_reading is { IsCompleted: false }) return;
        if (_reading is not null)
        {
            var result = _reading.GetAwaiter().GetResult();
            _reading = null;
            var previous = _sample!;
            if (previous.Frame.SameViewport(world.Frame) && world.Frame.SystemTimestamp - previous.Frame.SystemTimestamp < TimeSpan.FromSeconds(2))
            {
                var egg = _eggs.Observe(result.Eggs, previous.Frame.SystemTimestamp);
                var special = kibo && _kibo.Observe(result.Kibo, previous.Frame.SystemTimestamp);
                if (egg || special)
                {
                    var found = new RouteMarkerFound(world, previous.Frame, egg, special, previous.Position);
                    if (onConfirmed is null) throw found;
                    if (onConfirmed(found) is { } action) throw action;
                }
            }
        }
        if (world.Frame.SystemTimestamp - _last < TimeSpan.FromMilliseconds(450)) return;
        _last = world.Frame.SystemTimestamp;
        var frame = world.Frame;
        _sample = world;
        _reading = Task.Run(() => _reader.Count(frame));
    }
    internal sealed record Pictures(string Folder, string[] Stems);
    private readonly string _root = Path.GetFullPath(logDirectory ?? Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "logs"));

    public Pictures SaveWorld(RouteMarkerFound found) => SaveWorldIn(_root, found);

    internal static Pictures SaveWorld(string? logDirectory, RouteMarkerFound found)
        => SaveWorldIn(Path.GetFullPath(logDirectory ?? Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "logs")), found);

    private static Pictures SaveWorldIn(string root, RouteMarkerFound found)
    {
        var clock = found.Detected.CapturedAt.ToLocalTime();
        var dateFolder = clock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var markerRoot = Path.Combine(root, "特殊标记");
        var folder = Path.Combine(markerRoot, dateFolder);
        Directory.CreateDirectory(folder);
        var stems = new List<string>(2);
        var image = Encode(found.Detected);
        foreach (var kind in new[] { found.Egg ? "神秘的蛋" : null, found.Kibo ? "特殊奇波" : null }.OfType<string>())
        {
            var stem = Reserve(folder, kind);
            SaveImage(image, folder, stem, clock, isMap: false);
            stems.Add(stem);
            if (kind == "特殊奇波" && CloudVisionAdvisor.Shared.IsAvailable())
            {
                var capturedFrame = found.Detected;
                var savedStem = stem;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await CloudVisionAdvisor.Shared.InspectSpecialKiboAsync(capturedFrame, CancellationToken.None).ConfigureAwait(false);
                        if (result is not null)
                            KiboAiNoteStore.Save(markerRoot, dateFolder, savedStem, result);
                    }
                    catch { }
                });
            }
        }
        return new(folder, stems.ToArray());
    }

    public void SaveMap(Pictures pictures, FrameSnapshot map)
    {
        var image = Encode(map);
        foreach (var stem in pictures.Stems)
            SaveImage(image, pictures.Folder, stem, map.CapturedAt.ToLocalTime(), isMap: true);
        new DailyLogStore(_root).Maintain();
    }

    // The monitor saves the scene. Only the route owner may use the map, after releasing action inputs.
    internal sealed class PendingScreenshots
    {
        private readonly object _gate = new();
        private List<Pending> _pending = [];
        private TimeSpan _departedAt;

        public Pictures SaveScene(string? directory, RouteMarkerFound found, int generation)
        {
            lock (_gate)
            {
                var scene = SaveWorld(directory, found);
                if (found.Detected.SystemTimestamp > _departedAt)
                    _pending.Add(new(scene, found.Detected, generation));
                return scene;
            }
        }

        public bool HasPending { get { lock (_gate) return _pending.Count > 0; } }

        public List<Pending>? Take()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return null;
                var saved = _pending;
                _pending = [];
                return saved;
            }
        }

        // A delayed observation from the departure must never be paired with the landing.
        public int Depart()
        {
            lock (_gate)
            {
                _departedAt = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                var count = _pending.Count;
                _pending.Clear();
                return count;
            }
        }
    }

    internal sealed record Pending(Pictures Scene, FrameSnapshot Frame, int Generation)
    {
        public bool Matches(TaskContext context, FrameSnapshot current) =>
            Generation == context.Execution.Generation && Frame.SystemTimestamp <= current.SystemTimestamp &&
            Frame.SameViewport(current) && context.Execution.IsObservationCurrent(Frame);
    }

    internal void SavePendingMaps(TaskContext context, IReadOnlyList<Pending> saved, FrameSnapshot map, CancellationToken token)
    {
        foreach (var entry in saved)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Matches(context, map) || !context.Execution.IsObservationCurrent(map))
            {
                context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
                continue;
            }
            try
            {
                SaveMap(entry.Scene, map);
                context.Log($"已补拍特殊奇波地图：{string.Join("、", entry.Scene.Stems)}（大世界、地区地图）");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { context.Log("特殊奇波的地区地图截图保存失败：" + e.Message); }
        }
    }

    private static readonly PixelRegion PinPanelOcrRegion = new(1320, 20, 600, 1050);
    private static readonly (int Dx, int Dy)[] AutoPinOffsets = [(34, 0), (-34, 0), (0, -34), (0, 34)];
    private static readonly ClientPoint KiboPinIconPoint = new(1622, 217);
    private static readonly string[] PinConfirmKeywords = ["创建", "确认标记", "添加标记", "放置标记", "确认", "确定", "保存"];
    private static readonly string[] PinForbiddenButtonWords = ["删除", "取消", "移除", "传送", "追踪"];
    private static readonly System.Text.RegularExpressions.Regex PinCountRegex = new(
        @"(?<used>\d+)\s*/\s*(?<limit>\d+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private int _savedAutoPinDiag;

    internal static PinPanelDecision AnalyzePinPanel(IReadOnlyList<TextRegion> texts)
    {
        if (texts is null || texts.Count == 0)
            return new(PinPanelAction.None, null, "未识别到右侧面板文字");

        // Safety priority 1: NEVER interact with any panel containing teleport text.
        var hasPinHeader = false;
        foreach (var r in texts)
        {
            if (string.IsNullOrWhiteSpace(r.Text)) continue;
            var compact = CompactText(r.Text);
            if (compact.Contains("传送", StringComparison.Ordinal))
                return new(PinPanelAction.AbortForbidden, null, $"检测到禁止关键词（传送）：{r.Text.Trim()}");
            if (compact.Contains("标记点", StringComparison.Ordinal)
                || compact.Contains("创建标注", StringComparison.Ordinal)
                || compact.Contains("点击输入标记名称", StringComparison.Ordinal))
                hasPinHeader = true;
        }

        // Safety priority 2: detect custom pin limit reached (keyword or "(50/50)" counter).
        foreach (var r in texts)
        {
            if (string.IsNullOrWhiteSpace(r.Text)) continue;
            var compact = CompactText(r.Text);
            if (compact.Contains("上限", StringComparison.Ordinal) || compact.Contains("已满", StringComparison.Ordinal))
                return new(PinPanelAction.LimitReached, null, $"地图标记已达上限：{r.Text.Trim()}");
            if (compact.Contains("标注", StringComparison.Ordinal) || compact.Contains("标记", StringComparison.Ordinal))
            {
                var m = PinCountRegex.Match(compact);
                if (m.Success
                    && int.TryParse(m.Groups["used"].Value, out var used)
                    && int.TryParse(m.Groups["limit"].Value, out var limit)
                    && limit > 0 && used >= limit)
                    return new(PinPanelAction.LimitReached, null, $"地图标记已达上限（{used}/{limit}）：{r.Text.Trim()}");
            }
        }

        // Priority 3: locate the safe confirm/create button in the lower right panel (Y >= 520).
        TextRegion? best = null;
        var bestExact = false;
        foreach (var r in texts)
        {
            if (r.Y < 520 || string.IsNullOrWhiteSpace(r.Text)) continue;
            var compact = CompactText(r.Text);
            if (PinForbiddenButtonWords.Any(word => compact.Contains(word, StringComparison.Ordinal)))
                continue;
            var exact = PinConfirmKeywords.Any(word => string.Equals(compact, word, StringComparison.Ordinal));
            var matched = exact || PinConfirmKeywords.Any(word => compact.Contains(word, StringComparison.Ordinal));
            if (!matched) continue;
            if (best is null || (exact && !bestExact) || (exact == bestExact && r.Y > best.Y))
            {
                best = r;
                bestExact = exact;
            }
        }
        if (best is not null)
        {
            var center = new ClientPoint((int)Math.Round(best.X + best.Width / 2), (int)Math.Round(best.Y + best.Height / 2));
            return new(PinPanelAction.Confirm, center, $"识别到创建/确认按钮：{best.Text.Trim()}",
                IconPoint: hasPinHeader ? KiboPinIconPoint : null);
        }

        // If another detail panel opened (e.g. clicking an existing marker or boss/resource node), dismiss and try another offset.
        if (texts.Any(r => !string.IsNullOrWhiteSpace(r.Text) &&
            (CompactText(r.Text).Contains("删除", StringComparison.Ordinal) || CompactText(r.Text).Contains("追踪", StringComparison.Ordinal))))
            return new(PinPanelAction.AbortForbidden, null, "命中已有图标或非创建面板，跳过该偏移");

        return new(PinPanelAction.None, null, "未检测到标点创建/确认按钮");

        static string CompactText(string text) => string.Concat(text.Trim().Where(c => !char.IsWhiteSpace(c)));
    }

    internal async Task TryAutoPinOnMapAsync(TaskContext context, NavigationSession session,
        INavigationRecognizer recognizer, NavigationObservation mapAnchor, CancellationToken token)
    {
        var createSent = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var rawBase = mapAnchor.PlayerMarker ?? new ClientPoint(960, 540);
            var basePoint = new ClientPoint(Math.Clamp(rawBase.X, 260, 1340), Math.Clamp(rawBase.Y, 180, 860));
            var frame = mapAnchor.Frame;
            var needFreshFrame = false;
            FrameSnapshot? lastAfterFrame = null;
            var lastAction = PinPanelAction.None;

            async Task<FrameSnapshot> ClickWithRefreshAsync(FrameSnapshot current, ClientPoint target, bool allowRetryOnInvalidation)
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (!NavigationSession.Fresh(current) || !context.Execution.IsObservationCurrent(current))
                        current = await ReadFreshMapFrameAsync(context, current, token);
                    try
                    {
                        await context.Input.ClickAsync(current, target, token);
                        return current;
                    }
                    catch (ObservationInvalidatedException) when (allowRetryOnInvalidation && attempt == 0)
                    {
                        current = await ReadFreshMapFrameAsync(context, current, token);
                    }
                }
                throw new ObservationInvalidatedException();
            }

            async Task<(FrameSnapshot Frame, PinPanelDecision Decision)> PollPinPanelAsync(FrameSnapshot afterClick, int maxWaitMs)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                var started = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                FrameSnapshot observed = afterClick;
                PinPanelDecision decision = new(PinPanelAction.None, null, "未识别到右侧面板文字");
                while (true)
                {
                    observed = await ReadFreshMapFrameAsync(context, observed, token);
                    if (observed.Width >= PinPanelOcrRegion.X + PinPanelOcrRegion.Width
                        && observed.Height >= PinPanelOcrRegion.Y + PinPanelOcrRegion.Height)
                    {
                        var texts = await recognizer.ReadMapTextAsync(observed, PinPanelOcrRegion, token);
                        decision = AnalyzePinPanel(texts);
                        if (decision.Action != PinPanelAction.None) return (observed, decision);
                    }
                    if ((System.Diagnostics.Stopwatch.GetElapsedTime(0) - started).TotalMilliseconds >= maxWaitMs - 180)
                        return (observed, decision);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
                }
            }

            foreach (var (dx, dy) in AutoPinOffsets)
            {
                token.ThrowIfCancellationRequested();
                var candidate = new ClientPoint(Math.Clamp(basePoint.X + dx, 260, 1340), Math.Clamp(basePoint.Y + dy, 180, 860));
                if (needFreshFrame)
                {
                    frame = await ReadFreshMapFrameAsync(context, frame, token);
                    needFreshFrame = false;
                }
                frame = await ClickWithRefreshAsync(frame, candidate, allowRetryOnInvalidation: true);
                var (afterFrame, decision) = await PollPinPanelAsync(frame, maxWaitMs: 900);
                frame = afterFrame;
                lastAfterFrame = afterFrame;
                lastAction = decision.Action;

                if (decision.Action == PinPanelAction.Confirm && decision.ClickPoint is { } confirmPoint)
                {
                    var clickFrame = afterFrame;
                    if (decision.IconPoint is { } kiboIcon)
                    {
                        clickFrame = await ClickWithRefreshAsync(clickFrame, kiboIcon, allowRetryOnInvalidation: true);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
                        // Re-read panel & button coordinates after selecting the Kibo icon; never reuse pre-icon button boxes.
                        var recheckFrame = await ReadFreshMapFrameAsync(context, clickFrame, token);
                        var recheckTexts = await recognizer.ReadMapTextAsync(recheckFrame, PinPanelOcrRegion, token);
                        var recheck = AnalyzePinPanel(recheckTexts);
                        if (recheck.Action != PinPanelAction.Confirm || recheck.ClickPoint is not { } verifiedCreate)
                        {
                            context.Log($"选择奇波图标后标点面板状态变化（{recheck.Reason}），取消本次创建以防误点");
                            await PressEscapeSafeAsync(context, recheckFrame, token);
                            return;
                        }
                        clickFrame = recheckFrame;
                        confirmPoint = verifiedCreate;
                    }

                    // Send "创建" AT MOST ONCE. If pre-send invalidation happens (e.g. 1200ms minimum click interval),
                    // re-verify the panel on a fresh frame before sending, never blindly clicking stale coordinates.
                    var needsRecheck = false;
                    for (var createAttempt = 0; createAttempt < 2 && !createSent; createAttempt++)
                    {
                        if (needsRecheck || !NavigationSession.Fresh(clickFrame) || !context.Execution.IsObservationCurrent(clickFrame))
                        {
                            clickFrame = await ReadFreshMapFrameAsync(context, clickFrame, token);
                            var freshTexts = await recognizer.ReadMapTextAsync(clickFrame, PinPanelOcrRegion, token);
                            var freshDecision = AnalyzePinPanel(freshTexts);
                            if (freshDecision.Action != PinPanelAction.Confirm || freshDecision.ClickPoint is not { } freshPoint)
                            {
                                context.Log($"发送创建前标点面板已变化（{freshDecision.Reason}），停止点击");
                                return;
                            }
                            confirmPoint = freshPoint;
                            needsRecheck = false;
                        }
                        try
                        {
                            await context.Input.ClickAsync(clickFrame, confirmPoint, token);
                            createSent = true;
                        }
                        catch (ObservationInvalidatedException) when (createAttempt == 0)
                        {
                            needsRecheck = true;
                        }
                    }

                    if (!createSent)
                    {
                        context.Log("未能取得有效画面发送创建标点，跳过本次标点");
                        return;
                    }

                    // Verify the pin creation panel closes cleanly; never re-click "创建".
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
                    var closed = false;
                    var verifyFrame = clickFrame;
                    for (var check = 0; check < 3; check++)
                    {
                        verifyFrame = await ReadFreshMapFrameAsync(context, verifyFrame, token);
                        var postTexts = await recognizer.ReadMapTextAsync(verifyFrame, PinPanelOcrRegion, token);
                        if (AnalyzePinPanel(postTexts).Action != PinPanelAction.Confirm)
                        {
                            closed = true;
                            break;
                        }
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                    }
                    context.Log(closed
                        ? "已在特殊奇波位置自动创建奇波地图标记（抓完后在地图取消标记即可）"
                        : "已发送创建奇波地图标记，面板关闭未完全确认（不重复创建）");
                    return;
                }
                if (decision.Action == PinPanelAction.LimitReached)
                {
                    context.Log($"游戏内地图自定义标记已达上限（{decision.Reason}），跳过自动标点");
                    await PressEscapeSafeAsync(context, afterFrame, token);
                    return;
                }
                if (decision.Action == PinPanelAction.AbortForbidden)
                {
                    context.Log($"地图点击命中非创建面板（{decision.Reason}），已取消并换偏移重试");
                    await PressEscapeSafeAsync(context, afterFrame, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                    needFreshFrame = true;
                }
            }

            if (lastAction == PinPanelAction.None && lastAfterFrame is not null)
            {
                // Cloud Vision AI fallback: only invoked when local OCR failed to identify the pin creation panel.
                if (CloudVisionAdvisor.Shared.IsAvailable(context))
                {
                    var aiAdvice = await CloudVisionAdvisor.Shared.AdviseMapPinPanelAsync(lastAfterFrame, token, context);
                    if (aiAdvice is { Panel: "pin_create", CreateButton: { } aiCreate })
                    {
                        context.Log($"OCR 未识别标点按钮，启用 AI 视觉兜底（{aiAdvice.ModelUsed}）：{aiAdvice.Reason}");
                        var aiFrame = lastAfterFrame;
                        var aiIcon = aiAdvice.KiboIcon ?? KiboPinIconPoint;
                        aiFrame = await ClickWithRefreshAsync(aiFrame, aiIcon, allowRetryOnInvalidation: true);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
                        var aiNeedsRecheck = false;
                        for (var createAttempt = 0; createAttempt < 2 && !createSent; createAttempt++)
                        {
                            if (aiNeedsRecheck || !NavigationSession.Fresh(aiFrame) || !context.Execution.IsObservationCurrent(aiFrame))
                            {
                                aiFrame = await ReadFreshMapFrameAsync(context, aiFrame, token);
                                var recheck = await CloudVisionAdvisor.Shared.AdviseMapPinPanelAsync(aiFrame, token, context);
                                if (recheck is not { Panel: "pin_create", CreateButton: { } verifiedCreate })
                                {
                                    context.Log($"AI 视觉复核发现标点面板已变化（{recheck?.Reason ?? "无响应"}），停止点击");
                                    await PressEscapeSafeAsync(context, aiFrame, token);
                                    return;
                                }
                                aiCreate = verifiedCreate;
                                aiNeedsRecheck = false;
                            }
                            try
                            {
                                await context.Input.ClickAsync(aiFrame, aiCreate, token);
                                createSent = true;
                            }
                            catch (ObservationInvalidatedException) when (createAttempt == 0)
                            {
                                aiNeedsRecheck = true;
                            }
                        }
                        if (createSent)
                        {
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token);
                            context.Log($"已通过 AI 视觉兜底在特殊奇波位置创建奇波地图标记（{aiAdvice.ModelUsed}）");
                            return;
                        }
                    }
                    else if (aiAdvice is { Panel: "limit_reached" })
                    {
                        context.Log($"AI 视觉确认地图标记已达上限（{aiAdvice.Reason}），跳过自动标点");
                        await PressEscapeSafeAsync(context, lastAfterFrame, token);
                        return;
                    }
                    else if (aiAdvice is { Panel: "teleport" or "existing_pin" })
                    {
                        context.Log($"AI 视觉确认命中非创建面板（{aiAdvice.Panel}：{aiAdvice.Reason}），取消本次自动标点");
                        await PressEscapeSafeAsync(context, lastAfterFrame, token);
                        return;
                    }
                }

                if (Interlocked.Exchange(ref _savedAutoPinDiag, 1) == 0 && SaveAutoPinDiagnostic(lastAfterFrame))
                    context.Log("已尝试在地图标点但未检测到确认按钮（已保存诊断截图 auto-pin-diag.png，不影响继续扫图）");
                else
                    context.Log("已尝试在地图标点但未检测到确认按钮（不影响继续扫图）");
                await PressEscapeSafeAsync(context, lastAfterFrame, token);
            }
            else if (lastAction == PinPanelAction.AbortForbidden)
            {
                context.Log("地图标点周边均命中传送/详情节点，跳过本次自动标点");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            context.Log(createSent
                ? $"已发送创建地图标记，后续复核未完成（不重复创建）：{ex.Message}"
                : $"地图自动标点未完成（不影响继续扫图）：{ex.Message}");
        }
    }

    private static async Task PressEscapeSafeAsync(TaskContext context, FrameSnapshot current, CancellationToken token)
    {
        var escFrame = NavigationSession.Fresh(current) && context.Execution.IsObservationCurrent(current)
            ? current : await ReadFreshMapFrameAsync(context, current, token);
        await context.Input.PressKeyAsync(escFrame, GameKey.Escape, token);
    }

    private static async Task<FrameSnapshot> ReadFreshMapFrameAsync(TaskContext context, FrameSnapshot previous, CancellationToken token)
    {
        using var waitBudget = context.Execution.CreateDeadline(token);
        waitBudget.CancelAfter(TimeSpan.FromSeconds(3));
        var since = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        if (since < previous.SystemTimestamp) since = previous.SystemTimestamp;
        var fresh = await context.Frames.ReadForInputCheckAsync(since, waitBudget.Token)
            ?? await context.Frames.ReadAfterAsync(since, waitBudget.Token);
        return fresh ?? throw new InputUnavailableException("读取地图新帧超时");
    }

    private bool SaveAutoPinDiagnostic(FrameSnapshot frame)
    {
        try
        {
            var folder = Path.Combine(_root, "特殊标记");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "auto-pin-diag.png");
            var temp = path + ".tmp";
            try
            {
                File.WriteAllBytes(temp, Encode(frame));
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal async Task CapturePendingMapAsync(TaskContext context, NavigationSession session,
        INavigationRecognizer recognizer, string mapId, IReadOnlyList<Pending> saved, CancellationToken token,
        bool autoPinOnMap = false)
    {
        if (saved.Count == 0) return;
        token.ThrowIfCancellationRequested();
        var generation = context.Execution.Generation;
        NavigationObservation world;
        try
        {
            world = await session.WaitAsync(o => o.Page == NavigationPage.World, "标记后确认大世界", token,
                4, 0, NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
        }
        catch (NavigationWaitTimeoutException)
        {
            context.Log("未确认大世界，仅保留特殊奇波现场截图");
            return;
        }
        if (generation != context.Execution.Generation || !saved.Any(entry => entry.Matches(context, world.Frame)))
        {
            context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
            return;
        }

        bool SamePage(NavigationObservation o) => world.Frame.SameViewport(o.Frame) && generation == context.Execution.Generation;
        bool Map(NavigationObservation o) => SamePage(o) && o.DisplayedMapId == mapId
            && o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail;
        bool MapOrOther(NavigationObservation o) => SamePage(o)
            && o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OtherMap;
        await session.ActAsync(world, o => SamePage(o) && o.Page == NavigationPage.World,
            (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开特殊奇波标记地图", token,
            NavigationStability.Page, observeForInput: session.WorldPageReader);
        var page = await session.WaitAsync(Map, "等待特殊奇波标记地图稳定", token, 7,
            RouteTask.SpecialKiboMapSettle.TotalMilliseconds, NavigationStability.Page,
            observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
        SavePendingMaps(context, saved, page.Frame, token);
        if (autoPinOnMap)
        {
            await TryAutoPinOnMapAsync(context, session, recognizer, page, token);
            var afterPin = System.Diagnostics.Stopwatch.GetElapsedTime(0);
            page = await session.WaitAsync(o => SamePage(o) && (o.Page == NavigationPage.World || MapOrOther(o)),
                "标点后确认当前页面", token, 4, 200, NavigationStability.Page, observationOnly: true,
                requestFreshFrame: true, observe: recognizer.ObserveMapAnchorAsync, capturedAfter: afterPin);
            if (page.Page == NavigationPage.World) return;
        }

        // The retained detail or pin panel, if present, closes before the map itself.
        var maxEscapes = autoPinOnMap ? 3 : 2;
        for (var i = 0; i < maxEscapes; i++)
        {
            var source = page.Page;
            await session.ActAsync(page, o => (autoPinOnMap ? MapOrOther(o) : Map(o)) && o.Page == source,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭特殊奇波标记地图", token,
                NavigationStability.Page, observeForInput: recognizer.ObserveTeleportAsync);
            TimeSpan? afterEscape = null;
            if (autoPinOnMap)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
                afterEscape = System.Diagnostics.Stopwatch.GetElapsedTime(0);
            }
            page = await session.WaitAsync(o => SamePage(o) && (o.Page == NavigationPage.World ||
                (autoPinOnMap ? MapOrOther(o) : source == NavigationPage.TeleportDetail && o.Page == NavigationPage.LocalMap && Map(o))),
                "确认标记后返回大世界", token, 4, 300, NavigationStability.Page, observationOnly: true,
                requestFreshFrame: autoPinOnMap,
                observe: !autoPinOnMap && source == NavigationPage.LocalMap ? recognizer.ObserveWorldPageAsync : recognizer.ObserveMapAnchorAsync,
                capturedAfter: afterEscape);
            if (page.Page == NavigationPage.World) return;
        }
        throw new NavigationException("未确认特殊奇波标记地图已关闭。");
    }

    private static string Reserve(string folder, string kind)
    {
        // Both a resumed route and another assistant using this log directory share the daily counter.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant() + kind)));
        using var mutex = new Mutex(false, @"Local\AzurAssistant.Marker." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("标记截图目录正忙"); }
        catch (AbandonedMutexException) { /* The previous writer exited. The counter is replaced atomically. */ }
        try
        {
            var counter = Path.Combine(folder, kind + ".seq");
            var last = File.Exists(counter) && int.TryParse(File.ReadAllText(counter), out var value) ? Math.Max(0,value) : 0;
            string stem;
            do { stem = kind + Ordinal(checked(++last)); }
            while (Directory.EnumerateFiles(folder, stem + "*.png").Any(p =>
                Path.GetFileName(p).Length > stem.Length && char.IsAsciiDigit(Path.GetFileName(p)[stem.Length])));
            var temp = counter + ".tmp";
            File.WriteAllText(temp, last.ToString(CultureInfo.InvariantCulture));
            File.Move(temp, counter, overwrite: true);
            return stem;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static string Ordinal(int n)
    {
        const string digits = "零一二三四五六七八九";
        if (n < 10) return digits[n].ToString();
        var (value, unit) = n >= 100000000 ? (100000000, "亿") : n >= 10000 ? (10000, "万")
            : n >= 1000 ? (1000, "千") : n >= 100 ? (100, "百") : (10, "十");
        var remainder = n % value;
        var left = n is >= 10 and < 20 ? unit : Ordinal(n / value) + unit;
        if (remainder == 0) return left;
        var right = remainder is >= 10 and < 20 ? "一" + Ordinal(remainder) : Ordinal(remainder);
        return left + (remainder < value / 10 ? "零" : "") + right;
    }

    private static byte[] Encode(FrameSnapshot frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels.ToArray(), frame.Stride);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void SaveImage(byte[] image, string folder, string stem, DateTimeOffset time, bool isMap)
    {
        var path = Path.Combine(folder, stem + time.ToString("HH-mm-ss", CultureInfo.InvariantCulture) + ".png");
        if (isMap && File.Exists(path)) path = Path.ChangeExtension(path, null) + "-地图.png";
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, image);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose() { try { _reading?.GetAwaiter().GetResult(); } finally { _reader.Dispose(); } }
}

/// <summary>Samples gameplay independently of localization and reports a confirmed match to the route owner.</summary>
internal sealed class RouteKiboMonitor(TaskContext context, Func<FrameSnapshot, bool> worldHud, Action<RouteMarkerFound> onFound)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(450);
    internal RouteMarkers.Counter Counter { get; } = new(TimeSpan.FromSeconds(10));
    // In screenshot-only mode normal travel owns the observation so it can also capture the map.
    internal volatile bool NavigationCapturesMap;

    internal async Task RunAsync(CancellationToken token)
    {
        using var reader = new WorldMarkerReader(false, true);
        var after = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        var generation = context.Execution.Generation;
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(token);
                if (!NavigationCapturesMap)
                {
                    var frame = await context.Frames.ReadAfterAsync(after, token);
                    after = frame.SystemTimestamp;
                    var current = context.Execution.Generation;
                    if (!NavigationCapturesMap && NavigationSession.Fresh(frame) && context.Execution.IsObservationCurrent(frame)
                        && worldHud(frame))
                    {
                        var result = reader.Count(frame).Kibo;
                        token.ThrowIfCancellationRequested();
                        if (current == context.Execution.Generation && !NavigationCapturesMap)
                        {
                            if (Counter.Observe(result, after, current != generation))
                                onFound(new RouteMarkerFound(new NavigationObservation(frame, NavigationPage.World), frame, false, true));
                            generation = current;
                        }
                    }
                }
                await context.Execution.DelayAsync(Interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
