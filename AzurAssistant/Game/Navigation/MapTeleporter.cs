using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

/// <summary>Selects a map, moves its viewport, verifies the named detail and validates the destination.</summary>
public sealed class MapTeleporter(TaskContext context, INavigationRecognizer recognizer, NavigationSession session)
{
    private Task<NavigationObservation> WaitAsync(Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = 12, double stableMilliseconds = 500,
        NavigationStability stability = NavigationStability.Target, bool requestFreshFrame = false,
        Func<NavigationObservation, bool>? acceptImmediately = null) =>
        session.WaitAsync(accept, step, token, timeoutSeconds, stableMilliseconds, stability, teleportOnly: true, observationOnly: true,
            requestFreshFrame: requestFreshFrame, acceptImmediately: acceptImmediately);

    private Task ActAsync(NavigationObservation source, Func<NavigationObservation, bool> accept,
        Func<NavigationObservation, CancellationToken, Task> action, string step, CancellationToken token,
        NavigationStability stability = NavigationStability.Target) =>
        session.ActAsync(source, accept, action, step, token, stability, teleportOnly: true, stableMilliseconds: 500);

    public async Task RunAsync(string mapId, string teleportId, CancellationToken token, bool previouslyIssued = false, Action? issued = null)
    {
        var map = recognizer.Maps.Single(m => m.Id == mapId);
        var target = map.Teleports.Single(t => t.Id == teleportId);
        if (target.UsesHomePortal)
        {
            await EnterHomeAsync(token, previouslyIssued, issued);
            recognizer.BeginLocalization();
            return;
        }
        var destination = recognizer.Maps.Single(m => m.Id == target.ArrivalMapId);
        recognizer.SelectTeleport(mapId, teleportId);
        string? Displayed(NavigationObservation o) => o.DisplayedMapId ?? o.Position?.MapId
            ?? (recognizer.Maps.Count == 1 && o.Page != NavigationPage.WorldMap ? recognizer.Layout.MapId : null);
        var current = await WaitAsync(o => o.Page != NavigationPage.Unknown, "确认传送起点", token,
            recognizer.StartConfirmTimeout?.TotalSeconds ?? 12, stability: NavigationStability.Target);
        if (previouslyIssued && !(current.Page == NavigationPage.TeleportDetail &&
            Displayed(current) == mapId && current.SelectedName == target.Name && current.TeleportButton is not null))
        {
            await ConfirmLandingAsync(target, destination, map, token);
            return;
        }
        if (current.Page == NavigationPage.MainMenu) current = await session.EnsureWorldAsync(token);
        var escapedLocalMap = false;
        var retriedWorldMapOpen = false;
        for (var transition = 0; transition < 6; transition++)
        {
            if (Displayed(current) == mapId && current.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices) break;
            var openingFromWorld = current.Page == NavigationPage.World;
            var previousMap = Displayed(current);
            var previousReg = current.Registration;
            var expectWorldMap = false;
            var expectEscapedLocalMap = false;
            var expectedLocalMap = previousMap;
            if (openingFromWorld)
            {
                await session.ActAsync(current, o => o.Page == NavigationPage.World,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开当前地图", token,
                    stability: NavigationStability.Page, stableMilliseconds: context.SmoothHumanizedMode ? 220 : 500, observeForInput: recognizer.ObserveWorldPageAsync);
            }
            else if (current.Page == NavigationPage.WorldMap)
            {
                expectedLocalMap = mapId;
                if (current.WorldRegion is null)
                    current = await WaitAsync(o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                        $"等待世界地图上的{map.Name}入口", token, requestFreshFrame: context.SmoothHumanizedMode);
                await ActAsync(current, o => o.Page == NavigationPage.WorldMap && o.WorldRegion is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldRegion!.Value, ct), "切换至" + map.Name, token);
            }
            else if (current.WorldMapButton is not null)
            {
                expectWorldMap = true;
                await ActAsync(current, o => o.WorldMapButton is not null,
                    (o, ct) => context.Input.ClickAsync(o.Frame, o.WorldMapButton!.Value, ct), "打开世界地图", token);
            }
            else if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
            {
                await ActAsync(current, o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                    (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭原目标详情", token);
            }
            else if (current.Page is NavigationPage.LocalMap or NavigationPage.OtherMap && !escapedLocalMap)
            {
                escapedLocalMap = true;
                expectEscapedLocalMap = true;
                var sourcePage = current.Page;
                context.Log("当前地图未识别到世界地图切换入口，按 Escape 退出或关闭浮层后重试");
                await ActAsync(current, o => o.Page == sourcePage,
                    (o, ct) => o.WorldMapButton is not null ? Task.CompletedTask : context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct),
                    "重置当前地图页面", token, stability: NavigationStability.Page);
            }
            else throw new NavigationException("当前页面没有可确认的地图切换入口。");
            // A changed page alone can be an unfinished transition. Require the requested destination state.
            // If clicking WorldMapButton stays completely static on the same LocalMap for 2.5s under smooth mode,
            // fall out early once for a controlled retry instead of burning the full 12s wait.
            TimeSpan? staticLocalSince = null;
            bool StaticWorldMapNoResponse(NavigationObservation o)
            {
                if (!expectWorldMap || !context.SmoothHumanizedMode || retriedWorldMapOpen) return false;
                var sameStatic = o.Page == NavigationPage.LocalMap
                    && Displayed(o) == previousMap
                    && o.WorldMapButton is not null
                    && (previousReg is null || o.Registration is null || MapDragPlanner.Displacement(previousReg, o.Registration) < 4);
                if (!sameStatic)
                {
                    staticLocalSince = null;
                    return false;
                }
                staticLocalSince ??= o.Frame.SystemTimestamp;
                return o.Frame.SystemTimestamp - staticLocalSince.Value >= TimeSpan.FromSeconds(2.5);
            }
            current = await WaitAsync(o => expectWorldMap
                    ? o.Page == NavigationPage.WorldMap && o.WorldRegion is not null
                    : expectEscapedLocalMap
                      ? o.Page == NavigationPage.World
                        || o.Page == NavigationPage.WorldMap
                        || (o.Page is NavigationPage.LocalMap or NavigationPage.OtherMap) && o.WorldMapButton is not null
                        || (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices) && Displayed(o) == mapId
                      : current.Page == NavigationPage.World && o.Page == NavigationPage.OtherMap && o.WorldMapButton is not null
                        || (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail or NavigationPage.OverlapChoices)
                          && Displayed(o) is { } shown && (expectedLocalMap is null || shown == expectedLocalMap),
                expectWorldMap ? $"等待世界地图上的{map.Name}入口"
                    : expectEscapedLocalMap ? "等待返回大世界或恢复地图入口"
                    : "确认地图切换结果",
                token, stability: expectEscapedLocalMap ? NavigationStability.Page : NavigationStability.Target,
                requestFreshFrame: context.SmoothHumanizedMode,
                acceptImmediately: StaticWorldMapNoResponse);
            if (expectWorldMap && current.Page != NavigationPage.WorldMap)
            {
                retriedWorldMapOpen = true;
                context.Log("点击世界地图入口后 2.5 秒画面未变化，重新尝试切换世界地图");
                continue;
            }
            // Only this stable frame precedes both the region switch and the first pan.
            if (openingFromWorld) session.ObserveDepartureMap?.Invoke(current.Frame);
        }
        if (Displayed(current) != mapId) throw new NavigationException("未进入指定地图，已停止。");
        if (current.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices && current.SelectedName != target.Name)
        {
            await ActAsync(current, o => Displayed(o) == mapId && o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭其他目标详情", token);
            current = await WaitAsync(o => o.Page == NavigationPage.LocalMap && Displayed(o) == mapId,
                "返回指定地图", token, stability: NavigationStability.Target);
        }
        current = await FindTargetAsync(current, target, o => Displayed(o) == mapId, token);
        if (current.Page == NavigationPage.LocalMap)
        {
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && Displayed(o) == mapId && o.TeleportIcon is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportIcon!.Value, ct), "选择" + target.Name, token);
            current = await WaitAsync(o => o.Page is NavigationPage.TeleportDetail or NavigationPage.OverlapChoices,
                "等待目标详情或重叠列表", token, stability: NavigationStability.Target);
        }
        if (current.Page == NavigationPage.OverlapChoices)
        {
            if (current.SelectedName != target.Name || current.OverlapChoice is null)
                throw new WaypointStuckException("重叠列表中未确认指定传送点名称。", isTeleport: true);
            await ActAsync(current, o => o.Page == NavigationPage.OverlapChoices && o.SelectedName == target.Name && o.OverlapChoice is not null,
                (o, ct) => context.Input.ClickAsync(o.Frame, o.OverlapChoice!.Value, ct), "选择重叠目标", token);
            current = await WaitAsync(o => o.Page == NavigationPage.TeleportDetail, "确认传送详情", token,
                stability: NavigationStability.Target);
        }
        if (current.Page != NavigationPage.TeleportDetail || Displayed(current) != mapId || current.SelectedName != target.Name || current.TeleportButton is null)
            throw new WaypointStuckException("详情页未确认指定传送点，未点击传送。", isTeleport: true);
        context.Log("已确认" + target.Name + "，执行一次传送");
        await ActAsync(current, o => o.Page == NavigationPage.TeleportDetail && Displayed(o) == mapId && o.SelectedName == target.Name && o.TeleportButton is not null,
            (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportButton!.Value, ct), "传送", token);
        issued?.Invoke();
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1), token);
        await ConfirmLandingAsync(target, destination, map, token);
    }

    private async Task EnterHomeAsync(CancellationToken token, bool previouslyIssued, Action? issued)
    {
        var timing = DailyUiTiming.Default;
        bool Outside(NavigationObservation o) => o.Page == NavigationPage.World && !o.IsInHome;
        bool Inside(NavigationObservation o) => o.Page == NavigationPage.World && o.IsInHome;
        bool Prompt(NavigationObservation o) => o.Page == NavigationPage.HomeConfirmation && o.TeleportButton is not null;
        Task<NavigationObservation> Read(Func<NavigationObservation, bool> accept, string step, double seconds = 12) =>
            session.WaitAsync(accept, step, token, seconds, timing.StableDuration.TotalMilliseconds,
                observationOnly: true, observe: recognizer.ObserveHomePortalAsync);
        Task SendKey(NavigationObservation source, Func<NavigationObservation, bool> accept, GameKey key, string step) =>
            session.ActAsync(source, accept, (o, ct) => context.Input.PressKeyAsync(o.Frame, key, ct), step, token,
                NavigationStability.Page, observeForInput: recognizer.ObserveHomePortalAsync);

        if (!previouslyIssued)
        {
            var current = await Read(o => o.Page != NavigationPage.Unknown, "确认家园传送起点");
            for (var i = 0; i < 3 && current.Page is NavigationPage.MainMenu or NavigationPage.LocalMap or NavigationPage.WorldMap; i++)
            {
                var previous = current.Page;
                await SendKey(current, o => o.Page == previous, GameKey.Escape, "返回游戏场景");
                await context.Execution.DelayAsync(timing.ActionSettle, token);
                current = await Read(o => o.Page != NavigationPage.Unknown && o.Page != previous, "确认游戏场景已恢复");
            }
            if (Inside(current))
            {
                context.Log("角色已在家园");
                return;
            }
            if (Outside(current))
            {
                await SendKey(current, Outside, GameKey.HomePortal, "按 H 进入家园");
                await context.Execution.DelayAsync(timing.ActionSettle, token);
                current = await Read(Prompt, "确认进入家园弹窗");
            }
            if (!Prompt(current)) throw new NavigationException("未确认进入家园提示，停止家园传送。");
            await session.ActAsync(current, Prompt, (o, ct) => context.Input.ClickAsync(o.Frame, o.TeleportButton!.Value, ct),
                "确认进入家园", token, observeForInput: recognizer.ObserveHomePortalAsync);
            issued?.Invoke();
            await context.Execution.DelayAsync(timing.ActionSettle, token);
        }
        await Read(Inside, "确认已进入家园", recognizer.TeleportArrivalTimeout?.TotalSeconds ?? 60);
        context.Log("已传送到家园");
    }

    private async Task ConfirmLandingAsync(NavigationTeleport target, NavigationMap destination, NavigationMap map, CancellationToken token)
    {
        var landing = target.LandingX is { } lx && target.LandingY is { } ly ? destination.Position(lx, ly)
            : target.ArrivalMapId == map.Id ? map.Position(target.X, target.Y) : null;
        recognizer.BeginLocalization(landing);
        try
        {
            var arrived = await WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p && destination.Contains(p)
                && (landing is null || p.DistanceTo(landing) <= target.ArrivalRadius), "验证传送后地图与落点", token,
                recognizer.TeleportArrivalTimeout?.TotalSeconds ?? 60, context.SmoothHumanizedMode ? 240 : 700,
                NavigationStability.Stationary);
            context.Log($"传送到达 {destination.Name} ({arrived.Position!.X:F1}, {arrived.Position.Y:F1})");
        }
        finally { recognizer.FinishLanding(); }
    }

    private async Task<NavigationObservation> FindTargetAsync(NavigationObservation current, NavigationTeleport target,
        Func<NavigationObservation, bool> correctMap, CancellationToken token)
    {
        // Count only active time, across all successful drags and alternate starts. Progress never renews the deadline.
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try { return await DragToTargetAsync(current, target, correctMap, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.Token.IsCancellationRequested)
        { throw new WaypointStuckException($"寻找{target.Name}已用满3分钟，尚未确认目标图标；已停止拖动。", isTeleport: true); }
        catch (NavigationException ex) when (ex is not WaypointStuckException)
        { throw new WaypointStuckException(ex.Message, isTeleport: true); }
    }

    private async Task<NavigationObservation> DragToTargetAsync(NavigationObservation current, NavigationTeleport target,
        Func<NavigationObservation, bool> correctMap, CancellationToken token)
    {
        var origin = 0;
        var originsTried = 1;
        var unmoved = 0;
        var originFailures = new int[MapDragPlanner.OriginCount];
        var noProgress = 0;
        for (var drag = 0; current.Page == NavigationPage.LocalMap && current.TeleportIcon is null; drag++)
        {
            if (current.Registration is not { } transform) throw new NavigationException("缺少当前地图坐标变换，不能拖动。");
            var gesture = MapDragPlanner.Plan(transform, target.X, target.Y, origin);
            if (gesture is null) throw new NavigationException("目标区域已居中，但未识别到目标传送图标；未按推算坐标盲点。" + current.Diagnostic);
            MapImageMatch? beforeDrag = null;
            var interruptedDrag = false;
            var generation = context.Execution.Generation;
            await ActAsync(current, o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                async (o, ct) =>
                {
                    var fresh = MapDragPlanner.Plan(o.Registration!, target.X, target.Y, origin)
                        ?? throw new NavigationException("拖动前目标位置已变化，请重新确认。");
                    beforeDrag = o.Registration;
                    context.Log($"寻找{target.Name}：第 {drag + 1} 次拖动，起点 {origin + 1} ({fresh.From.X},{fresh.From.Y}) → ({fresh.To.X},{fresh.To.Y})");
                    try { await context.Input.DragAsync(o.Frame, fresh.From, fresh.To, ct); }
                    catch (InterruptedDragException ex) when (ex.InnerException is InputUnavailableException
                        and not ForegroundLostException && !NavigationSession.Fresh(o.Frame, 1000))
                    {
                        // Some of the drag may already have moved the map. Re-register before planning another gesture.
                        ct.ThrowIfCancellationRequested();
                        interruptedDrag = true;
                        context.Log("地图拖动期间观察帧到期，鼠标已松开，重新确认实际视口");
                    }
                }, "向目标移动地图视口", token, NavigationStability.Registration);
            var useFastSettle = context.SmoothHumanizedMode && !interruptedDrag
                && generation == context.Execution.Generation && originFailures.All(c => c == 0);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(useFastSettle ? 80 : 300), token);
            current = await WaitAsync(o => o.Page == NavigationPage.LocalMap && correctMap(o) && o.Registration is not null,
                "拖动后重新定位地图", token,
                stableMilliseconds: useFastSettle ? 130 : 500,
                stability: NavigationStability.Registration,
                requestFreshFrame: useFastSettle);
            if (current.TeleportIcon is not null) break;
            if (generation != context.Execution.Generation)
            { unmoved = noProgress = 0; originsTried = 1; Array.Clear(originFailures); continue; }
            var displacement = MapDragPlanner.Displacement(beforeDrag!, current.Registration!);
            var remaining = MapDragPlanner.TargetDistance(current.Registration!, target.X, target.Y);
            var progress = MapDragPlanner.TargetDistance(beforeDrag!, target.X, target.Y) - remaining;
            context.Log($"拖动反馈：底图移动 {displacement:F1} 像素，接近目标 {progress:F1} 像素，目标距视口中心 {remaining:F1} 像素");
            if (displacement < 4)
            {
                if (interruptedDrag) continue;
                noProgress = 0;
                if (context.SmoothHumanizedMode)
                {
                    originFailures[origin]++;
                    if (originFailures.All(count => count >= 2))
                        throw new NavigationException("已尝试3个拖动起点（每处2次），地图仍未移动；可能已到边界或交互遮挡。");
                    var nextOrigin = (origin + 1) % MapDragPlanner.OriginCount;
                    for (var step = 0; step < MapDragPlanner.OriginCount; step++)
                    {
                        var candidate = (origin + 1 + step) % MapDragPlanner.OriginCount;
                        if (originFailures[candidate] < 2) { nextOrigin = candidate; break; }
                    }
                    origin = nextOrigin;
                    context.Log($"本次拖动后底图未移动，提前切换为起点 {origin + 1}，保持朝目标的拖动方向");
                }
                else
                {
                    if (++unmoved < 2) continue;
                    if (originsTried == MapDragPlanner.OriginCount)
                        throw new NavigationException("已尝试3个拖动起点（每处连续2次），地图仍未移动；可能已到边界或交互遮挡。");
                    origin = (origin + 1) % MapDragPlanner.OriginCount;
                    originsTried++;
                    unmoved = 0;
                    context.Log($"连续两次拖动后底图未移动，更换为起点 {origin + 1}，保持朝目标的拖动方向");
                }
            }
            else
            {
                unmoved = 0;
                originsTried = 1;
                Array.Clear(originFailures);
                noProgress = progress < 8 ? noProgress + 1 : 0;
                if (noProgress >= 2)
                    throw new NavigationException("底图已移动，但连续两次未接近目标；请检查地图边界或缩放状态。");
            }
        }
        return current;
    }
}

