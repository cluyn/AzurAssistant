using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

public sealed class RouteTask(INavigationRecognizer recognizer, RouteDefinition route,
    Action<NavigationStatus> report, IPickupRecognizer? pickup = null, bool autoPickup = false, int retryCount = 0, string? logDirectory = null, CombatTemplate? combat = null) : IGameTask
{
    internal const string SpecialKiboStopMessage = "已发现特殊奇波，任务已停止";
    internal static readonly TimeSpan SpecialKiboMapSettle = TimeSpan.FromMilliseconds(300);
    internal FlightTurnCalibration? FlightCalibration { get; init; }
    internal bool ScreenshotOnSpecialKibo { get; init; } = true;
    internal bool AutoPinOnSpecialKibo { get; init; }
    internal bool StopOnSpecialKibo { get; init; }
    internal bool SkipStuckWaypoint { get; init; } = true;
    internal RouteTraceRecording? Trace { get; init; }
    internal int TracePointOffset { get; init; }
    public string Id => "route-run";
    public string Name => "运行路线 · " + route.Name;
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await context.Execution.WaitAsync(token);
            try { return await RunOnceAsync(context, token); }
            catch (RouteCombatException ex) { return new(false, ex.Message); }
            catch (NavigationException ex) when (attempt < retryCount)
            {
                context.Log($"路线“{route.Name}”失败，将重新确认起点后重试（{attempt + 1}/{retryCount}）：{ex.Message}");
            }
            catch (NavigationException ex) { return new(false, ex.Message); }
        }
    }

    internal static bool CanBlendFlightLift(RouteDefinition route, int actionIndex, string defaultMapId)
    {
        if (actionIndex < 0 || actionIndex + 1 >= route.Points.Count) return false;
        var point = route.Points[actionIndex];
        if (point.Action is not { Kind: "ascend" or "descend", Seconds: > 0 and <= 2.5 }) return false;
        var next = route.Points[actionIndex + 1];
        return IsCoordinateWaypoint(next) && (point.Map?.Id ?? defaultMapId) == (next.Map?.Id ?? defaultMapId);
    }

    internal static bool CanFlowIntoNext(RouteDefinition route, int index, string defaultMapId, bool autoPickup, bool flying = false)
    {
        if (index < 0 || index + 1 >= route.Points.Count) return false;
        var current = route.Points[index];
        if (!IsCoordinateWaypoint(current)) return false;
        if (autoPickup && (!flying || PickupAllowlistCatalog.IsEggName(current.Name)))
            return false;
        var currentMap = current.Map?.Id ?? defaultMapId;
        var next = route.Points[index + 1];
        if (IsCoordinateWaypoint(next) && (next.Map?.Id ?? defaultMapId) == currentMap)
            return true;
        // Flying mounts can carry forward W seamlessly into a gentle <=2.5s mid-flight ascend/descend
        // followed by a coordinate waypoint on the same map, avoiding a full stop-and-reaccelerate penalty.
        return flying && CanBlendFlightLift(route, index + 1, defaultMapId)
            && (next.Map?.Id ?? defaultMapId) == currentMap;
    }

    internal static bool IsCoordinateWaypoint(RoutePoint point) => point.TeleportId is null && point.Action is null;

    internal static int FindNextTeleportIndex(RouteDefinition route, int fromIndex)
    {
        var start = Math.Max(0, fromIndex + 1);
        for (var i = start; i < route.Points.Count; i++)
            if (route.Points[i].TeleportId is not null) return i;
        return -1;
    }

    internal static TimeSpan DeadlineAfterMapFix(double distance, TimeSpan elapsed, TimeSpan expires, ref double bestDistance,
        double maxSeconds = 300)
    {
        if (!double.IsFinite(distance) || distance < 0 || distance > bestDistance - 6 || elapsed >= expires) return expires;
        var first = double.IsPositiveInfinity(bestDistance);
        bestDistance = distance;
        if (first) return expires;
        return TimeSpan.FromSeconds(Math.Max(expires.TotalSeconds, Math.Min(maxSeconds, elapsed.TotalSeconds + 45)));
    }

    private async Task<TaskResult> RunOnceAsync(TaskContext context, CancellationToken token)
    {
        var firstMap = route.Validate(recognizer.Maps);
        try { route.RequireRunnable(); }
        catch (System.IO.InvalidDataException ex) { return new(false, ex.Message); }
        Trace?.Break();
        var navigationContext = context;
        var hasFlyingMount = route.Points.Any(point => point.Action is { Kind: "mount", MountType: "flying" });
        TimeSpan? groundSwitchInterval = route.CharacterSwitchEnabled == true && route.CharacterSwitchSeconds is int switchSeconds and >= 1
            ? TimeSpan.FromSeconds(switchSeconds) : null;
        // Flying routes pulse 1s character switches to reset scan CD unless explicitly disabled on the route.
        TimeSpan? flyingSwitchInterval = (hasFlyingMount && route.CharacterSwitchEnabled != false)
            || route.CharacterSwitchEnabled == true
            ? RouteSwitchPulse.DefaultFlyingInterval : null;
        var switchGate = groundSwitchInterval is not null || flyingSwitchInterval is not null
            ? new RouteSwitchGate(context.Execution) : null;
        var watch = route.AutoCombat == true ? new RouteCombat(context, combat ?? CombatTemplates.Default, recognizer.HasTravelHud) : null;
        if (watch is not null) context = context with { Frames = watch };
        var tracingTeleport = false;
        NavigationObservation? latestWorldFix = null;
        NavigationSession CreateSession() => new(context, recognizer, ObserveStatus)
        {
            FlightCalibration = FlightCalibration,
            SuspendAmbientInput = switchGate is null ? null : switchGate.SuspendAsync,
            ObserveConfirmedPosition = Trace is null ? null : ObservePosition,
            LocalizationInterrupted = Trace is { } recording ? recording.Break : null
        };
        void ObserveStatus(NavigationObservation status)
        {
            if (StopOnSpecialKibo && route.MarkKibo == true && status is { Page: NavigationPage.World, Position: not null })
                Volatile.Write(ref latestWorldFix, status);
            report(new(status.Position, status.Frame.CapturedAt, status.Diagnostic, status.FacingDegrees));
        }
        void ObservePosition(MapPosition position)
        {
            if (tracingTeleport) Trace!.Break();
            Trace!.Observe(position);
        }
        async ValueTask<IDisposable?> SuspendSwitchAsync(CancellationToken cancellation)
            => switchGate is null ? null : await switchGate.SuspendAsync(cancellation);
        var session = CreateSession();
        using var pulseStop = switchGate is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var pulse = switchGate is null ? null : new RouteSwitchPulse(
            navigationContext,
            groundSwitchInterval,
            switchGate,
            recognizer.HasTravelHud,
            isFlying: () => Volatile.Read(ref session).Flying,
            flyingInterval: flyingSwitchInterval).RunAsync(pulseStop!.Token);
        var kiboStopped = false;
        var captureKiboMap = ScreenshotOnSpecialKibo || AutoPinOnSpecialKibo;
        var pendingScreenshots = route.MarkKibo == true && captureKiboMap && !StopOnSpecialKibo
            ? new RouteMarkers.PendingScreenshots() : null;
        MapPosition? kiboStopPosition = null;
        var kiboMonitor = route.MarkKibo == true && (StopOnSpecialKibo || captureKiboMap)
            ? new RouteKiboMonitor(navigationContext, recognizer.HasTravelHud, OnAmbientKibo) : null;
        using var markerStop = kiboMonitor is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        var markerWorker = kiboMonitor is null ? null : Task.Run(async () =>
        {
            try { await kiboMonitor.RunAsync(markerStop!.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (StopOnSpecialKibo && !markerStop!.IsCancellationRequested)
                    navigationContext.RequestStop("特殊奇波检测失败，已停止路线：" + ex.Message);
                else navigationContext.Log("特殊奇波检测失败：" + ex.Message);
            }
        });
        CoordinateMover? mover = null;
        try
        {
            if (autoPickup && pickup is null) throw new NavigationException("自动拾取能力未装配，路线未启动。");
            var collector = autoPickup ? new NavigationPickup(context, pickup!) : null;
            var hasEggWaypoints = autoPickup && route.Points.Any(p => IsCoordinateWaypoint(p) && PickupAllowlistCatalog.IsEggName(p.Name));
            var eggMarkerAsset = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions", "marker-egg.png");
            using var eggLocator = hasEggWaypoints && File.Exists(eggMarkerAsset) ? new WorldMarkerReader(eggs: true, kibo: false) : null;
            var pairedKibo = route.MarkKibo == true && !StopOnSpecialKibo;
            using var markers = route.MarkEggs == true || pairedKibo
                ? new RouteMarkers(route.MarkEggs == true, pairedKibo, logDirectory,
                    found => ReactToMarker(found, context, captureKiboMap, false, logDirectory, Trace, token),
                    kiboMonitor?.Counter) : null;
            var riding = new RouteMount(context, session);
            var activeMapId = firstMap.Id;
            var checkInitialRiding = true;
            var lastPointWasUncollectedEgg = false;
            MapPosition? finalArrival = null;
            RouteAction? activeMount = null;
            TimeSpan liftApplied = TimeSpan.Zero;
            var stepRetries = 0;
            var skippedPoints = 0;
            var consecutiveCoordSkips = 0;
            var teleportIssued = false;
            var mountSelected = false;
            var singleInputStarted = false;
            var checkLastBoundary = watch is not null;
            for (var index = 0; index < route.Points.Count || checkLastBoundary;)
            {
                try
                {
                    if (watch is not null)
                    {
                        if (index == route.Points.Count || route.Points[index].Action?.Kind != RouteDefinition.SweepAction)
                            await watch.CheckBoundaryAsync(token);
                        if (index == route.Points.Count) { checkLastBoundary = false; continue; }
                        var point = route.Points[index];
                        // Finish an already-issued teleport or mount transition before handing over.
                        watch.Watching = point.TeleportId is null && (point.Action is null || point.Action.Kind is "ascend" or "descend");
                    }
                    await RunPointAsync(index);
                    index++;
                    liftApplied = TimeSpan.Zero;
                    stepRetries = 0;
                    consecutiveCoordSkips = 0;
                    teleportIssued = mountSelected = singleInputStarted = false;
                    if (watch is not null) watch.Watching = false;
                    // Commit the step before using the map. A failed screenshot must not replay an action.
                    await CompleteScreenshotsAsync();
                }
                catch (RouteEncounter encounter) when (watch is not null)
                {
                    mover?.ReleaseCarriedHold();
                    Trace?.Break();
                    using var suspended = await SuspendSwitchAsync(token);
                    watch.Watching = false;
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    context.Log($"路线遇敌，停止移动并接管战斗：{route.Points[Math.Min(index, route.Points.Count - 1)].Name}");
                    try
                    {
                        if (activeMount is not null || riding.Riding(encounter.Frame))
                            await riding.DismountAsync(new(encounter.Frame, NavigationPage.World), token);
                        await watch.FightAsync(encounter.Frame, token);
                        Volatile.Write(ref session, CreateSession());
                        riding = new RouteMount(context, session);
                        finalArrival = null;
                        var location = await session.PrepareRouteAsync(token, activeMapId);
                        if (activeMount is not null && index < route.Points.Count)
                        {
                            await riding.ExecuteAsync(activeMount, activeMapId, token, location);
                            location = await session.PrepareRouteAsync(token, activeMapId);
                        }
                        mover?.ReleaseCarriedHold();
                        mover = new CoordinateMover(context, session, location, riding.OnFoot, autoPickup) { HoldToken = token };
                        context.Log($"已确认脱战并重新定位于 {location.Position}，继续路线");
                    }
                    catch (NavigationException ex)
                    { throw new RouteCombatException("路线战斗交接未能确认角色位置或骑乘状态：" + ex.Message); }
                }
                catch (Exception ex) when (index < route.Points.Count && !singleInputStarted && !token.IsCancellationRequested
                    && ex is not HomeTurnRecoveryException
                    && ex is NavigationException or InputUnavailableException or InterruptedDragException or OperationCanceledException)
                {
                    mover?.ReleaseCarriedHold();
                    Trace?.Break();
                    context.Input.ReleaseAll();
                    session.ObserveRouteWorld = null;
                    if (SkipStuckWaypoint)
                    {
                        var point = route.Points[index];
                        var reason = ex is OperationCanceledException ? "点位寻路超时" : ex.Message;
                        if (IsCoordinateWaypoint(point))
                        {
                            var skipImmediately = ex is WaypointStuckException or OperationCanceledException;
                            if (!skipImmediately && stepRetries < 1)
                            {
                                stepRetries++;
                                mover = null;
                                finalArrival = null;
                                context.Log($"第 {index + 1} 步尝试恢复（{stepRetries}/1）：{reason}");
                                await TryReturnToWorldAsync();
                                await context.Execution.WaitAsync(token);
                                continue;
                            }
                            if (ex is OperationCanceledException)
                                await TryReturnToWorldAsync();
                            skippedPoints++;
                            consecutiveCoordSkips++;
                            mover = null;
                            finalArrival = null;
                            stepRetries = 0;
                            liftApplied = TimeSpan.Zero;
                            if (consecutiveCoordSkips >= 3)
                            {
                                var nextTp = FindNextTeleportIndex(route, index);
                                if (nextTp >= 0)
                                {
                                    context.Log($"连续 3 个点位卡点，跳过当前区段并前往第 {nextTp + 1} 步传送点（{route.Points[nextTp].Name}）");
                                    skippedPoints += nextTp - index - 1;
                                    index = nextTp;
                                    consecutiveCoordSkips = 0;
                                    activeMount = null;
                                    teleportIssued = mountSelected = singleInputStarted = false;
                                    if (ExpectedMountBefore(nextTp) is null)
                                    {
                                        session.SetMount(false);
                                        checkInitialRiding = true;
                                    }
                                    await TryReturnToWorldAsync();
                                    await context.Execution.WaitAsync(token);
                                    continue;
                                }
                            }
                            context.Log($"第 {index + 1}/{route.Points.Count} 步寻路卡点，直接跳过并前往下一点：{reason}");
                            index++;
                            await context.Execution.WaitAsync(token);
                            continue;
                        }
                        if (point.TeleportId is not null)
                        {
                            var skipImmediately = ex is WaypointStuckException { IsTeleport: true };
                            if (!skipImmediately && stepRetries < 1)
                            {
                                stepRetries++;
                                mover = null;
                                finalArrival = null;
                                context.Log($"第 {index + 1} 步传送点（{point.Name}）尝试恢复（{stepRetries}/1）：{reason}");
                                await context.Execution.WaitAsync(token);
                                continue;
                            }
                            await TryReturnToWorldAsync();
                            var nextTp = FindNextTeleportIndex(route, index);
                            if (nextTp >= 0)
                            {
                                context.Log($"第 {index + 1} 步传送点（{point.Name}）受阻，跳过该传送区段并前往第 {nextTp + 1} 步（{route.Points[nextTp].Name}）：{reason}");
                                skippedPoints += nextTp - index;
                                index = nextTp;
                                stepRetries = 0;
                                teleportIssued = false;
                                mountSelected = false;
                                singleInputStarted = false;
                                liftApplied = TimeSpan.Zero;
                                mover = null;
                                finalArrival = null;
                                activeMount = null;
                                consecutiveCoordSkips = 0;
                                if (ExpectedMountBefore(nextTp) is null)
                                {
                                    session.SetMount(false);
                                    checkInitialRiding = true;
                                }
                                await context.Execution.WaitAsync(token);
                                continue;
                            }
                            if (index > 0)
                            {
                                context.Log($"第 {index + 1} 步传送点（{point.Name}）受阻且后续无可用传送点，结束剩余区段：{reason}");
                                skippedPoints += route.Points.Count - index;
                                checkLastBoundary = false;
                                break;
                            }
                            throw new NavigationException($"第 {index + 1} 步传送点（{point.Name}）受阻：{reason}");
                        }
                        if (point.Action?.Kind is "ascend" or "descend")
                        {
                            if (stepRetries >= 1)
                            {
                                context.Log($"第 {index + 1}/{route.Points.Count} 步升降操作受阻，直接跳过并前往下一点：{reason}");
                                skippedPoints++;
                                index++;
                                stepRetries = 0;
                                liftApplied = TimeSpan.Zero;
                                mover = null;
                                finalArrival = null;
                                await context.Execution.WaitAsync(token);
                                continue;
                            }
                            stepRetries++;
                            mover = null;
                            finalArrival = null;
                            context.Log($"第 {index + 1} 步升降操作尝试恢复（{stepRetries}/1）：{reason}");
                            await context.Execution.WaitAsync(token);
                            continue;
                        }
                    }
                    if (stepRetries >= 3)
                        throw new NavigationException($"第 {index + 1} 步恢复 3 次仍未完成：{ex.Message}");
                    stepRetries++;
                    mover = null;
                    finalArrival = null;
                    context.Log($"第 {index + 1} 步尝试恢复（{stepRetries}/3）：{ex.Message}");
                    await context.Execution.WaitAsync(token);
                }
                finally { if (watch is not null) watch.Watching = false; }
            }
            mover?.ReleaseCarriedHold();
            if (pendingScreenshots is not null)
            {
                // Drain a scene still being written at the final action or combat boundary.
                markerStop!.Cancel();
                await markerWorker!;
                await CompleteScreenshotsAsync();
            }
            return new(true, skippedPoints > 0
                ? $"路线“{route.Name}”已完成（共 {route.Points.Count} 步，跳过 {skippedPoints} 个卡点）"
                : $"路线“{route.Name}”的 {route.Points.Count} 个点位已完成");

            RouteAction? ExpectedMountBefore(int targetIndex)
            {
                RouteAction? expected = null;
                for (var k = 0; k < targetIndex; k++)
                {
                    var p = route.Points[k];
                    if (p.TeleportId is { } tid)
                    {
                        var owner = p.Map is { } om ? recognizer.Maps.Single(m => m.Id == om.Id) : firstMap;
                        if (owner.Teleports.Single(t => t.Id == tid).ArrivalMapId == "200000") expected = null;
                        continue;
                    }
                    if (p.Action?.Kind == "mount") expected = p.Action;
                    else if (p.Action?.Kind == "dismount") expected = null;
                }
                return expected;
            }

            async Task TryReturnToWorldAsync()
            {
                try
                {
                    for (var escape = 0; escape < 2; escape++)
                    {
                        var page = await session.WaitAsync(_ => true, "跳过卡点后检查页面", token,
                            timeoutSeconds: 2, stableMilliseconds: 0, stability: NavigationStability.Page,
                            observationOnly: true, requestFreshFrame: true, observe: recognizer.ObserveWorldPageAsync);
                        if (page.Page == NavigationPage.World) return;
                        await context.Input.PressKeyAsync(page.Frame, GameKey.Escape, token);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { /* best-effort page cleanup before next waypoint or teleport */ }
            }

            async Task CompleteScreenshotsAsync()
            {
                if (pendingScreenshots?.Take() is not { } saved) return;
                mover?.ReleaseCarriedHold();
                token.ThrowIfCancellationRequested();
                using var suspended = await SuspendSwitchAsync(token);
                context.Input.ReleaseAll();
                mover = null;
                finalArrival = null;
                await markers!.CapturePendingMapAsync(context, session, recognizer, activeMapId, saved, token,
                    autoPinOnMap: AutoPinOnSpecialKibo);
            }

            async Task RunPointAsync(int i)
            {
                var point = route.Points[i];
                session.RouteStep = $"{route.Name} {i + 1 + TracePointOffset}/{route.Points.Count + TracePointOffset}";
                Trace?.BeginPoint(i + 1 + TracePointOffset, point.TeleportId is not null);
                context.Log($"路线 {route.Name}：{i + 1}/{route.Points.Count}，{point.Name}");
                var map = point.Map is { } owner ? recognizer.Maps.Single(m => m.Id == owner.Id) : firstMap;
                session.ObserveRouteWorld = null;
                var canBlendLift = context.SmoothHumanizedMode && stepRetries == 0 && session.Flying
                    && mover is { HasCarriedHold: true } && pendingScreenshots?.HasPending != true
                    && CanBlendFlightLift(route, i, firstMap.Id);
                if (!canBlendLift && (point.Action is not null || point.TeleportId is not null)) mover?.ReleaseCarriedHold();
                if (point.Action?.Kind == RouteDefinition.SweepAction)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "索敌清怪前确认大世界",
                        token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    if (session.Mounted || riding.Riding(world.Frame)) await riding.DismountAsync(world, token);
                    Trace?.Break();
                    await new RouteEnemySweep(context, recognizer, watch!).RunAsync(token);
                    context.Log("已完成四个方向索敌，继续路线");
                    context.Log("已完成一圈索敌，继续路线");
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action?.Kind is "attack" or RouteDefinition.HeavyAttackAction or "switch" or "skill")
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    var isAttack = point.Action.Kind is "attack" or RouteDefinition.HeavyAttackAction;
                    var nextIsMount = i + 1 < route.Points.Count && route.Points[i + 1].Action?.Kind == "mount";
                    var preSettle = TimeSpan.FromMilliseconds(context.SmoothHumanizedMode ? 120 : 500);
                    // Allow attack recovery to finish before opening the mount wheel so post-attack mount doesn't stall for 8s.
                    var postSettle = TimeSpan.FromMilliseconds(context.SmoothHumanizedMode
                        ? (isAttack ? (nextIsMount ? 460 : 260) : 180)
                        : 500);
                    await context.Execution.DelayAsync(preSettle, token);
                    var world = await session.WaitAsync(o => o.Page == NavigationPage.World, "角色操作前确认大世界",
                        token, stableMilliseconds: 0, requestFreshFrame: true, observe: session.WorldPageReader);
                    if (point.Action.Kind == "switch")
                    {
                        var key = point.Action.Slot switch { 1 => GameKey.Slot1, 2 => GameKey.Slot2, 3 => GameKey.Slot3,
                            _ => throw new NavigationException("无效的队伍位置。") };
                        singleInputStarted = true;
                        await context.Input.PressKeyAsync(world.Frame, key, token);
                    }
                    else if (point.Action.Kind == "skill")
                    {
                        // Route validation already rejected an unknown key; keep the guard so a hand-edited file fails loudly.
                        var key = point.Action.SkillKey switch
                        {
                            "Q" => GameKey.Q, "E" => GameKey.E, "R" => GameKey.R,
                            _ => throw new NavigationException($"无效的技能按键：{point.Action.Key}。")
                        };
                        singleInputStarted = true;
                        await context.Input.PressKeyAsync(world.Frame, key, token);
                    }
                    else
                    {
                        var heavy = point.Action.Kind == RouteDefinition.HeavyAttackAction;
                        if (session.Mounted || riding.Riding(world.Frame))
                            throw new NavigationException(heavy ? "当前正在骑乘，无法执行重击。" : "当前正在骑乘，无法执行普攻。");
                        singleInputStarted = true;
                        var duration = heavy ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(60);
                        await context.Input.HoldCurrentMouseAsync(world.Frame, duration, token);
                    }
                    await context.Execution.DelayAsync(postSettle, token);
                    if (isAttack && lastPointWasUncollectedEgg && autoPickup && collector is not null && pickup is not null)
                    {
                        try
                        {
                            using var checkBudget = context.Execution.CreateDeadline(token);
                            checkBudget.CancelAfter(TimeSpan.FromMilliseconds(650));
                            var afterAttack = await context.Frames.ReadForInputCheckAsync(System.Diagnostics.Stopwatch.GetElapsedTime(0), checkBudget.Token);
                            if (afterAttack is not null && pickup.IsPromptVisible(afterAttack))
                                await collector.CollectDetailedAsync(token, expectEgg: true);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        catch (NavigationException) { }
                    }
                    lastPointWasUncollectedEgg = false;
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action is { Kind: "wait" } wait)
                {
                    // A wait only burns time; the next point's boundary check is what notices a fight.
                    var seconds = wait.Seconds ?? throw new NavigationException("等待步骤缺少时长。");
                    context.Log($"路线 {route.Name}：原地等待 {seconds:g} 秒");
                    await context.Execution.DelayAsync(TimeSpan.FromSeconds(seconds), token);
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.Action is { } action)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    NavigationObservation? prepared = null;
                    if (checkInitialRiding && action.Kind == "mount")
                    {
                        var initialWorld = await session.PrepareRouteAsync(token, activeMapId);
                        if (action.MountType == "flying" && riding.IsFlying(initialWorld.Frame))
                        {
                            session.SetMount(true, flying: true);
                            activeMount = action;
                            checkInitialRiding = false;
                            lastPointWasUncollectedEgg = false;
                            mover = new CoordinateMover(context, session, initialWorld, riding.OnFoot, autoPickup) { HoldToken = token };
                            finalArrival = null;
                            context.Log("角色已在飞行坐骑上，跳过重复上下坐骑直接起飞");
                            return;
                        }
                        prepared = await riding.EnsureOnFootAsync(initialWorld, token);
                    }
                    checkInitialRiding = false;
                    if (action.Kind is "ascend" or "descend")
                    {
                        if (canBlendLift)
                        {
                            var remainingBlend = TimeSpan.FromSeconds(action.Seconds!.Value) - liftApplied;
                            if (remainingBlend > TimeSpan.Zero)
                                mover!.QueueFlightLift(action.Kind == "ascend" ? GameKey.Jump : GameKey.MovementMode, remainingBlend);
                            liftApplied = TimeSpan.FromSeconds(action.Seconds.Value);
                            finalArrival = null;
                            return;
                        }
                        var reuseFlightContext = context.SmoothHumanizedMode && stepRetries == 0 && session.Flying
                            && mover is not null && pendingScreenshots?.HasPending != true;
                        if (reuseFlightContext)
                            prepared = mover!.TryGetLiftPreparation(activeMapId);
                        var remaining = TimeSpan.FromSeconds(action.Seconds!.Value) - liftApplied;
                        if (remaining > TimeSpan.Zero)
                        {
                            await riding.ExecuteAsync(action with { Seconds = remaining.TotalSeconds }, activeMapId, token, prepared,
                                elapsed => liftApplied += elapsed);
                            liftApplied = TimeSpan.FromSeconds(action.Seconds.Value);
                        }
                        else if (stepRetries > 0)
                        {
                            // Recovery may start on the map after the lift has already finished.
                            await session.PrepareRouteAsync(token, activeMapId, recoveringStep: true);
                        }
                        if (reuseFlightContext && session.Flying)
                        {
                            mover!.InvalidateAfterLift(activeMapId);
                            finalArrival = null;
                            return;
                        }
                    }
                    else
                    {
                        var nextIsGather = action.Kind == "dismount" && autoPickup
                            && i + 1 < route.Points.Count && IsCoordinateWaypoint(route.Points[i + 1]);
                        await riding.ExecuteAsync(action, activeMapId, token, prepared,
                            mountSelected: mountSelected, selected: () => mountSelected = true, settleForPickup: nextIsGather);
                    }
                    lastPointWasUncollectedEgg = false;
                    if (action.Kind == "mount") activeMount = action;
                    if (action.Kind == "dismount") activeMount = null;
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (point.TeleportId is { } id)
                {
                    using var suspended = await SuspendSwitchAsync(token);
                    tracingTeleport = true;
                    if (pendingScreenshots is not null)
                        session.ObserveDepartureMap = frame =>
                        {
                            if (pendingScreenshots.Take() is { } saved)
                                markers!.SavePendingMaps(context, saved, frame, token);
                        };
                    try
                    {
                        await session.TeleportAsync(map.Id, id, token, teleportIssued, () =>
                        {
                            teleportIssued = true;
                            if (pendingScreenshots?.Depart() > 0)
                                context.Log("传送前未取得对应的地图，仅保留特殊奇波现场截图");
                        });
                    }
                    finally { session.ObserveDepartureMap = null; tracingTeleport = false; Trace?.Break(); }
                    activeMapId = map.Teleports.Single(n => n.Id == id).ArrivalMapId;
                    if (activeMapId == "200000") { session.SetMount(false); activeMount = null; }
                    mover = null;
                    finalArrival = null;
                    return;
                }
                if (mover is null)
                {
                    LocalMapAnchor? departure = null;
                    var start = await session.PrepareRouteAsync(token, map.Id, checkInitialRiding ? null : anchor => departure = anchor,
                        recoveringStep: stepRetries > 0);
                    if (checkInitialRiding)
                    {
                        using var suspended = await SuspendSwitchAsync(token);
                        start = await riding.EnsureOnFootAsync(start, token);
                        checkInitialRiding = false;
                    }
                    mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup) { HoldToken = token };
                    if (departure is not null) mover.ResumeFromMap(departure);
                }
                using var deadline = context.Execution.CreateDeadline(token);
                var started = context.Execution.Elapsed;
                var maxPointSeconds = SkipStuckWaypoint ? 180d : 300d;
                var expires = SkipStuckWaypoint ? TimeSpan.FromSeconds(75) : TimeSpan.FromMinutes(3);
                var bestMapDistance = double.PositiveInfinity;
                deadline.CancelAfter(expires);
                void VerifiedMapProgress(double distance)
                {
                    var elapsed = context.Execution.Elapsed - started;
                    var extension = DeadlineAfterMapFix(distance, elapsed, expires, ref bestMapDistance, maxPointSeconds);
                    if (extension == expires) return;
                    expires = extension;
                    deadline.CancelAfter(expires - elapsed);
                }
                var target = map.Position(point.X!.Value, point.Y!.Value);
                var isEggPoint = autoPickup && PickupAllowlistCatalog.IsEggName(point.Name);
                var isChestPoint = autoPickup && PickupAllowlistCatalog.IsChestName(point.Name) && (pickup?.AllowsPickup("宝箱") ?? true);
                var flowThrough = context.SmoothHumanizedMode && CanFlowIntoNext(route, i, firstMap.Id, autoPickup, session.Flying);
                double? arrivalOverride = isEggPoint && context.SmoothHumanizedMode && !session.Mounted
                    ? 2.6
                    : isChestPoint && session.Flying
                        ? 8.5
                        : null;
                Func<FrameSnapshot, bool>? promptStop = (isEggPoint || isChestPoint) && pickup is not null ? pickup.IsPromptVisible : null;
                lastPointWasUncollectedEgg = false;
                while (true)
                {
                    var generation = context.Execution.Generation;
                    if (kiboMonitor is not null && pairedKibo) kiboMonitor.NavigationCapturesMap = true;
                    try
                    {
                        // A scene may have been recorded while preparing the departure. Pair it before moving.
                        if (pendingScreenshots is not null)
                        {
                            await CompleteScreenshotsAsync();
                            if (mover is null)
                            {
                                var start = await session.PrepareRouteAsync(deadline.Token, map.Id);
                                mover = new CoordinateMover(context, session, start, riding.OnFoot, autoPickup) { HoldToken = token };
                            }
                        }
                        if (markers is not null) session.ObserveRouteWorld = markers.Observe;
                        finalArrival = await mover!.MoveAsync(target, deadline.Token, maximumDistance: double.PositiveInfinity,
                            verifiedMapDistance: VerifiedMapProgress, flowThrough: flowThrough,
                            arrivalRadiusOverride: arrivalOverride, stopWhenPromptVisible: promptStop);
                    }
                    catch (RouteMarkerFound found)
                    {
                        mover?.ReleaseCarriedHold();
                        context.Input.ReleaseAll();
                        session.ObserveRouteWorld = null;
                        RouteMarkers.Pictures? pictures = null;
                        if (found.Egg || ScreenshotOnSpecialKibo)
                        {
                            var toSave = found.Kibo && !ScreenshotOnSpecialKibo
                                ? new RouteMarkerFound(found.World, found.Detected, found.Egg, false, found.DetectedPosition)
                                : found;
                            try { pictures = markers!.SaveWorld(toSave); }
                            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                            { context.Log("特殊标记的大世界截图保存失败：" + e.Message); }
                        }
                        var anchor = await session.RelocateOnLocalMapAsync(found.World.Position!, found.World.Frame, 60, deadline.Token,
                            mapFrame =>
                            {
                                if (pictures is null) return;
                                try
                                {
                                    markers!.SaveMap(pictures, mapFrame);
                                    context.Log($"已保存标记截图：{string.Join("、", pictures.Stems)}（大世界、地区地图）");
                                }
                                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                                { context.Log("特殊标记的地区地图截图保存失败：" + e.Message); }
                            },
                            mapShownSettle: found.Kibo && pictures is not null ? SpecialKiboMapSettle : TimeSpan.Zero,
                            onMapAnchorReady: found.Kibo && AutoPinOnSpecialKibo
                                ? (mapAnchor, ct) => markers!.TryAutoPinOnMapAsync(context, session, recognizer, mapAnchor, ct)
                                : null);
                        if (session.Flying && anchor.HasConfirmedHeading) mover!.ResumeFromMap(anchor);
                        else
                        {
                            try { mover = new CoordinateMover(context, session, await session.LocateNearAnchorAsync(anchor, deadline.Token), riding.OnFoot, autoPickup) { HoldToken = token }; }
                            catch (MinimapUnavailableException) { mover = new CoordinateMover(context, session, anchor.World with { Position = anchor.Position }, riding.OnFoot, autoPickup) { HoldToken = token }; }
                        }
                        continue;
                    }
                    finally
                    {
                        session.ObserveRouteWorld = null;
                        if (kiboMonitor is not null) kiboMonitor.NavigationCapturesMap = false;
                    }
                    if (collector is null) break;
                    if (session.Flying)
                    {
                        if (mover!.HasCarriedHold)
                        {
                            // Flowed cleanly past a waypoint (including empty random chest spots where [F] never appeared):
                            // skip collection immediately with zero hover delay!
                            break;
                        }
                        if (!isChestPoint && !isEggPoint)
                        {
                            var arrivalFrame = mover.LastObservedFrame;
                            if (arrivalFrame is null || !NavigationSession.Fresh(arrivalFrame) || !pickup!.IsPromptVisible(arrivalFrame))
                                break;
                        }
                        mover.ReleaseCarriedHold();
                    }
                    try
                    {
                        if (context.Execution.Generation != generation) continue;
                        using var suspended = await SuspendSwitchAsync(deadline.Token);
                        var summary = await collector.CollectDetailedAsync(deadline.Token, expectEgg: isEggPoint);
                        if (isEggPoint && summary.EggsCollected == 0 && !session.Mounted && context.SmoothHumanizedMode)
                        {
                            var extra = await TryEggVisualApproachAsync(point, collector, eggLocator, deadline.Token);
                            summary = new(summary.ToolUsed || extra.ToolUsed,
                                summary.PickedCount + extra.PickedCount,
                                summary.EggsCollected + extra.EggsCollected);
                        }
                        if (isEggPoint && summary.EggsCollected == 0)
                            lastPointWasUncollectedEgg = true;
                        if (summary.ToolUsed)
                            finalArrival = await mover.ConfirmAfterToolAsync(target, deadline.Token);
                        break;
                    }
                    catch (ObservationInvalidatedException)
                    {
                        mover?.ReleaseCarriedHold();
                        context.Input.ReleaseAll();
                        context.Log("重新确认坐标点后继续采集");
                    }
                }
                if (i == route.Points.Count - 1)
                {
                    mover?.ReleaseCarriedHold();
                    if (finalArrival is not null) await mover!.ConfirmArrivalAsync(finalArrival, token);
                }
            }

            async Task<CollectSummary> TryEggVisualApproachAsync(RoutePoint eggPoint, NavigationPickup navCollector,
                WorldMarkerReader? locator, CancellationToken ct)
            {
                var toolUsed = false;
                var picked = 0;
                var eggs = 0;
                using var eggBudget = context.Execution.CreateDeadline(ct);
                eggBudget.CancelAfter(TimeSpan.FromSeconds(4.2));
                var budgetToken = eggBudget.Token;

                async Task<FrameSnapshot?> FreshWorldFrameAsync()
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(budgetToken);
                    readCts.CancelAfter(TimeSpan.FromMilliseconds(750));
                    try
                    {
                        var f = await context.Frames.ReadForInputCheckAsync(System.Diagnostics.Stopwatch.GetElapsedTime(0), readCts.Token);
                        return f is not null && NavigationSession.Fresh(f) && context.Execution.IsObservationCurrent(f) ? f : null;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
                }

                async Task<bool> CollectIfPromptAsync(FrameSnapshot f)
                {
                    if (!pickup!.IsPromptVisible(f)) return false;
                    var got = await navCollector.CollectDetailedAsync(budgetToken, expectEgg: true);
                    toolUsed |= got.ToolUsed;
                    picked += got.PickedCount;
                    eggs += got.EggsCollected;
                    return eggs > 0;
                }

                async Task<bool> HomeOntoEggMarkersAsync(int maxSteps)
                {
                    if (locator is null) return false;
                    for (var step = 0; step < maxSteps; step++)
                    {
                        budgetToken.ThrowIfCancellationRequested();
                        var frame = await FreshWorldFrameAsync();
                        if (frame is null) return false;
                        if (await CollectIfPromptAsync(frame)) return true;
                        var marker = PickClosestEggMarker(locator.LocateEggs(frame));
                        if (marker is null) return false;
                        var dx = ComputeEggCameraDelta(marker.Value.X);
                        context.Log($"视野内检测到蛋标记 ({marker.Value.X},{marker.Value.Y})，平滑靠近采蛋（第 {step + 1}/{maxSteps} 步）");
                        if (dx != 0)
                        {
                            var sweepMs = Math.Clamp(Math.Abs(dx) * 0.55, 70, 180);
                            await context.Input.MovePointerRelativeSmoothAsync(frame, dx, 0, TimeSpan.FromMilliseconds(sweepMs), budgetToken);
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), budgetToken);
                            frame = await FreshWorldFrameAsync();
                            if (frame is null) return false;
                            if (await CollectIfPromptAsync(frame)) return true;
                        }
                        var stepMs = marker.Value.Y < 460 ? 270 : 210;
                        await context.Input.HoldKeyAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(stepMs), budgetToken);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(110), budgetToken);
                        frame = await FreshWorldFrameAsync();
                        if (frame is not null && await CollectIfPromptAsync(frame)) return true;
                    }
                    return false;
                }

                try
                {
                    if (await HomeOntoEggMarkersAsync(3))
                        return new(toolUsed, picked, eggs);

                    var turnedTowardRecord = false;
                    if (eggPoint.FacingDegrees is { } recordedFacing && session.EffectiveGroundTurnGain is { } gain)
                    {
                        try
                        {
                            var pose = await session.WaitAsync(o => o.Page == NavigationPage.World && o.FacingDegrees is not null,
                                "蛋点核对朝向", budgetToken, 1.1, 0, minimapOnly: true, observationOnly: true);
                            var facingDiff = CameraSteering.Difference(recordedFacing - 90, pose.FacingDegrees!.Value - 90);
                            if (Math.Abs(facingDiff) >= 35)
                            {
                                var dx = CameraSteering.MouseDelta(facingDiff, gain);
                                var turnFrame = await FreshWorldFrameAsync();
                                if (turnFrame is not null && dx != 0)
                                {
                                    await context.Input.MovePointerRelativeSmoothAsync(turnFrame, dx, 0, TimeSpan.Zero, budgetToken);
                                    turnedTowardRecord = true;
                                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(95), budgetToken);
                                    var afterTurn = await FreshWorldFrameAsync();
                                    if (afterTurn is not null && await CollectIfPromptAsync(afterTurn))
                                        return new(toolUsed, picked, eggs);
                                    if (await HomeOntoEggMarkersAsync(2))
                                        return new(toolUsed, picked, eggs);
                                }
                            }
                        }
                        catch (NavigationWaitTimeoutException) { }
                    }

                    // Final single gentle step if we aligned toward the recorded egg direction and still saw no prompt.
                    if (turnedTowardRecord)
                    {
                        var nudgeFrame = await FreshWorldFrameAsync();
                        if (nudgeFrame is not null && !pickup!.IsPromptVisible(nudgeFrame))
                        {
                            await context.Input.HoldKeyAsync(nudgeFrame, GameKey.Forward, TimeSpan.FromMilliseconds(180), budgetToken);
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), budgetToken);
                            var afterNudge = await FreshWorldFrameAsync();
                            if (afterNudge is not null)
                                await CollectIfPromptAsync(afterNudge);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (NavigationException) { }
                catch (InputUnavailableException) { }
                return new(toolUsed, picked, eggs);
            }

        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException("路线点位执行超时。");
        }
        finally
        {
            mover?.ReleaseCarriedHold();
            try
            {
                if (markerWorker is not null)
                {
                    markerStop!.Cancel();
                    await markerWorker;
                    if (kiboStopped) Trace?.FoundSpecialKibo(kiboStopPosition);
                }
                if (pulse is not null)
                {
                    pulseStop!.Cancel();
                    try { await pulse; }
                    catch (OperationCanceledException) when (pulseStop.IsCancellationRequested) { }
                    catch (Exception ex) { context.Log("定时切换角色停止：" + ex.Message); }
                }
            }
            finally
            {
                mover?.ReleaseCarriedHold();
                context.Input.ReleaseAll();
            }
        }
        void OnAmbientKibo(RouteMarkerFound found)
        {
            if (StopOnSpecialKibo)
            {
                var fix = Volatile.Read(ref latestWorldFix);
                if (fix is not null && fix.Frame.SameViewport(found.Detected) &&
                    found.Detected.SystemTimestamp - fix.Frame.SystemTimestamp is var age &&
                    age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1))
                    kiboStopPosition = fix.Position;
                kiboStopped = true;
                ReactToMarker(found, navigationContext, ScreenshotOnSpecialKibo, true, logDirectory, null, token);
                return;
            }
            try
            {
                var saved = pendingScreenshots?.SaveScene(logDirectory, found, navigationContext.Execution.Generation)
                    ?? RouteMarkers.SaveWorld(logDirectory, found);
                navigationContext.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            { navigationContext.Log("特殊奇波的现场截图保存失败：" + ex.Message); }
        }
    }

    internal static ClientPoint? PickClosestEggMarker(IReadOnlyList<ClientPoint> eggs)
    {
        if (eggs is null || eggs.Count == 0) return null;
        ClientPoint? best = null;
        var bestDist = double.PositiveInfinity;
        foreach (var pt in eggs)
        {
            // Ignore HUD borders and the top-left minimap corner.
            if (pt.X is < 180 or > 1740 || pt.Y is < 110 or > 960) continue;
            if (pt.X < 360 && pt.Y < 360) continue;
            var dist = double.Hypot(pt.X - 960.0, pt.Y - 560.0);
            if (dist < bestDist) { bestDist = dist; best = pt; }
        }
        return best;
    }

    internal static int ComputeEggCameraDelta(int markerX)
    {
        var offsetX = markerX - 960;
        if (Math.Abs(offsetX) <= 75) return 0;
        return Math.Clamp((int)Math.Round(offsetX * 0.52), -420, 420);
    }

    internal static RouteMarkerFound? ReactToMarker(RouteMarkerFound found, TaskContext context,
        bool screenshot, bool stop, string? logDirectory, RouteTraceRecording? trace, CancellationToken token)
    {
        if (!found.Kibo) return found;
        trace?.FoundSpecialKibo(found.DetectedPosition);
        if (!stop)
            return screenshot ? found : found.Egg ? new RouteMarkerFound(found.World, found.Detected, true, false) : null;

        context.RequestStop(SpecialKiboStopMessage, screenshot ? SaveScene : null);
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("当前路线未连接全局停止流程。");

        void SaveScene()
        {
            var scene = new RouteMarkerFound(found.World, found.Detected, false, true, found.DetectedPosition);
            var saved = RouteMarkers.SaveWorld(logDirectory, scene);
            context.Log($"已保存标记截图：{string.Join("、", saved.Stems)}（现场）");
        }
    }
}