public static class MapDragPlanner
{
    private static readonly ClientPoint[] Origins = [new(760, 520), new(1040, 380), new(520, 680)];
    public static int OriginCount => Origins.Length;

    public static (ClientPoint From, ClientPoint To)? Plan(MapImageMatch transform, double x, double y, int origin = 0)
    {
        if (origin < 0 || origin >= OriginCount) throw new ArgumentOutOfRangeException(nameof(origin));
        var target = transform.Unproject(x, y);
        var dx = 760 - target.X; var dy = 520 - target.Y;
        if (Math.Abs(dx) < 55 && Math.Abs(dy) < 55) return null;
        // Keep fast 1060x650 stride on the primary origin, falling back to 640x420 on alternate origins
        // so diagonal drags never clamp all three retry origins onto the same pixel.
        var maxX = origin == 0 ? 1060 : 640;
        var maxY = origin == 0 ? 650 : 420;
        var factor = Math.Min(1, Math.Min(maxX / Math.Max(1, Math.Abs(dx)), maxY / Math.Max(1, Math.Abs(dy))));
        var shiftX = (int)Math.Round(dx * factor); var shiftY = (int)Math.Round(dy * factor);
        // Translate the entire gesture inside the map interior, preserving its direction and length.
        var from = new ClientPoint(Math.Clamp(Origins[origin].X, 120 - Math.Min(0, shiftX), 1420 - Math.Max(0, shiftX)),
            Math.Clamp(Origins[origin].Y, 170 - Math.Min(0, shiftY), 880 - Math.Max(0, shiftY)));
        return (from, new(from.X + shiftX, from.Y + shiftY));
    }

    public static double TargetDistance(MapImageMatch transform, double x, double y)
    {
        var target = transform.Unproject(x, y);
        return Math.Sqrt(Math.Pow(target.X - 760, 2) + Math.Pow(target.Y - 520, 2));
    }

    public static double Displacement(MapImageMatch before, MapImageMatch after)
    {
        var distance = 0d;
        foreach (var point in new[] { new ClientPoint(160, 180), new ClientPoint(1250, 180), new ClientPoint(760, 850) })
        {
            var reference = before.Project(point.X, point.Y);
            var moved = after.Unproject(reference.X, reference.Y);
            distance = Math.Max(distance, Math.Sqrt(Math.Pow(moved.X - point.X, 2) + Math.Pow(moved.Y - point.Y, 2)));
        }
        return distance;
    }
}
