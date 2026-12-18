using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

internal sealed class HomeTurnRecoveryException(string message) : NavigationException(message);

/// <summary>Point movement inside an already confirmed route. Only the caller owns normal world-page boundaries.</summary>
public sealed class CoordinateMover(TaskContext context, NavigationSession session, NavigationObservation? prepared = null,
    Func<FrameSnapshot, bool>? confirmOnFoot = null, bool gatherAtPoint = false) : IDisposable
{
    // Position and heading belong to this mover. A flight profile holds only the input scale.
    internal const double JumpRadius = 50;
    internal static bool WithinJumpRadius(MapPosition origin, MapPosition position) =>
        origin.SameMap(position) && position.DistanceTo(origin) <= JumpRadius;

    private double? _turnGain;
    private double? _measuredFlightSpeed;
    private bool _gainForMount;
    private bool _gainForFlight;
    private int _gainGeneration = -1;
    private NavigationObservation? _lastVerified = prepared;
    private int _lastVerifiedGeneration = context.Execution.Generation;
    private LocalMapAnchor? _mapArrival;
    private LocalMapAnchor? _departure;
    private MapPosition? _passedDuringRecovery;
    private bool _checkFlightDrift;
    private IContinuousKeyHold? _carriedHold;
    private int _carriedHoldGeneration = -1;
    private TimeSpan _carriedHeldSince;
    private FrameSnapshot? _carriedRenewedFrame;
    private ForwardMotion? _carriedMotion;
    private TimeSpan _carriedLastTurn;
    private string? _postLiftMapId;
    private (GameKey Key, TimeSpan Duration)? _queuedFlightLift;
    private TimeSpan? _lastFlightBoostAt;

    internal CancellationToken HoldToken { get; init; }
    internal bool HasCarriedHold => _carriedHold is not null && _carriedHoldGeneration == context.Execution.Generation;
    internal FrameSnapshot? LastObservedFrame => _lastVerified?.Frame ?? _mapArrival?.World.Frame;

    internal void QueueFlightLift(GameKey key, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        _queuedFlightLift = (key, duration);
    }

    /// <summary>Reuses a fresh verified world fix for an in-flight lift on the same map/generation.</summary>
    internal NavigationObservation? TryGetLiftPreparation(string mapId)
    {
        if (!session.Flying || _departure is not null || _mapArrival is not null || _passedDuringRecovery is not null)
            return null;
        if (_lastVerified is not { Page: NavigationPage.World, Position: { } pos } verified)
            return null;
        if (_lastVerifiedGeneration != context.Execution.Generation
            || !string.Equals(pos.MapId, mapId, StringComparison.Ordinal)
            || verified.HasPendingPosition || verified.IsAnchorRelative
            || !NavigationSession.Fresh(verified.Frame, 350)
            || !context.Execution.IsObservationCurrent(verified.Frame))
            return null;
        return verified;
    }

    /// <summary>Clears positional/motion state after a lift while preserving learned flight speed and turn calibration.</summary>
    internal void InvalidateAfterLift(string mapId)
    {
        ReleaseCarriedHold();
        _queuedFlightLift = null;
        _lastVerified = null;
        _departure = null;
        _mapArrival = null;
        _passedDuringRecovery = null;
        _checkFlightDrift = false;
        _postLiftMapId = mapId;
    }

    public void ReleaseCarriedHold()
    {
        var hold = _carriedHold;
        _carriedHold = null;
        _carriedHoldGeneration = -1;
        _carriedHeldSince = default;
        _carriedRenewedFrame = null;
        _carriedMotion = null;
        _carriedLastTurn = default;
        if (hold is not null)
        {
            try { hold.Dispose(); }
            catch { context.Input.ReleaseAll(); }
        }
    }

    public void Dispose()
    {
        _queuedFlightLift = null;
        ReleaseCarriedHold();
    }

    private async Task ReleaseCarriedHoldAndBrakeAsync(NavigationObservation? last, MapPosition target, int generation, CancellationToken token)
    {
        if (_carriedHold is null) return;
        var longHold = session.Flying && _carriedHoldGeneration == generation
            && context.Execution.Elapsed - _carriedHeldSince >= TimeSpan.FromSeconds(3);
        var speed = _carriedMotion is { } m ? m.PixelsPerMillisecond * 1000 : (_measuredFlightSpeed ?? 35);
        ReleaseCarriedHold();
        if (longHold && last is not null && generation == context.Execution.Generation && !token.IsCancellationRequested)
        {
            var sent = false;
            try { sent = await BrakeNearTargetAsync(context, session, last, target, generation, longHold: true, speed, token); }
            finally { _checkFlightDrift = !sent && generation != context.Execution.Generation; }
        }
    }

    internal void ResumeFromMap(LocalMapAnchor anchor)
    {
        ReleaseCarriedHold();
        _departure = anchor;
    }
    private readonly MapAssistedTravel _mapTravel = new(context, session);

    public async Task<MapPosition> ConfirmAfterToolAsync(MapPosition target, CancellationToken token)
    {
        ReleaseCarriedHold();
        _passedDuringRecovery = null;
        const double tolerance = 10;
        void Check(MapPosition position)
        {
            if (!position.SameMap(target) || position.DistanceTo(target) > tolerance)
                throw new NavigationException("工具采集后的位置偏离当前点位，已停步。");
        }
        if (_mapArrival is null)
        {
            try
            {
                var fix = await session.LocateMinimapAsync("工具采集后确认点位", token, 200, observationOnly: true);
                Check(fix.Position!);
                _lastVerified = fix;
                _lastVerifiedGeneration = context.Execution.Generation;
                return fix.Position!;
            }
            catch (NavigationException ex) when (_lastVerified?.Position is not null
                && ex is MinimapUnavailableException or NavigationWaitTimeoutException) { }
        }
        var origin = _mapArrival?.Position ?? _lastVerified!.Position!;
        var reference = _mapArrival?.World.Frame ?? _lastVerified!.Frame;
        var generation = _mapArrival?.Generation ?? _lastVerifiedGeneration;
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        // Harvesting can outlast the old frame. The stationary route has sent no movement
        // since arrival; verify the current world and measure the actual offset on the map.
        var world = await session.WorldForInputAsync(reference, token);
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        var anchor = await session.RecoverLocalAnchorAsync(origin, world.Frame, tolerance + 4, generation, token);
        Check(anchor.Position);
        _mapArrival = anchor;
        _lastVerified = null;
        return anchor.Position;
    }

    public async Task ConfirmArrivalAsync(MapPosition target, CancellationToken token)
    {
        ReleaseCarriedHold();
        if (session.Flying && _passedDuringRecovery == target && _lastVerified is { } passage
            && _lastVerifiedGeneration == context.Execution.Generation)
        {
            await session.WorldForInputAsync(passage.Frame, token);
            return;
        }
        if (_mapArrival is null)
        {
            try { await session.ConfirmArrivalAsync(target, token); return; }
            catch (NavigationWaitTimeoutException) when (_lastVerified?.Position is { } p && p.SameMap(target) && p.DistanceTo(target) <= session.ArrivalRadius)
            {
                _mapArrival = await session.RecoverLocalAnchorAsync(_lastVerified.Position!, _lastVerified.Frame, 8, _lastVerifiedGeneration, token);
                if (_mapArrival.Position.DistanceTo(target) > session.ArrivalRadius)
                    throw new NavigationException("结束移动时，大图未确认角色位于目标点。");
                return;
            }
        }
        var anchor = await session.RecoverLocalAnchorAsync(_mapArrival.Position, _mapArrival.World.Frame, 8, _mapArrival.Generation, token);
        if (anchor.Position.DistanceTo(target) > _mapTravel.ArrivalTolerance)
            throw new NavigationException("结束移动时，大图未再次确认角色位于目标点。");
        _mapArrival = anchor;
    }
    private sealed class TravelFixLost(NavigationObservation last, double speed, string reason, bool pendingPosition = false, double? releaseRadius = null) : Exception(reason)
    {
        public NavigationObservation Last { get; } = last;
        public double Speed { get; } = speed;
        public bool PendingPosition { get; } = pendingPosition;
        public double Radius { get; } = releaseRadius ?? NavigationSession.TravelRecoveryRadius(last, speed);
    }
    private sealed class BlockedAhead(NavigationObservation at) : Exception
    {
        public NavigationObservation At { get; } = at;
    }
    private sealed class FlightBlocked(NavigationObservation at, bool escalate) : Exception
    {
        public NavigationObservation At { get; } = at;
        public bool Escalate { get; } = escalate;
    }

    public async Task<MapPosition> MoveAsync(MapPosition target, CancellationToken token, double maximumDistance = 250,
        Action<double>? verifiedMapDistance = null, bool flowThrough = false,
        double? arrivalRadiusOverride = null, Func<FrameSnapshot, bool>? stopWhenPromptVisible = null)
    {
        var prior = _gainGeneration < 0 ? _lastVerifiedGeneration : _gainGeneration;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var generation = context.Execution.Generation;
            session.MovementGeneration = generation;
            try
            {
                var result = await MoveInGenerationAsync(target, token, maximumDistance, verifiedMapDistance, generation,
                    prior != generation, flowThrough, arrivalRadiusOverride, stopWhenPromptVisible);
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                return result;
            }
            catch (Exception error) when (generation != context.Execution.Generation &&
                error is NavigationSession.MovementInterruptedException or ObservationInvalidatedException)
            {
                ReleaseCarriedHold();
                context.Input.ReleaseAll();
                prior = generation;
            }
            catch
            {
                ReleaseCarriedHold();
                throw;
            }
            finally { session.MovementGeneration = null; }
        }
    }

    private async Task<MapPosition> MoveInGenerationAsync(MapPosition target, CancellationToken token, double maximumDistance,
        Action<double>? verifiedMapDistance, int generation, bool resumed, bool flowThrough,
        double? arrivalRadiusOverride = null, Func<FrameSnapshot, bool>? stopWhenPromptVisible = null)
    {
        if (resumed)
        {
            ReleaseCarriedHold();
            _lastVerified = null;
            _departure = _mapArrival = null;
            session.RestartMovementTracking();
        }
        var arrivalRadius = arrivalRadiusOverride is { } customRadius && customRadius > 0
            ? customRadius : session.ArrivalRadius;
        var smoothOpenWorldGround = context.SmoothHumanizedMode && !session.Mounted && target.MapId != HomeSceneReader.MapId;
        if (_gainGeneration != generation || _gainForMount != session.Mounted || _gainForFlight != session.Flying)
        {
            ReleaseCarriedHold();
            _turnGain = session.Flying
                ? session.FlightCalibration?.Gain
                : (smoothOpenWorldGround ? session.EffectiveGroundTurnGain : null);
            _measuredFlightSpeed = null;
        }
        else if (smoothOpenWorldGround && _turnGain is null)
        {
            _turnGain = session.EffectiveGroundTurnGain;
        }
        _gainForMount = session.Mounted;
        _gainForFlight = session.Flying;
        _gainGeneration = generation;
        NavigationObservation current;
        var obstacle = new ObstacleAttempts();
        _passedDuringRecovery = null;
        var previousAnchor = _mapArrival;
        _mapArrival = null;
        MapPosition? lastRecoveryFix = null;
        int lastRecoveryGeneration = -1;
        bool NearWalkingTarget(MapPosition position) => !session.Mounted
            && !smoothOpenWorldGround
            && session.WalkingArrivalRadius > NavigationSession.GroundArrivalRadius
            && position.DistanceTo(target) <= arrivalRadius + 14;
        MovementMode ApproachMode(MapPosition position) =>
            smoothOpenWorldGround ? MovementMode.Run
            : NearWalkingTarget(position) || gatherAtPoint && position.DistanceTo(target) <= 16 ? MovementMode.Walk : MovementMode.Run;
        bool PromptReadyNearTarget(NavigationObservation obs) =>
            stopWhenPromptVisible is not null && (!session.Mounted || session.Flying)
            && obs.Position is { } p && p.SameMap(target)
            && p.DistanceTo(target) <= PromptStopRadius(arrivalRadius, session.Flying)
            && stopWhenPromptVisible(obs.Frame);
        ForwardMotion? motion = null;
        var continueCarried = false;
        if (_carriedHold is not null)
        {
            if (context.SmoothHumanizedMode
                && !resumed
                && _carriedHoldGeneration == generation
                && _departure is null
                && previousAnchor is null
                && _lastVerified is { Position: { } carriedPos } carriedObs
                && _lastVerifiedGeneration == generation
                && carriedPos.SameMap(target)
                && carriedPos.DistanceTo(target) <= maximumDistance
                && NavigationSession.Fresh(carriedObs.Frame, 750)
                && context.Execution.IsObservationCurrent(carriedObs.Frame))
            {
                var nextDistance = carriedPos.DistanceTo(target);
                var nextBearing = CameraSteering.Bearing(carriedPos, target);
                double? carriedHeading = _carriedMotion?.Heading
                    ?? (carriedObs.FacingDegrees is { } f ? CameraSteering.Difference(f - 90, 0) : null);
                var headingDiff = carriedHeading is { } h
                    ? Math.Abs(CameraSteering.Difference(nextBearing, h))
                    : double.PositiveInfinity;
                var arrowDiff = carriedObs.FacingDegrees is { } af
                    ? Math.Abs(CameraSteering.Difference(nextBearing, af - 90))
                    : headingDiff;
                var carriedSpeed = _carriedMotion is { } cm ? cm.PixelsPerMillisecond * 1000 : (_measuredFlightSpeed ?? 35);
                var needsStop = !flowThrough && (nextDistance <= session.ArrivalRadius
                    || (session.Flying && NearFlightTarget(nextDistance, session.ArrivalRadius, carriedSpeed))
                    || (!session.Mounted && (nextDistance <= 14 || NearWalkingTarget(carriedPos))));
                var needsWalk = !session.Mounted && ApproachMode(carriedPos) == MovementMode.Walk;
                if (!needsStop && !needsWalk && carriedHeading is { } validHeading && headingDiff <= 55 && arrowDiff <= 60)
                {
                    continueCarried = true;
                    motion = _carriedMotion ?? new ForwardMotion(validHeading, carriedSpeed / 1000);
                }
                else
                {
                    await ReleaseCarriedHoldAndBrakeAsync(carriedObs, target, generation, token);
                }
            }
            else
            {
                await ReleaseCarriedHoldAndBrakeAsync(_lastVerified, target, generation, token);
            }
        }
        if (!continueCarried && _queuedFlightLift is not null)
            await FlushQueuedFlightLiftAsync(generation, token);
        var bestProgressDistance = double.PositiveInfinity;
        var lastProgressAt = context.Execution.Elapsed;
        void RecordProgress(double distance)
        {
            if (double.IsFinite(distance) && bestProgressDistance - distance >= 4.0)
            {
                bestProgressDistance = distance;
                lastProgressAt = context.Execution.Elapsed;
            }
        }
        void CheckProgressStall(double distance)
        {
            RecordProgress(distance);
            if (distance > session.ArrivalRadius && context.Execution.Elapsed - lastProgressAt >= TimeSpan.FromSeconds(28))
            {
                ReleaseCarriedHold();
                context.Input.ReleaseAll();
                throw new WaypointStuckException($"寻路超过 28 秒未接近目标（剩余 {distance:F1}px），判定为卡点。");
            }
        }
        async Task<NavigationObservation?> Recover(MapPosition origin, FrameSnapshot frame, double radius, int referenceGeneration,
            bool forceStep = false, bool independentMapFix = false, LocalMapAnchor? confirmed = null)
        {
            var repeat = referenceGeneration == lastRecoveryGeneration && lastRecoveryFix is { } last
                && last.SameMap(origin) && last.DistanceTo(origin) <= 4;
            var result = await _mapTravel.RecoverAsync(origin, frame, radius, target, maximumDistance, _turnGain, token,
                referenceGeneration, requireMapStep: forceStep || repeat,
                verifiedDistance: d => { RecordProgress(d); verifiedMapDistance?.Invoke(d); },
                obstacle: obstacle, flightSpeed: _measuredFlightSpeed, independentMapFix: independentMapFix, confirmed: confirmed);
            lastRecoveryFix = result.Anchor.Position;
            lastRecoveryGeneration = result.Anchor.Generation;
            session.CheckMovementGeneration();
            if (result.Tracking is not null) return result.Tracking;
            _mapArrival = result.Anchor;
            _lastVerified = null;
            return null;
        }
        if (continueCarried)
        {
            current = _lastVerified!;
        }
        else
        {
            try
            {
                if (resumed)
                {
                    current = await LocateAfterResumeAsync(target, token);
                    context.Log($"移动恢复：新位置 ({current.Position!.X:F1}, {current.Position.Y:F1})，继续原目标 ({target.X:F1}, {target.Y:F1})");
                }
                else if (_departure is { } departure && session.Flying)
                {
                    _departure = null;
                    var fix = await Recover(departure.Position, departure.World.Frame, 15, departure.Generation, confirmed: departure);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                else if (_postLiftMapId is { } liftMap)
                {
                    _postLiftMapId = null;
                    try
                    {
                        var postLift = await session.LocateMinimapAsync("升降后快速复核坐标", token, 160, requestFreshFrame: true);
                        if (postLift.Position is { } p && p.SameMap(target) && string.Equals(p.MapId, liftMap, StringComparison.Ordinal)
                            && (!session.Flying || ConfirmedFlight(postLift.Frame)))
                            current = postLift;
                        else
                            current = await session.PrepareRouteAsync(token, target.MapId);
                    }
                    catch (NavigationException)
                    {
                        current = await session.PrepareRouteAsync(token, target.MapId);
                    }
                }
                else current = await LocateAsync("点位移动起点定位", token);
            }
            catch (MinimapUnavailableException) when (resumed)
            {
                var anchor = await session.RelocateAfterInterruptionAsync(target.MapId, token);
                if (session.Flying && !ConfirmedFlight(anchor.World.Frame))
                    throw new NavigationException("地区地图复核后未确认飞行坐骑，已停止移动。");
                var fix = await Recover(anchor.Position, anchor.World.Frame, 10, anchor.Generation, confirmed: anchor);
                if (fix is null) return _mapArrival!.Position;
                current = fix;
            }
            catch (MinimapUnavailableException) when (previousAnchor is not null || _lastVerified?.Position is not null)
            {
                var origin = previousAnchor?.Position ?? _lastVerified!.Position!;
                var source = previousAnchor?.World.Frame ?? _lastVerified!.Frame;
                var fix = await Recover(origin, source, 10, previousAnchor?.Generation ?? _lastVerifiedGeneration);
                if (fix is null) return _mapArrival!.Position;
                current = fix;
            }
        }
        if (!current.Position!.SameMap(target) || current.Position.DistanceTo(target) > maximumDistance)
        {
            ReleaseCarriedHold();
            throw new NavigationException("本轮只支持起点250参考像素内的短距离移动；远距离及绕障尚未接入。");
        }
        int? measuredGeneration = null;
        async Task<NavigationObservation> SetModeAsync(MovementMode mode, CancellationToken ct)
        {
            if (smoothOpenWorldGround)
            {
                // Human players stay in natural run speed in open-world routes instead of spamming Ctrl walk/run toggles.
                return await LocateAsync("平滑步行前定位", ct);
            }
            if (measuredGeneration != context.Execution.Generation)
            {
                try { return await session.SetMovementModeAsync(mode, ct); }
                catch (MovementModeUnavailableException) when (confirmOnFoot is not null && !session.Mounted)
                {
                    measuredGeneration = context.Execution.Generation;
                    context.Log("未见移动状态提示，核对步行界面后改用短步测量位移");
                }
            }
            var world = await session.LocateMinimapAsync("短步前核对坐标与朝向", ct, requestFreshFrame: true);
            if (world.Position is not null && world.FacingDegrees is not null && confirmOnFoot?.Invoke(world.Frame) == true)
                return world;
            // A dim or animated mount label can miss on a single frame even with a good position.
            // Verify the on-foot HUD independently before allowing the map-assisted movement branch.
            try
            {
                await session.WaitAsync(o => o.Page == NavigationPage.World && confirmOnFoot?.Invoke(o.Frame) == true,
                    "重新核对步行界面", ct, 3, 0, NavigationStability.Page, observe: session.WorldPageReader);
            }
            catch (NavigationWaitTimeoutException)
            {
                throw new NavigationException("连续新帧未确认步行界面，已停止移动。");
            }
            throw new MinimapUnavailableException("短步前的位置、朝向或步行提示未在同一帧确认，改用地区地图复核。");
        }

        async Task<bool> RecoverMovingPosition(NavigationObservation last, double speed, bool pending, double radius)
        {
            current = await session.RecoverTravelFixAsync(last, speed, pending, token, radius, session.Flying ? target : null);
            if (!session.Flying || current.Position!.DistanceTo(target) > session.ArrivalRadius) return false;
            _lastVerified = current;
            _lastVerifiedGeneration = context.Execution.Generation;
            _passedDuringRecovery = target;
            context.Log("飞行恢复定位时连续确认进入点位范围，继续路线");
            return true;
        }

        var turns = 0;
        var retryCalibration = false;
        var homeTurnRecoveries = 0;
        var stalledCalibrationSteps = 0;
        bool UseGentleCalibration() => !session.Mounted && (homeTurnRecoveries > 0 || NearWalkingTarget(current.Position!));
        async Task<NavigationObservation?> RecoverHomeTurnAsync()
        {
            const int limit = 3;
            var reason = "连续两段未测得可靠镜头转向响应";
            while (homeTurnRecoveries < limit)
            {
                token.ThrowIfCancellationRequested();
                context.Input.ReleaseAll();
                _turnGain = null;
                _measuredFlightSpeed = null;
                context.Log($"家园转向测量失准，松开 W，打开大地图复核位置和朝向（{++homeTurnRecoveries}/{limit}）");
                try
                {
                    var anchor = await session.LocateOnLocalMapAsync(target.MapId, current.Frame, token, requireHeading: true);
                    context.Log($"家园大地图复核 ({anchor.Position.X:F1}, {anchor.Position.Y:F1})，朝向 {anchor.FacingDegrees:F1}°，继续当前点位");
                    if (!session.Mounted && stalledCalibrationSteps >= 2 && anchor.HasConfirmedHeading
                        && anchor.Position.DistanceTo(current.Position!) <= 3)
                    {
                        var blocked = anchor.World with { Position = anchor.Position, FacingDegrees = anchor.FacingDegrees };
                        context.Log("连续两次校准短步无位移，大图复核仍在原位，尝试越障");
                        try { return await StepOverAsync(blocked, target, obstacle, token, confirmedCalibrationStall: true); }
                        catch (NavigationException error) when (error is NavigationWaitTimeoutException or MinimapUnavailableException)
                        {
                            context.Input.ReleaseAll();
                            context.Log("越障时小地图未能复核，改用大图确认当前位置");
                            return await Recover(anchor.Position, anchor.World.Frame, JumpRadius, anchor.Generation, independentMapFix: true);
                        }
                    }
                    return await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation, confirmed: anchor);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is not WaypointStuckException
                    && error is NavigationException or ObservationInvalidatedException)
                {
                    reason = error.Message;
                    context.Log($"本次家园大地图恢复未完成：{reason}");
                }
            }
            context.Input.ReleaseAll();
            throw new HomeTurnRecoveryException($"当前家园点位转向恢复 {limit} 次后仍未确认：{reason}");
        }
        var recoveries = 0;
        var shortStepsWithoutProgress = 0;
        var stalledRecoveries = 0;
        var triedMapStep = false;
        var aiStuckAttempted = false;
        var recoveryDistance = current.Position.DistanceTo(target);
        for (var step = 0; step < 60; step++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                if (current.Position is { } verifiedPos && verifiedPos.SameMap(target))
                    CheckProgressStall(verifiedPos.DistanceTo(target));
                if (continueCarried)
                {
                    continueCarried = false;
                    bool carriedOut;
                    (current, motion, carriedOut) = await TravelAsync(current, target, motion!, _turnGain,
                        ApproachMode(current.Position!), obstacle, token, flowThrough: flowThrough,
                        effectiveArrivalRadius: arrivalRadius, stopWhenPromptVisible: stopWhenPromptVisible);
                    if (carriedOut)
                    {
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        return target;
                    }
                    continue;
                }
                if (current.Position!.DistanceTo(target) <= arrivalRadius || PromptReadyNearTarget(current))
                {
                    current = await LocateAsync("停止后确认点位", token, context.SmoothHumanizedMode ? 120 : 350);
                    if (current.Position!.DistanceTo(target) <= arrivalRadius || PromptReadyNearTarget(current))
                    {
                        if (_queuedFlightLift is not null)
                            await FlushQueuedFlightLiftAsync(generation, token);
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        return PromptReadyNearTarget(current) ? current.Position! : target;
                    }
                }
                if (motion is null && (session.Mounted || smoothOpenWorldGround) && current.FacingDegrees is { } initialHeading)
                    motion = new ForwardMotion(CameraSteering.Difference(initialHeading - 90, 0), session.Mounted ? .035 : .022);
                if (motion is null)
                {
                    current = await SetModeAsync(ApproachMode(current.Position!), token);
                    if ((measuredGeneration == context.Execution.Generation || smoothOpenWorldGround) && current.FacingDegrees is { } angle)
                    {
                        motion = new ForwardMotion(CameraSteering.Difference(angle - 90, 0), .025);
                        continue;
                    }
                    context.Log("短按W同步角色朝向，随后确认稳定箭头方向");
                    (current, motion) = await ForwardAsync(current, target, token, gentleCalibration: UseGentleCalibration());
                    continue;
                }
                var bearing = CameraSteering.Bearing(current.Position, target);
                var error = CameraSteering.Difference(bearing, motion.Heading);
                if (NeedsCourseCorrection(error, current.Position!.DistanceTo(target), 12, arrivalRadius))
                {
                    var turnMode = ApproachMode(current.Position!);
                    current = await SetModeAsync(turnMode, token);
                    // Travel heading comes from displacement. Use the stationary character heading to measure a turn.
                    if (current.FacingDegrees is null)
                        (current, motion) = await ForwardAsync(current, target, token, motion, gentleCalibration: UseGentleCalibration());
                    var calibration = session.Flying ? session.FlightCalibration : null;
                    var measuredStart = current.FacingDegrees.HasValue && !current.IsAnchorRelative;
                    var before = current.FacingDegrees is { } facing ? CameraSteering.Difference(facing - 90, 0) : motion.Heading;
                    bearing = CameraSteering.Bearing(current.Position!, target);
                    error = CameraSteering.Difference(bearing, before);
                    motion = motion with { Heading = before };
                    if (!NeedsCourseCorrection(error, current.Position!.DistanceTo(target), 12, arrivalRadius)) continue;
                    if (++turns > 32) throw new WaypointStuckException("分段转向仍未对准目标，已停止。");
                    var turnError = homeTurnRecoveries > 0 && !session.Mounted ? Math.Clamp(error, -55, 55) : error;
                    if (calibration?.Gain is { } learned) _turnGain = learned;
                    var dx = calibration is not null ? calibration.Plan(turnError, _turnGain, retryCalibration)
                        : _turnGain is { } gain
                        ? CameraSteering.MouseDelta(turnError, gain)
                        : (session.Flying ? (retryCalibration ? 256 : 160) : (retryCalibration ? 96 : 64)) * Math.Sign(error);
                    context.Log($"转向 {turns}：计划鼠标 dx={dx}，转前 {before:F1}°，目标 {bearing:F1}°，剩余 {error:F1}°");
                    var sent = 0;
                    IDisposable? turnSwitchSuspend = session.SuspendAmbientInput is { } suspendTurn ? await suspendTurn(token) : null;
                    try
                    {
                        if (context.SmoothHumanizedMode)
                        {
                            current = await FreshAsync(current, token);
                            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                            await context.Input.MovePointerRelativeSmoothAsync(current.Frame, dx, 0, TimeSpan.Zero, token);
                            sent = dx;
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(45), token);
                            current = await LocateAsync("转向期间更新定位", token);
                            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        }
                        else
                        {
                            while (sent != dx)
                            {
                                current = await FreshAsync(current, token);
                                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                                var packet = Math.Clamp(dx - sent, -192, 192);
                                await context.Input.MovePointerRelativeAsync(current.Frame, packet, 0, token);
                                sent += packet;
                                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(sent == dx ? 150 : 40), token);
                                current = await LocateAsync("转向期间更新定位", token);
                                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                            }
                        }
                    }
                    catch
                    {
                        turnSwitchSuspend?.Dispose();
                        throw;
                    }
                    var turnNumber = turns;
                    var beforeSync = current.Position!;
                    double turnHeading;
                    if (session.Flying)
                    {
                        var distBeforeFlightTurn = current.Position!.DistanceTo(target);
                        if (distBeforeFlightTurn <= arrivalRadius)
                        {
                            turnSwitchSuspend?.Dispose();
                            turnSwitchSuspend = null;
                            continue;
                        }
                        if (context.SmoothHumanizedMode && distBeforeFlightTurn < 85 && Math.Abs(error) > 55)
                        {
                            // Anti-orbit close-range pivot: never hold W for 1.2s while turning >55 deg
                            // inside 85px of the target, which flies past in a circle and loops.
                            // Use at least 220ms (FlightTurnDuration floor) + an optional zero-mouse alignment tap
                            // so the mount body finishes aligning to the already-turned camera without double-turning.
                            var pivotMs = (int)Math.Clamp(
                                Math.Round(Math.Min(FlightTurnDuration(error), Math.Max(220, distBeforeFlightTurn * 4.5))),
                                220, 320);
                            try
                            {
                                var pivotFrame = await session.ShortStepFrameAsync(current, token);
                                await context.Input.HoldKeyAsync(pivotFrame, GameKey.Forward, TimeSpan.FromMilliseconds(pivotMs), token);
                                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
                                current = await LocateAsync("近点大角转向后重新定位", token, 90);
                                var distAfterPivot = current.Position!.DistanceTo(target);
                                if (distAfterPivot > arrivalRadius && distAfterPivot <= distBeforeFlightTurn + 10
                                    && current.FacingDegrees is { } firstPivotFacing)
                                {
                                    var remainingPivotErr = Math.Abs(CameraSteering.Difference(
                                        CameraSteering.Bearing(current.Position!, target),
                                        CameraSteering.Difference(firstPivotFacing - 90, 0)));
                                    if (remainingPivotErr > 25)
                                    {
                                        var settleFrame = await session.ShortStepFrameAsync(current, token);
                                        await context.Input.HoldKeyAsync(settleFrame, GameKey.Forward, TimeSpan.FromMilliseconds(140), token);
                                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
                                        current = await LocateAsync("近点大角转向补对齐", token, 90);
                                    }
                                }
                            }
                            finally
                            {
                                turnSwitchSuspend?.Dispose();
                                turnSwitchSuspend = null;
                            }
                            if (current.FacingDegrees is { } pivotedFacing)
                                motion = motion with { Heading = CameraSteering.Difference(pivotedFacing - 90, 0) };
                            else
                                motion = null;
                            continue;
                        }
                        var turn = new FlightTurnWindow(error);
                        bool carriedOut;
                        try
                        {
                            (current, motion, carriedOut) = await TravelAsync(current, target, motion, _turnGain, turnMode, obstacle, token,
                                turn, flowThrough: flowThrough, releaseTurnSwitchSuspend: () =>
                                {
                                    turnSwitchSuspend?.Dispose();
                                    turnSwitchSuspend = null;
                                }, effectiveArrivalRadius: arrivalRadius, stopWhenPromptVisible: stopWhenPromptVisible);
                        }
                        finally
                        {
                            turnSwitchSuspend?.Dispose();
                            turnSwitchSuspend = null;
                        }
                        if (generation != context.Execution.Generation)
                        {
                            ReleaseCarriedHold();
                            throw new ObservationInvalidatedException();
                        }
                        if (carriedOut)
                        {
                            if (calibration is not null && measuredStart && !current.IsAnchorRelative && turn.SettledHeading is { } settledHeading && !turn.ByMovement)
                            {
                                calibration.Observe(sent, CameraSteering.Difference(CameraSteering.Difference(settledHeading, 0), before), context.Log);
                                if (calibration.Gain is { } calibrated) _turnGain = calibrated;
                            }
                            _lastVerified = current;
                            _lastVerifiedGeneration = context.Execution.Generation;
                            return target;
                        }
                        if (turn.SettledHeading is not { } stable || turn.ByMovement)
                        {
                            if (!turn.Follow && !turn.CanCruiseCorrect) motion = null;
                            continue;
                        }
                        turnHeading = CameraSteering.Difference(stable, 0);
                        if (!turn.Follow && !turn.CanCruiseCorrect && (_turnGain is null || current.FacingDegrees is { } after &&
                            Math.Abs(CameraSteering.Difference(after - 90, turnHeading)) > 3))
                        {
                            // A short probe can still drift after release. Measure the stopped rider before scaling a large turn.
                            var settled = await ConfirmReleasedTurnAsync(current, target, token);
                            if (settled is null) { motion = null; continue; }
                            current = settled;
                            turnHeading = CameraSteering.Difference(current.FacingDegrees!.Value - 90, 0);
                            motion = motion with { Heading = turnHeading };
                        }
                        if (turn.Follow || turn.CanCruiseCorrect) { turns = 0; retryCalibration = false; }
                    }
                    else if (smoothOpenWorldGround && _turnGain is not null)
                    {
                        // Fluid turn-into-walk: camera is already aimed using known sensitivity, so transition directly into continuous W.
                        turnSwitchSuspend?.Dispose();
                        turnSwitchSuspend = null;
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        var distAfterTurn = current.Position!.DistanceTo(target);
                        if (distAfterTurn <= arrivalRadius || PromptReadyNearTarget(current)) continue;
                        motion = motion with { Heading = bearing };
                        if (distAfterTurn > 5.5)
                        {
                            bool carriedOut;
                            (current, motion, carriedOut) = await TravelAsync(current, target, motion, _turnGain, MovementMode.Run, obstacle, token,
                                flowThrough: flowThrough, effectiveArrivalRadius: arrivalRadius, stopWhenPromptVisible: stopWhenPromptVisible,
                                groundTurnGrace: true);
                            if (carriedOut)
                            {
                                _lastVerified = current;
                                _lastVerifiedGeneration = context.Execution.Generation;
                                return target;
                            }
                            if (current.FacingDegrees is { } afterWalkFacing)
                            {
                                var actualHeading = CameraSteering.Difference(afterWalkFacing - 90, 0);
                                var postErr = Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position!, target), actualHeading));
                                if (postErr > 52 && current.Position!.DistanceTo(target) > arrivalRadius + 2)
                                {
                                    // Seeded gain disagreed significantly with ground sensitivity; clear once so next turn calibrates cleanly.
                                    _turnGain = null;
                                    session.GroundTurnGain = null;
                                }
                            }
                            turns = 0;
                            retryCalibration = false;
                            continue;
                        }
                        // Close-in (<= 5.5px): take a single gentle fluid step directly toward the aimed camera heading.
                        var closeDuration = (int)Math.Clamp((distAfterTurn - Math.Min(1.5, arrivalRadius * 0.5)) / Math.Max(0.024, motion.PixelsPerMillisecond), 75, 190);
                        var closeFrame = await session.ShortStepFrameAsync(current, token);
                        await context.Input.HoldKeyAsync(closeFrame, GameKey.Forward, TimeSpan.FromMilliseconds(closeDuration), token);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(95), token);
                        current = await LocateAsync("近点转身短步定位", token, 100);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                        if (current.FacingDegrees is { } closeFacing)
                            motion = motion with { Heading = CameraSteering.Difference(closeFacing - 90, 0) };
                        turns = 0;
                        retryCalibration = false;
                        continue;
                    }
                    else
                    {
                        try
                        {
                            (current, motion) = await ForwardAsync(current, target, token, motion, bearing, error, UseGentleCalibration());
                        }
                        finally
                        {
                            turnSwitchSuspend?.Dispose();
                            turnSwitchSuspend = null;
                        }
                        if (generation != context.Execution.Generation) continue;
                        turnHeading = motion.Heading;
                    }
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    if (calibration is not null && measuredStart && !current.IsAnchorRelative)
                    {
                        token.ThrowIfCancellationRequested();
                        calibration.Observe(sent, CameraSteering.Difference(turnHeading, before), context.Log);
                        if (calibration.Gain is { } calibrated)
                        {
                            _turnGain = calibrated;
                            retryCalibration = false;
                            continue;
                        }
                    }
                    if (current.Position!.DistanceTo(target) <= arrivalRadius) continue;
                    var change = CameraSteering.Difference(turnHeading, before);
                    var expected = _turnGain * dx;
                    if (expected is { } planned)
                        change = CameraSteering.UnwrapTurn(change, planned);
                    var measured = change / dx;
                    context.Log($"转向 {turnNumber} 结果：实发鼠标 dx={sent}，{before:F1}° → {turnHeading:F1}°，实测 {change:F1}°");
                    stalledCalibrationSteps = target.MapId == HomeSceneReader.MapId && !session.Mounted && Math.Abs(change) < 3
                        && beforeSync.DistanceTo(current.Position!) <= .6 ? stalledCalibrationSteps + 1 : 0;
                    // A small, incomplete body turn underestimates how far the camera actually moved.
                    if (session.Flying && CameraSteering.PartialFlightResponse(expected, change)) continue;
                    if (!CameraSteering.ReliableGain(change, measured, expected) || _turnGain is { } prior && Math.Sign(prior) != Math.Sign(measured))
                    {
                        _turnGain = null;
                        if (!session.Mounted) session.GroundTurnGain = null;
                        var remainingError = CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading);
                        if (!NeedsCourseCorrection(remainingError, current.Position.DistanceTo(target), 12, arrivalRadius))
                        {
                            retryCalibration = false;
                            continue;
                        }
                        if (retryCalibration)
                        {
                            if (target.MapId != HomeSceneReader.MapId)
                                throw new NavigationException("连续两段未测得可靠镜头转向响应，已停止。");
                            var fix = await RecoverHomeTurnAsync();
                            if (fix is null) return _mapArrival!.Position;
                            current = fix;
                            motion = null;
                            turns = shortStepsWithoutProgress = stalledRecoveries = stalledCalibrationSteps = 0;
                            retryCalibration = false;
                            recoveryDistance = current.Position!.DistanceTo(target);
                            continue;
                        }
                        retryCalibration = true;
                    }
                    else
                    {
                        // Long turns give a more precise gain than a small probe on a quantized arrow.
                        var weight = Math.Abs(change) >= 30 ? .75 : .5;
                        _turnGain = _turnGain is { } previous ? previous + weight * (measured - previous) : measured;
                        if (!session.Mounted && _turnGain is { } validGround && Math.Abs(validGround) is >= 0.03 and <= 0.35)
                            session.GroundTurnGain = validGround;
                        retryCalibration = false;
                    }
                    continue;
                }
                turns = stalledCalibrationSteps = 0; retryCalibration = false;
                var mode = ApproachMode(current.Position!);
                current = await SetModeAsync(mode, token);
                var shortStepLimit = smoothOpenWorldGround ? 5.5 : 14.0;
                if (measuredGeneration == context.Execution.Generation ||
                    (!session.Mounted && current.Position!.DistanceTo(target) <= shortStepLimit))
                {
                    var origin = current.Position!;
                    var distance = origin.DistanceTo(target);
                    if (distance <= arrivalRadius || PromptReadyNearTarget(current)) continue;
                    var heading = current.FacingDegrees is { } arrow ? CameraSteering.Difference(arrow - 90, 0) : motion.Heading;
                    if (NeedsCourseCorrection(CameraSteering.Difference(CameraSteering.Bearing(origin, target), heading), distance, 15, arrivalRadius))
                    {
                        motion = motion with { Heading = heading };
                        continue;
                    }
                    var estimatedSpeed = mode == MovementMode.Walk ? Math.Clamp(motion.PixelsPerMillisecond, .009, .035) : Math.Max(smoothOpenWorldGround ? .024 : .06, motion.PixelsPerMillisecond);
                    var duration = NearWalkingTarget(origin)
                        ? (int)Math.Clamp((distance - arrivalRadius) / estimatedSpeed, 45, 100)
                        : (int)Math.Clamp((distance - Math.Min(2.0, arrivalRadius * 0.6)) / estimatedSpeed, mode == MovementMode.Walk ? 120 : 55, 180);
                    var inputFrame = await session.ShortStepFrameAsync(current, token);
                    await context.Input.HoldKeyAsync(inputFrame, GameKey.Forward, TimeSpan.FromMilliseconds(duration), token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(smoothOpenWorldGround ? 95 : 150), token);
                    current = await LocateAsync("短步后核对实际位移", token, smoothOpenWorldGround ? 100 : 160);
                    if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
                    var remaining = current.Position!.DistanceTo(target);
                    if (remaining <= arrivalRadius || PromptReadyNearTarget(current)) continue;
                    if (remaining >= distance - .6)
                    {
                        if (++shortStepsWithoutProgress >= 2)
                        {
                            shortStepsWithoutProgress = 0;
                            throw new BlockedAhead(current);
                        }
                        continue;
                    }
                    shortStepsWithoutProgress = 0;
                    // The distance can improve before the displacement is long enough to estimate a new bearing.
                    if (origin.DistanceTo(current.Position!) >= 1.2)
                        motion = ForwardMotion.Measure(origin, current.Position!, duration);
                }
                else
                {
                    bool carriedOut;
                    (current, motion, carriedOut) = await TravelAsync(current, target, motion, _turnGain, mode, obstacle, token,
                        flowThrough: flowThrough, effectiveArrivalRadius: arrivalRadius, stopWhenPromptVisible: stopWhenPromptVisible);
                    if (carriedOut)
                    {
                        _lastVerified = current;
                        _lastVerifiedGeneration = context.Execution.Generation;
                        return target;
                    }
                }
            }
            catch (TravelFixLost lost)
            {
                session.CheckMovementGeneration();
                context.Log($"已松开W，原地重新定位（第 {++recoveries} 次）：{lost.Message}；最后可信位置 ({lost.Last.Position!.X:F1}, {lost.Last.Position.Y:F1})");
                var radius = lost.Radius;
                try { if (await RecoverMovingPosition(lost.Last, lost.Speed, lost.PendingPosition, radius)) return target; }
                catch (MinimapUnavailableException ex)
                {
                    var outsideRadius = ex is FlightRecoveryRadiusException;
                    if (outsideRadius) context.Log(ex.Message);
                    var fix = await Recover(lost.Last.Position, lost.Last.Frame, radius, generation, independentMapFix: outsideRadius);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                session.CheckMovementGeneration();
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4 || remaining <= session.ArrivalRadius)
                {
                    recoveryDistance = remaining;
                    stalledRecoveries = 0;
                }
                else if (++stalledRecoveries >= 3)
                {
                    if (triedMapStep) throw new WaypointStuckException("地图分段复核后仍连续无法向本点位前进，已停止。");
                    triedMapStep = true;
                    var fix = await Recover(current.Position, current.Frame, radius, generation, forceStep: true);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                    stalledRecoveries = 0;
                }
                if (current.Position is { } recoveredPos && recoveredPos.SameMap(target))
                    CheckProgressStall(recoveredPos.DistanceTo(target));
                motion = null;
                turns = stalledCalibrationSteps = 0;
                retryCalibration = false;
                context.Log($"已在新帧重新确认位置 ({current.Position!.X:F1}, {current.Position.Y:F1})，重新判断至当前点位的方向");
            }
            catch (MinimapUnavailableException)
            {
                // Outside continuous travel, only a brief heading-sync step may have moved the character.
                var fix = await Recover(current.Position!, current.Frame, 26, generation);
                if (fix is null) return _mapArrival!.Position;
                current = fix;
                motion = null;
                turns = stalledCalibrationSteps = 0;
                retryCalibration = false;
                var remaining = current.Position!.DistanceTo(target);
                if (recoveryDistance - remaining >= 4) { recoveryDistance = remaining; stalledRecoveries = 0; }
                else if (++stalledRecoveries >= 3) throw new WaypointStuckException("连续三次重新定位后仍未接近目标，已停止。");
                CheckProgressStall(remaining);
            }
            catch (FlightBlocked blocked)
            {
                try { current = await ClimbOverFlightObstacleAsync(blocked.At, blocked.Escalate, obstacle, token); }
                catch (ObservationInvalidatedException)
                {
                    await context.Execution.WaitAsync(token);
                    try
                    {
                        if (await RecoverMovingPosition(blocked.At, 0, false, JumpRadius)) return target;
                    }
                    catch (MinimapUnavailableException ex)
                    {
                        var anchor = await session.RecoverLocalAnchorAsync(blocked.At.Position!, blocked.At.Frame, JumpRadius, generation, token,
                            independentMapFix: ex is FlightRecoveryRadiusException);
                        var fix = await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation);
                        if (fix is null) return _mapArrival!.Position;
                        current = fix;
                    }
                }
                session.CheckMovementGeneration();
                if (current.Position is { } afterClimb && afterClimb.SameMap(target))
                    CheckProgressStall(afterClimb.DistanceTo(target));
                motion = null;
            }
            catch (BlockedAhead blocked)
            {
                try { current = await StepOverAsync(blocked.At, target, obstacle, token); }
                catch (ObservationInvalidatedException)
                {
                    await context.Execution.WaitAsync(token);
                    try
                    {
                        if (await RecoverMovingPosition(blocked.At, 0, false, JumpRadius)) return target;
                    }
                    catch (MinimapUnavailableException ex)
                    {
                        var anchor = await session.RecoverLocalAnchorAsync(blocked.At.Position!, blocked.At.Frame, JumpRadius, generation, token,
                            independentMapFix: ex is FlightRecoveryRadiusException);
                        var fix = await Recover(anchor.Position, anchor.World.Frame, 8, anchor.Generation);
                        if (fix is null) return _mapArrival!.Position;
                        current = fix;
                    }
                }
                session.CheckMovementGeneration();
                if (current.Position is { } afterObstacle && afterObstacle.SameMap(target))
                    CheckProgressStall(afterObstacle.DistanceTo(target));
                motion = null;
            }
            catch (ObservationInvalidatedException)
            {
                context.Input.ReleaseAll();
                motion = null; _turnGain = null; turns = stalledCalibrationSteps = 0; retryCalibration = false;
                await context.Execution.WaitAsync(token);
                session.CheckMovementGeneration();
                context.Log("移动观察失效，已松开 W，重新核对当前位置");
                try { if (await RecoverMovingPosition(current, 0, false, 26)) return target; }
                catch (MinimapUnavailableException ex)
                {
                    var fix = await Recover(current.Position!, current.Frame, 26, generation, independentMapFix: ex is FlightRecoveryRadiusException);
                    if (fix is null) return _mapArrival!.Position;
                    current = fix;
                }
                session.CheckMovementGeneration();
                if (current.Position is { } afterInvalidated && afterInvalidated.SameMap(target))
                    CheckProgressStall(afterInvalidated.DistanceTo(target));
            }
            catch (WaypointStuckException) when (!aiStuckAttempted && CloudVisionAdvisor.Shared.IsAvailable(context))
            {
                aiStuckAttempted = true;
                ReleaseCarriedHold();
                context.Input.ReleaseAll();
                var recovered = await TryAiStuckRecoveryAsync(current, token);
                if (!recovered) throw;
                // Give at most 12 seconds after a single AI-assisted evasion/dismissal to prove real progress.
                lastProgressAt = context.Execution.Elapsed - TimeSpan.FromSeconds(16);
                stalledRecoveries = 0;
                obstacle = new ObstacleAttempts();
                motion = null;
                turns = stalledCalibrationSteps = 0;
                retryCalibration = false;
                try { current = await LocateAsync("AI 脱困后重新定位", token, 150); }
                catch (NavigationException) { throw; }
            }
        }
        throw new WaypointStuckException("移动调整次数达到上限，尚未到达目标。");
    }

    private async Task<bool> TryAiStuckRecoveryAsync(NavigationObservation reference, CancellationToken token)
    {
        try
        {
            using var readBudget = context.Execution.CreateDeadline(token);
            readBudget.CancelAfter(TimeSpan.FromSeconds(3));
            var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), readBudget.Token)
                ?? reference.Frame;
            var advice = await CloudVisionAdvisor.Shared.AdviseStuckRecoveryAsync(fresh, session.Flying, token, context);
            if (advice is null || advice.Action == "skip")
            {
                if (advice is not null)
                    context.Log($"AI 视觉研判卡点不可直接绕过（{advice.ModelUsed}）：{advice.Reason}，按跳过流程继续");
                return false;
            }
            var actFrame = NavigationSession.Fresh(fresh) && context.Execution.IsObservationCurrent(fresh)
                ? fresh
                : await context.Frames.ReadForInputCheckAsync(fresh.SystemTimestamp, readBudget.Token) ?? fresh;
            switch (advice.Action)
            {
                case "dismiss_ui" when advice.ClickPoint is { } pt:
                    context.Log($"AI 视觉发现遮挡界面（{advice.ModelUsed}）：{advice.Reason}，尝试安全关闭 ({pt.X}, {pt.Y})");
                    await context.Input.ClickAsync(actFrame, pt, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
                    return true;
                case "press_escape":
                    context.Log($"AI 视觉发现异常界面（{advice.ModelUsed}）：{advice.Reason}，尝试按 Esc 关闭");
                    await context.Input.PressKeyAsync(actFrame, GameKey.Escape, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
                    return true;
                case "strafe_left":
                    context.Log($"AI 视觉建议向左横移绕障（{advice.ModelUsed}）：{advice.Reason}");
                    await context.Input.HoldKeyAsync(actFrame, GameKey.Left, TimeSpan.FromMilliseconds(450), token);
                    return true;
                case "strafe_right":
                    context.Log($"AI 视觉建议向右横移绕障（{advice.ModelUsed}）：{advice.Reason}");
                    await context.Input.HoldKeyAsync(actFrame, GameKey.Right, TimeSpan.FromMilliseconds(450), token);
                    return true;
                case "ascend":
                    context.Log($"AI 视觉建议拉高/跳跃越障（{advice.ModelUsed}）：{advice.Reason}");
                    if (session.Flying)
                        await HoldFlightClimbAsync(actFrame, TimeSpan.FromMilliseconds(2200), token);
                    else
                        using (await context.Input.BeginKeyHoldAsync(actFrame, GameKey.Jump, token))
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(550), token);
                    return true;
                default:
                    return false;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            context.Log($"AI 卡点脱困未执行：{ex.Message}");
            return false;
        }
    }

    internal static double PromptStopRadius(double arrivalRadius, bool flying) =>
        flying ? Math.Max(18.0, arrivalRadius + 6.0) : Math.Max(4.2, arrivalRadius + 1.5);

    private async Task FlushQueuedFlightLiftAsync(int generation, CancellationToken token)
    {
        if (!session.Flying || _queuedFlightLift is not { } pending) return;
        if (generation != context.Execution.Generation)
        {
            _queuedFlightLift = null;
            return;
        }
        ReleaseCarriedHold();
        var started = context.Execution.Elapsed;
        var label = pending.Key == GameKey.Jump ? "上升" : "下降";
        context.Log($"补执行排队中的飞行{label} {pending.Duration.TotalSeconds:0.#} 秒");
        try
        {
            var fresh = await LocateAsync($"补执行飞行{label}前确认画面", token, 0);
            await HoldFlightKeyAsync(fresh.Frame, pending.Key, pending.Duration, token);
            _queuedFlightLift = null;
        }
        catch (ObservationInvalidatedException)
        {
            var remaining = pending.Duration - (context.Execution.Elapsed - started);
            _queuedFlightLift = remaining > TimeSpan.FromMilliseconds(120) ? (pending.Key, remaining) : null;
            throw;
        }
    }

    private Task HoldFlightClimbAsync(FrameSnapshot startFrame, TimeSpan duration, CancellationToken token) =>
        HoldFlightKeyAsync(startFrame, GameKey.Jump, duration, token);

    private async Task HoldFlightKeyAsync(FrameSnapshot startFrame, GameKey key, TimeSpan duration, CancellationToken token)
    {
        using var liftSwitchSuspend = session.SuspendAmbientInput is { } suspendLift ? await suspendLift(token) : null;
        var frame = startFrame;
        using var liftHold = await context.Input.BeginKeyHoldAsync(frame, key, token);
        var stop = context.Execution.Elapsed + duration;
        while (context.Execution.Elapsed < stop)
        {
            var left = stop - context.Execution.Elapsed;
            if (left <= TimeSpan.FromMilliseconds(100))
            {
                await context.Execution.DelayAsync(left, token);
                break;
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
            using var readDeadline = context.Execution.CreateDeadline(token);
            readDeadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
            FrameSnapshot? next;
            try { next = await context.Frames.ReadForInputCheckAsync(frame.SystemTimestamp, readDeadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new ObservationInvalidatedException(expiredBeforeInput: true); }
            if (next is null || next.Id <= frame.Id || !frame.SameViewport(next))
                throw new ObservationInvalidatedException();
            await liftHold.RefreshAsync(next, token);
            frame = next;
        }
    }

    private async Task<NavigationObservation> ClimbOverFlightObstacleAsync(NavigationObservation blocked, bool escalate,
        ObstacleAttempts obstacle, CancellationToken token)
    {
        var duration = escalate ? TimeSpan.FromMilliseconds(3000) : TimeSpan.FromMilliseconds(1800);
        var pos = blocked.Position!;
        context.Log(escalate
            ? $"飞行再次遇障，在 ({pos.X:F1}, {pos.Y:F1}) 垂直拉升 {duration.TotalSeconds:0.#} 秒越障"
            : $"飞行遇障，在 ({pos.X:F1}, {pos.Y:F1}) 垂直拉升 {duration.TotalSeconds:0.#} 秒越障");
        var fresh = await LocateAsync("飞行拉升越障前确认画面", token, 0);
        await HoldFlightClimbAsync(fresh.Frame, duration, token);
        obstacle.Record(pos);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140), token);
        try { return await LocateAsync("飞行拉升越障后重新定位", token, 100); }
        catch (MinimapUnavailableException) { return fresh; }
    }

    private async Task<NavigationObservation> StepOverAsync(NavigationObservation blocked, MapPosition target, ObstacleAttempts obstacle,
        CancellationToken token, bool confirmedCalibrationStall = false)
    {
        var startingGeneration = context.Execution.Generation;
        var anchor = blocked.Position!;
        if (session.LandingDelay is { } landing && landing > TimeSpan.Zero) await context.Execution.DelayAsync(landing, token);
        bool NearObstacle(NavigationObservation o) => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8;
        await session.SetMovementModeAsync(MovementMode.Run, token);
        var at = await session.WaitAsync(o => o.Page == NavigationPage.World && NearObstacle(o),
            "越障前确认停步位置", token, 4, 250, NavigationStability.Position, observationOnly: true);
        at = await session.WaitAsync(o => NearObstacle(o) && o.FacingDegrees is not null,
            "越障按键前复核坐标和朝向", token, 2, 0, minimapOnly: true, requestFreshFrame: true);
        anchor = at.Position!;
        if (anchor.DistanceTo(target) <= session.ArrivalRadius || at.FacingDegrees is not { } facing
            || !confirmedCalibrationStall && NeedsCourseCorrection(CameraSteering.Difference(CameraSteering.Bearing(anchor, target), facing - 90),
                anchor.DistanceTo(target), 25, session.ArrivalRadius))
            return at;
        var lastAirborne = at;
        using (var forward = await context.Input.BeginKeyHoldAsync(at.Frame, GameKey.Forward, token))
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
            var approach = await session.WaitAsync(o => o.Position is { } p && p.SameMap(anchor) && p.DistanceTo(anchor) <= 8,
                "助跑后核对位置", token, .5, 0, minimapOnly: true, requestFreshFrame: true);
            // A clear approach can already resolve a calibration stall before any jump is needed.
            if (confirmedCalibrationStall && anchor.DistanceTo(approach.Position!) >= 1.2) return approach;
            await forward.RefreshAsync(approach.Frame, token);
            var takeoff = approach.Position!;
            var doubleJump = obstacle.NextIsDouble(takeoff, target);
            await session.JumpAsync(forward, approach.Frame, token, doubleJump);
            obstacle.Record(takeoff);
            context.Log($"近点受阻，在 ({takeoff.X:F1}, {takeoff.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
            var jumpGeneration = context.Execution.Generation;
            if (jumpGeneration != startingGeneration) throw new ObservationInvalidatedException();
            var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(850);
            while (context.Execution.Elapsed < until)
            {
                var moving = await session.WaitAsync(o => PlausibleJumpPosition(anchor, lastAirborne, o),
                    "越障行进定位", token, .6, 0, minimapOnly: true, requestFreshFrame: true);
                if (context.Execution.Generation != jumpGeneration) throw new ObservationInvalidatedException();
                lastAirborne = moving;
                if (moving.Position!.DistanceTo(target) <= session.ArrivalRadius || moving.Position.DistanceTo(anchor) >= 15) break;
                await forward.RefreshAsync(moving.Frame, token);
            }
        }
        NavigationObservation landed;
        try
        {
            landed = await session.WaitAsync(o => PlausibleJumpPosition(anchor, lastAirborne, o),
                "跳跃后松开W并原地重新定位", token, 5, 500, NavigationStability.Stationary, minimapOnly: true, observationOnly: true);
        }
        catch (NavigationWaitTimeoutException)
        {
            var fix = await session.RecoverLocalAnchorAsync(lastAirborne.Position!, lastAirborne.Frame, JumpRadius, startingGeneration, token);
            if (!WithinJumpRadius(anchor, fix.Position))
                throw new NavigationException("地区地图未确认角色位于本次跳跃的落点范围内。");
            landed = fix.World with { Position = fix.Position, FacingDegrees = fix.FacingDegrees };
        }
        var position = landed.Position!;
        context.Log(anchor.DistanceTo(target) - position.DistanceTo(target) >= 1
            ? "越障后已接近目标，继续导航" : "越障后仍在原地，重新确认通行方向");
        return landed;
    }

    internal static bool PlausibleJumpPosition(MapPosition takeoff, NavigationObservation previous, NavigationObservation current)
    {
        if (previous.Position is not { } last || current.Position is not { } next ||
            !WithinJumpRadius(takeoff, next) || !last.SameMap(next) || !current.Frame.SameViewport(previous.Frame)) return false;
        var elapsed = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
        return elapsed > 0 &&
            next.DistanceTo(last) <= Math.Clamp(5 + elapsed * 110, 8, JumpRadius);
    }

    internal sealed class ObstacleAttempts
    {
        private MapPosition? _takeoff;
        private int _count;

        public bool NextIsDouble(MapPosition position, MapPosition target, bool flying = false)
        {
            // Progress or a distinct location starts a new obstacle. While flying, sliding sideways
            // along a curved cliff face can shave 10-15px off target distance without clearing it, so
            // require >= 25px of net target progress or >= 75px displacement (a genuinely new obstacle).
            var reset = _takeoff is null || !_takeoff.SameMap(position)
                || (flying
                    ? (_takeoff.DistanceTo(target) - position.DistanceTo(target) >= 25
                        || _takeoff.DistanceTo(position) >= 75)
                    : (_takeoff.DistanceTo(position) >= 6 || _takeoff.DistanceTo(target) - position.DistanceTo(target) >= 3));
            if (reset)
                _count = 0;
            if (_count >= 2) throw new WaypointStuckException(flying
                ? "飞行遇障连续两次拉升后仍未接近目标，自动触发脱困或跳过该点位。"
                : "同一障碍连续两次越障后仍未接近目标，建议在通行处补录点位。");
            return _count == 1;
        }

        public void Record(MapPosition takeoff)
        {
            _takeoff = takeoff;
            _count++;
        }
    }

    private Task<NavigationObservation> LocateAsync(string step, CancellationToken token, double stable = 0) =>
        session.LocateMinimapAsync(step, token, stable, observationOnly: true);

    private async Task<NavigationObservation> FreshAsync(NavigationObservation current, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(current.Frame)) throw new ObservationInvalidatedException();
        if (NavigationSession.Fresh(current.Frame, 350)) return current;
        var fresh = await session.LocateMinimapAsync("行动前重新定位", token, requestFreshFrame: true);
        if (current.Position!.DistanceTo(fresh.Position!) > 2) throw new ObservationInvalidatedException();
        return fresh;
    }

    // The HUD arrow follows the rider, while the mouse sets the camera immediately.
    internal static bool NeedsCourseCorrection(double errorDegrees, double distance, double angularTolerance, double radius)
    {
        var angle = Math.Abs(errorDegrees);
        if (!double.IsFinite(angle)) return true;
        if (angle <= angularTolerance) return false;
        // Apply the arrival circle to the choice to steer, not the duration of an ongoing mount turn.
        if (angle >= 90 || !double.IsFinite(distance) || distance <= 0) return true;

        var crossTrackDistance = distance * Math.Sin(angle * Math.PI / 180);
        return crossTrackDistance > radius;
    }

    private static bool NearFlightTarget(double distance, double radius, double speed) =>
        distance <= radius + Math.Clamp(speed * .22, 5, 15);

    internal static double FlowSwitchRadius(bool flying, double arrivalRadius, double speed) =>
        flying ? arrivalRadius + (double.IsFinite(speed) ? Math.Clamp(speed * 0.25, 6, 18) : 6) : arrivalRadius + 6;

    internal static (bool ShouldSteer, bool ShouldBreak, int DeltaX) EvaluateFlightCruiseSteering(
        double errorDegrees, double arrowErrorDegrees, double distance, double arrivalRadius, double? turnGain, int divergingSteers)
    {
        if (!double.IsFinite(errorDegrees) || !double.IsFinite(distance))
            return (false, true, 0);
        var absErr = Math.Abs(errorDegrees);
        // Human-like deadband (6.5 deg): fly straight without constant zig-zag corrections.
        if (!NeedsCourseCorrection(errorDegrees, distance, 6.5, arrivalRadius))
            return (false, false, 0);
        if (turnGain is not { } g || !double.IsFinite(g) || Math.Abs(g) is < 0.03 or > 2.0)
            return (false, NeedsCourseCorrection(errorDegrees, distance, 12, arrivalRadius), 0);
        if (absErr > 52 || !double.IsFinite(arrowErrorDegrees) || Math.Abs(arrowErrorDegrees) > 58 || divergingSteers >= 3)
            return (false, true, 0);
        if (absErr >= 6.5 && absErr <= 52)
        {
            // Gentle 0.45 damping avoids mount turn-inertia overshoot and left-right oscillation.
            var dx = Math.Clamp((int)Math.Round(Math.Clamp(errorDegrees, -24, 24) / g * 0.45), -135, 135);
            return dx != 0 ? (true, false, dx) : (false, false, 0);
        }
        return (false, false, 0);
    }

    internal static double BlendCruiseError(double trackError, double? arrowSignedError, double travelledPixels)
    {
        if (arrowSignedError is not { } arrow || !double.IsFinite(arrow))
            return trackError;
        if (!double.IsFinite(trackError) || travelledPixels < 14.0)
            return arrow;
        // Anchor on the steady arrow heading while blending long-baseline track to cancel crosswind/drift.
        return 0.65 * arrow + 0.35 * trackError;
    }

    private MountHud? _mountHud;
    private bool ConfirmedFlight(FrameSnapshot frame) => MountHud.CanRead(frame) && session.HasTravelHud(frame)
        && (_mountHud ??= new MountHud()).IsFlying(frame);

    private async Task<NavigationObservation> LocateAfterResumeAsync(MapPosition target, CancellationToken token)
    {
        var checkDrift = session.Flying && _checkFlightDrift;
        NavigationObservation? start = null;
        var forwardSamples = 0;
        var drifting = false;
        var sawPosition = false;
        bool Located(NavigationObservation sample)
        {
            if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || sample.HasPendingPosition ||
                sample.Position is not { } fix) return false;
            sawPosition = true;
            if (!fix.SameMap(target)) throw new NavigationException("恢复移动时地图、层级或坐标版本已变化，已停止。");
            return !session.Flying || ConfirmedFlight(sample.Frame);
        }
        bool StillFlying(NavigationObservation sample)
        {
            if (!Located(sample) || sample.FacingDegrees is not { } arrow)
            {
                start = null;
                forwardSamples = 0;
                return false;
            }
            if (start is null) { start = sample; return false; }
            var seconds = (sample.Frame.SystemTimestamp - start.Frame.SystemTimestamp).TotalSeconds;
            if (seconds < .12) return false;
            var distance = start.Position!.DistanceTo(sample.Position!);
            var bearing = CameraSteering.Bearing(start.Position, sample.Position!);
            start = sample;
            var forward = seconds <= .9 && distance >= 2.5 && FlightDisplacementPlausible(distance, seconds)
                && Math.Abs(CameraSteering.Difference(bearing, arrow - 90)) <= 25;
            forwardSamples = forward ? forwardSamples + 1 : 0;
            drifting = forwardSamples >= 2;
            return drifting;
        }
        NavigationObservation current;
        try
        {
            current = await session.WaitAsync(Located, "恢复移动后重新定位", token, 5, 350,
                NavigationStability.Position, minimapOnly: true, requestFreshFrame: true,
                acceptImmediately: checkDrift ? StillFlying : null);
        }
        catch (NavigationWaitTimeoutException error) when (!sawPosition && !checkDrift)
        {
            throw new MinimapUnavailableException(error.Message);
        }
        if (drifting)
        {
            // Only a new, same-map flight observation may authorize this one tap after input has resumed.
            if (!NavigationSession.Fresh(current.Frame)) throw new NavigationException("复核飞行时画面已过期，未发送移动输入。");
            await context.Input.HoldKeyAsync(current.Frame, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
            _checkFlightDrift = false;
            context.Log("恢复后确认飞行坐骑仍在前进，已短按 W 尝试取消自动飞行，重新确认位置");
            current = await session.WaitAsync(Located, "取消自动飞行后确认停稳", token, 5, 350,
                NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
        }
        _checkFlightDrift = false;
        return current;
    }

    private static async Task<bool> BrakeNearTargetAsync(TaskContext context, NavigationSession session,
        NavigationObservation last, MapPosition target, int generation, bool longHold, double speed, CancellationToken token)
    {
        if (generation != context.Execution.Generation || token.IsCancellationRequested) return false;
        if (!longHold && (last.Position is not { } position || !position.SameMap(target) ||
            !NearFlightTarget(position.DistanceTo(target), session.ArrivalRadius, speed))) return false;
        var releasedAt = Stopwatch.GetElapsedTime(0);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(50), token);
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(600));
        FrameSnapshot? fresh;
        try { fresh = await context.Frames.ReadForInputCheckAsync(releasedAt, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        if (fresh is null || fresh.SystemTimestamp <= releasedAt || !fresh.SameViewport(last.Frame) || !NavigationSession.Fresh(fresh) ||
            generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(fresh) ||
            !session.HasTravelHud(fresh)) return false;
        await context.Input.HoldKeyAsync(fresh, GameKey.Forward, TimeSpan.FromMilliseconds(50), token);
        return true;
    }

    // Consecutive fixes include a few pixels of registration jitter even at very short frame intervals.
    internal static bool FlightDisplacementPlausible(double distance, double seconds) =>
        seconds > 0 && distance <= 8 + 180 * seconds;

    internal static int FlightTurnDuration(double angle) =>
        (int)Math.Clamp(Math.Round(Math.Abs(angle) * 750 / 180), 220, 700);

    // Only samples captured under this W hold may confirm a turn. A stable but off-course
    // probe can calibrate the mouse without committing to straight flight.
    internal sealed class FlightTurnWindow(double angle, bool released = false)
    {
        private readonly List<(TimeSpan At, MapPosition Fix, double? Arrow)> _samples = [];
        private long? _lastId;
        private TimeSpan _lastTime;
        internal double Angle => angle;
        internal double? SettledHeading { get; private set; }
        internal bool Follow { get; private set; }
        internal bool CanCruiseCorrect { get; private set; }
        internal bool ByMovement { get; private set; }
        internal int Count => _samples.Count;
        internal double SpanMs => Count < 2 ? 0 : (_samples[^1].At - _samples[0].At).TotalMilliseconds;

        internal bool Observe(long id, TimeSpan elapsed, MapPosition fix, double? heading, MapPosition target, double radius,
            bool allowCruiseCorrect = false, double speed = 35, double frameAgeMs = 0)
        {
            if ((!released && elapsed.TotalMilliseconds < 260) || id == _lastId || elapsed <= _lastTime) return false;
            if ((elapsed - _lastTime).TotalMilliseconds > 450) _samples.Clear();
            _lastId = id;
            _lastTime = elapsed;
            var arrow = heading is { } h && double.IsFinite(h) ? h : (double?)null;
            if (Count > 0 && _samples[^1].Arrow.HasValue != arrow.HasValue) _samples.Clear();
            if (arrow is { } value)
            {
                var conflict = _samples.FindLastIndex(s => Math.Abs(CameraSteering.Difference(value, s.Arrow!.Value)) > 8);
                if (conflict >= 0) _samples.RemoveRange(0, conflict + 1);
            }
            _samples.Add((elapsed, fix, arrow));
            while (Count > 3 && (elapsed - _samples[1].At).TotalMilliseconds >= (arrow.HasValue ? 200 : 450))
                _samples.RemoveAt(0);
            if (Count < 3 || SpanMs < 200) return false;

            var origin = _samples[0].Fix;
            var distance = fix.DistanceTo(target);
            var travelled = origin.DistanceTo(fix);
            var bearing = CameraSteering.Bearing(fix, target);
            var track = CameraSteering.Bearing(origin, fix);
            bool Aligned(double direction) =>
                !NeedsCourseCorrection(CameraSteering.Difference(bearing, direction), distance, 8, radius);

            if (arrow is { } measured)
            {
                // A slow sweep can stay inside the spread bound while still moving in one direction.
                if (Math.Abs(CameraSteering.Difference(measured, _samples[0].Arrow!.Value)) > 3) return false;
                // Ignore tiny displacements dominated by registration jitter.
                if (travelled >= 4 && Math.Abs(CameraSteering.Difference(track, measured)) > 25) return false;
                SettledHeading = measured;
                Follow = Aligned(measured) && (travelled < 4 ||
                    (distance < origin.DistanceTo(target) && !NeedsCourseCorrection(
                        CameraSteering.Difference(bearing, track), distance, 18, radius)));
                var residualArrowErr = Math.Abs(CameraSteering.Difference(bearing, measured));
                var trackErr = Math.Abs(CameraSteering.Difference(bearing, track));
                var arrowTrackDiff = Math.Abs(CameraSteering.Difference(track, measured));
                CanCruiseCorrect = !Follow && allowCruiseCorrect
                    && residualArrowErr <= 20
                    && travelled >= 4
                    && distance < origin.DistanceTo(target)
                    && trackErr <= 22
                    && arrowTrackDiff <= 15
                    && distance >= Math.Max(90, 2.5 * Math.Clamp(speed, 15, 180))
                    && frameAgeMs <= 350;
                return true;
            }

            // No arrow: two independent legs must agree. Never learn mouse sensitivity from drift.
            if (travelled < 10 || !Aligned(track) || distance >= origin.DistanceTo(target)) return false;
            foreach (var (_, mid, _) in _samples)
            {
                if (origin.DistanceTo(mid) < 4 || mid.DistanceTo(fix) < 4) continue;
                if (Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(origin, mid), CameraSteering.Bearing(mid, fix))) > 8) continue;
                ByMovement = Follow = true;
                SettledHeading = track;
                return true;
            }
            return false;
        }
    }

    private async Task<NavigationObservation?> ConfirmReleasedTurnAsync(NavigationObservation released, MapPosition target,
        CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var window = new FlightTurnWindow(0, released: true);
        var start = released.Frame.SystemTimestamp;
        try
        {
            var stable = await session.WaitAsync(o =>
                o.Page == NavigationPage.World && !o.IsAnchorRelative && !o.HasPendingPosition &&
                o.Position is { } p && p.SameMap(target) && released.Position!.DistanceTo(p) <= 2.5 &&
                o.FacingDegrees is { } direction && NavigationSession.Fresh(o.Frame) &&
                window.Observe(o.Frame.Id, o.Frame.SystemTimestamp - start,
                    p, direction - 90, target, session.ArrivalRadius),
                "松键后复核飞行校准朝向", token, 1.1, 0, minimapOnly: true, requestFreshFrame: true);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            return stable;
        }
        catch (NavigationWaitTimeoutException)
        {
            context.Log("飞行转向未停稳，放弃本次校准");
            return null;
        }
    }

    private static async Task<NavigationObservation?> ObserveFlightTurnAsync(TaskContext context, NavigationSession session,
        NavigationObservation world, MapPosition target, FlightTurnWindow turn, IContinuousKeyHold held,
        TimeSpan pressedAt, double speed, CancellationToken token, bool allowCruiseCorrect = false)
    {
        var generation = context.Execution.Generation;
        var previous = world;
        NavigationObservation? lastFix = null;
        var reason = "未稳定";
        var maxMs = FlightTurnDuration(turn.Angle) + 1250;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(maxMs));
        try
        {
            while (true)
            {
                var next = await session.WaitAsync(_ => true, "飞行转向复核位置", budget.Token, .65, 0,
                    minimapOnly: true, requestFreshFrame: true, capturedAfter: pressedAt);
                if (context.Execution.Generation != generation || !next.Frame.SameViewport(world.Frame))
                    throw new ObservationInvalidatedException();
                if (next.Page != NavigationPage.World || next.Position is not { } fix || next.HasPendingPosition
                    || !NavigationSession.Fresh(next.Frame))
                    throw new MinimapUnavailableException("飞行转向定位暂不可用，已停步重新定位。");
                if (!fix.SameMap(target)) throw new NavigationException("飞行期间地图发生变化，已松开 W。");
                var delta = (next.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (previous.Position is { } prior && (!prior.SameMap(fix)
                    || !FlightDisplacementPlausible(prior.DistanceTo(fix), delta)))
                    throw new MinimapUnavailableException("飞行转向坐标不连续，已停步重新定位。");
                lastFix = next;
                var distance = fix.DistanceTo(target);
                if (distance <= session.ArrivalRadius) { reason = "进入到点范围"; break; }
                if (NearFlightTarget(distance, session.ArrivalRadius, speed) &&
                    previous.Position!.DistanceTo(target) - distance > .5)
                {
                    reason = "接近目标，松键复核";
                    break;
                }
                budget.Token.ThrowIfCancellationRequested();
                if (!next.IsAnchorRelative && turn.Observe(next.Frame.Id, next.Frame.SystemTimestamp - pressedAt, fix,
                    next.FacingDegrees - 90, target, session.ArrivalRadius,
                    allowCruiseCorrect: allowCruiseCorrect, speed: speed, frameAgeMs: NavigationSession.Age(next.Frame).TotalMilliseconds))
                {
                    reason = turn.ByMovement ? "位移方向稳定" : turn.Follow ? "朝向稳定" : turn.CanCruiseCorrect ? "朝向稳定，接入巡航纠偏" : "朝向稳定，仍需修正";
                    break;
                }
                previous = next;
                await held.RefreshAsync(next.Frame, budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (NavigationWaitTimeoutException) { reason = "未取得新定位"; }
        token.ThrowIfCancellationRequested();
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        var distanceText = lastFix?.Position is { } point ? $"距目标 {point.DistanceTo(target):F1}px" : "未取得新坐标";
        context.Log($"飞行转向：初始偏角 {turn.Angle:F1}°，W {(Stopwatch.GetElapsedTime(0) - pressedAt).TotalMilliseconds:F0}ms，{distanceText}，{reason}，{turn.Count} 帧/{turn.SpanMs:F0}ms");
        return lastFix;
    }

    internal static async Task<NavigationObservation?> FlyTurnStepAsync(TaskContext context, NavigationSession session,
        NavigationObservation world, MapPosition target, double cameraBearing, double turnAngle, CancellationToken token)
    {
        if (world.Position is { } start && start.SameMap(target) && start.DistanceTo(target) <= session.ArrivalRadius)
            return world;

        var generation = context.Execution.Generation;
        NavigationObservation? lastFix = null;
        var held = await context.Input.BeginKeyHoldAsync(world.Frame, GameKey.Forward, token);
        var started = context.Execution.Elapsed;
        var refreshExpired = false;
        try
        {
            lastFix = await ObserveFlightTurnAsync(context, session, world, target, new(turnAngle), held,
                Stopwatch.GetElapsedTime(0), 35, token);
        }
        catch (MovementFrameTimeoutException) { refreshExpired = true; }
        finally
        {
            held.Dispose();
            var heldFor = context.Execution.Elapsed - started;
            await BrakeNearTargetAsync(context, session, lastFix ?? world, target, generation,
                heldFor >= TimeSpan.FromSeconds(3), 0, token);
        }
        if (refreshExpired)
        {
            token.ThrowIfCancellationRequested();
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            context.Log("飞行转向续按超时，已松开 W，重新确认位置和朝向");
            var reference = (lastFix ?? world);
            var releasedAt = Stopwatch.GetElapsedTime(0);
            try
            {
                var pose = await session.WaitAsync(o => o.Page == NavigationPage.World && !o.IsAnchorRelative &&
                    o.Position is { } p && p.SameMap(target) && reference.Position!.DistanceTo(p) <= 90 &&
                    o.FacingDegrees is double heading && double.IsFinite(heading) && o.Frame.SameViewport(world.Frame),
                    "松键后确认新的飞行位置与朝向", token, 2, 150, NavigationStability.Position,
                    minimapOnly: true, requestFreshFrame: true, capturedAfter: releasedAt);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                context.Log($"飞行转向已重新定位，朝向 {pose.FacingDegrees:F1}°，距原目标 {pose.Position!.DistanceTo(target):F1}");
                return pose;
            }
            catch (NavigationWaitTimeoutException)
            {
                throw new MinimapUnavailableException("松键后未确认飞行位置和朝向，改用地区地图复核。");
            }
        }

        return lastFix;
    }

    private async Task<(NavigationObservation, ForwardMotion)> ForwardAsync(NavigationObservation current, MapPosition target, CancellationToken token,
        ForwardMotion? previousMotion = null, double? cameraBearing = null, double? turnAngle = null, bool gentleCalibration = false)
    {
        var origin = current;
        var generation = context.Execution.Generation;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (session.Mounted || !NavigationSession.Fresh(current.Frame, 1500)) current = await FreshAsync(current, token);
            var bearing = cameraBearing ?? CameraSteering.Bearing(current.Position!, target);
            var angle = turnAngle ?? (current.FacingDegrees is { } arrow ? CameraSteering.Difference(bearing, arrow - 90) : 90);
            var syncDuration = session.Flying ? FlightTurnDuration(angle) : session.Mounted
                ? (int)Math.Clamp((current.Position!.DistanceTo(target) - 3) / Math.Max(.035, previousMotion?.PixelsPerMillisecond ?? .035), 55, 1000)
                : previousMotion is not null && current.Position!.DistanceTo(target) > 16
                    ? (int)Math.Clamp((current.Position.DistanceTo(target) - 4) / Math.Max(.06, previousMotion.PixelsPerMillisecond), 120, 500)
                    : 120;
            if (gentleCalibration)
                syncDuration = Math.Min(syncDuration, current.Position!.DistanceTo(target) <= Math.Max(16, session.ArrivalRadius + 6) ? 60 : 100);
            if (session.Flying)
            {
                current = await FlyTurnStepAsync(context, session, current, target, bearing, angle, token) ?? current;
            }
            else if (session.Mounted)
            {
                using var hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, token);
                var until = context.Execution.Elapsed + TimeSpan.FromMilliseconds(syncDuration);
                while (context.Execution.Elapsed < until)
                {
                    current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                        "骑乘短步同步朝向", token, .65, 0, minimapOnly: true, requestFreshFrame: true);
                    await hold.RefreshAsync(current.Frame, token);

                }
            }
            else
            {
                var inputFrame = await session.ShortStepFrameAsync(current, token);
                await context.Input.HoldKeyAsync(inputFrame, GameKey.Forward, TimeSpan.FromMilliseconds(syncDuration), token);
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            try { current = await LocateAsync("短步后等待位置稳定", token, 200); }
            catch (MinimapUnavailableException ex) when (session.Flying)
            {
                throw new TravelFixLost(current, previousMotion?.PixelsPerMillisecond * 1000 ?? 35,
                    ex.Message, releaseRadius: 90);
            }
            if (session.Flying && current.Position!.DistanceTo(target) <= session.ArrivalRadius)
                return (current, previousMotion ?? new ForwardMotion(bearing, .035));
            NavigationObservation? facing = null;
            using (var deadline = context.Execution.CreateDeadline(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(2.6));
                try
                {
                    facing = await session.WaitAsync(o => o.Position is not null && o.FacingDegrees is not null,
                        "确认短步后的稳定朝向", deadline.Token, 3, 200, NavigationStability.Facing, minimapOnly: true, observationOnly: true);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            current = facing ?? await LocateAsync("朝向暂未确认，重新定位", token);
            var displacement = origin.Position!.DistanceTo(current.Position!);
            if (displacement > (session.Mounted ? 160 : 35)) throw new NavigationException("短步期间坐标发生不可信跳变，已停止。");
            if (facing?.FacingDegrees is { } heading)
            {
                // Heading confirmation does not require travel. Speed is updated from actual continuous motion later.
                var motion = new ForwardMotion(CameraSteering.Difference(heading - 90, 0), previousMotion?.PixelsPerMillisecond ?? .015);
                context.Log($"短步朝向确认：累计位移 {displacement:F2}px，前进方向 {motion.Heading:F1}°");
                return (current, motion);
            }
            if (displacement >= 1.2)
            {
                var measured = ForwardMotion.Measure(origin.Position!, current.Position!, (attempt + 1) * syncDuration);
                context.Log($"箭头暂未确认，使用累计步行位移 {displacement:F2}px 确认方向 {measured.Heading:F1}°");
                return (current, measured);
            }
            if (attempt == 0) context.Log("箭头持续不清晰且位移不足以判断方向，重新定位后仅补一次短步同步");
        }
        throw new NavigationException("两次短步后箭头方向仍不清晰，累计位移也不足以确认方向；已停止，未判定为障碍。");
    }

    // Count from capture, including recognition time. Reserve one capture and recognition
    // cycle before the held movement must be released for an expired position.
    internal static TimeSpan TravelObservationDelay(TimeSpan interval, TimeSpan sampleAge, TimeSpan fixAge, TimeSpan limit) =>
        TimeSpan.FromMilliseconds(Math.Max(0, Math.Min((interval - sampleAge).TotalMilliseconds,
            (limit - fixAge).TotalMilliseconds - 320)));

    internal const int NearTravelMilliseconds = 150;
    internal const int FarTravelMilliseconds = 450;
    internal const int FlightFixGapMilliseconds = 1200;
    internal static double TravelLimit(bool flying, bool missedOnce) => missedOnce ? 1.22 : flying ? 1.0 : .77;

    // Allow an in-flight read to finish just past the normal fix deadline, before the cloud key expires.
    internal static double TravelReadTimeout(bool flying, double limit, double remaining) =>
        flying ? Math.Min(.8, remaining + (limit == TravelLimit(true, false) ? .05 : 0)) : Math.Min(.55, remaining);

    internal static bool CanBridgeFlightMiss(double remaining, double radius, double speed, double headingError, double headingTolerance = 12) =>
        remaining > radius + Math.Max(0, speed) * 1.22 && !NeedsCourseCorrection(headingError, remaining, headingTolerance, radius);

    // On launch the first small displacement can be dominated by position jitter.
    // Accumulate it only while fresh fixes approach the target and the arrow agrees.
    internal static bool AccumulateFlightStart(double travelled, double elapsed, double arrowError,
        double distance, double previousDistance, double radius) =>
        travelled < 12 && elapsed < 1.05 && distance > 2 * radius && distance < previousDistance &&
        double.IsFinite(arrowError) && arrowError <= 12;

    internal static bool FlightTrackNeedsCorrection(double error, double arrowError, double distance,
        double radius, bool newDisplacement, ref int pendingDirection)
    {
        if (!NeedsCourseCorrection(error, distance, 12, radius))
        {
            pendingDirection = 0;
            return false;
        }
        if (Math.Abs(error) > 18 || NeedsCourseCorrection(arrowError, distance, 12, radius)) return true;
        if (!newDisplacement) return false;
        int direction = Math.Sign(error);
        bool confirmed = pendingDirection == direction;
        pendingDirection = direction;
        return confirmed;
    }

    internal static bool FreshFlightContinuation(NavigationObservation previous, NavigationObservation current, TimeSpan now)
    {
        var gap = current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp;
        return previous.Position is { } before && current.Page == NavigationPage.World && current.Position is { } after
            && !current.HasPendingPosition && !current.IsAnchorRelative && before.SameMap(after)
            && previous.Frame.SameViewport(current.Frame) && current.Frame.Id > previous.Frame.Id
            && current.Frame.IsFreshForNavigation(now) && gap.TotalMilliseconds <= FlightFixGapMilliseconds
            && FlightDisplacementPlausible(before.DistanceTo(after), gap.TotalSeconds);
    }

    internal static NavigationObservation SelectNearFix(NavigationObservation newest, NavigationObservation? prior, bool onWorldHud)
    {
        if (newest.Position is not null || prior?.Position is not { } position || !onWorldHud
            || newest.Page is not (NavigationPage.Unknown or NavigationPage.World)
            || newest.DisplayedMapId is { } map && map != position.MapId
            || !prior.Frame.SameViewport(newest.Frame) || newest.Frame.Id <= prior.Frame.Id)
            return newest;
        var gap = newest.Frame.SystemTimestamp - prior.Frame.SystemTimestamp;
        return gap > TimeSpan.Zero && gap <= TimeSpan.FromMilliseconds(NearTravelMilliseconds) ? prior : newest;
    }

    private async Task<(NavigationObservation Fix, FrameSnapshot Latest)> ReadTravelAsync(bool far,
        FrameSnapshot lastSample, NavigationObservation previous, TimeSpan inputAt, double ageLimit, CancellationToken token,
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? flightReader, Action? beforeCapture)
    {
        // Sample near movement in chronological order so the terrain matcher never consumes frames backwards.
        var count = far ? 1 : 3;
        var interval = context.SmoothHumanizedMode
            ? (far ? 140 : 100)
            : (far ? FarTravelMilliseconds : NearTravelMilliseconds);
        var generation = context.Execution.Generation;
        NavigationObservation? fix = null;
        var latest = lastSample;
        for (var index = 1; index <= count; index++)
        {
            var due = TimeSpan.FromMilliseconds(interval * index / count);
            var wait = TravelObservationDelay(due, NavigationSession.Age(lastSample),
                NavigationSession.Age(previous.Frame), TimeSpan.FromSeconds(ageLimit));
            if (wait > TimeSpan.Zero) await context.Execution.DelayAsync(wait, token);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var remaining = ageLimit - NavigationSession.Age(previous.Frame).TotalSeconds;
            if (remaining <= 0) throw new NavigationException("上一张前进定位帧已过期");
            var dueAt = lastSample.SystemTimestamp + due;
            var now = Stopwatch.GetElapsedTime(0);
            var after = dueAt < now ? dueAt : now;
            if (after < latest.SystemTimestamp) after = latest.SystemTimestamp;
            if (after < inputAt) after = inputAt;
            // Keep the capture cadence. A fresh HUD can renew the flight hold before terrain matching finishes.
            var timeout = TravelReadTimeout(flightReader is not null, ageLimit, remaining);
            beforeCapture?.Invoke();
            var observation = await session.WaitAsync(_ => true, "持续前进定位", token, timeout, 0,
                minimapOnly: true, requestFreshFrame: true, capturedAfter: after, observe: flightReader);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            latest = observation.Frame;
            var mayReuse = !far && observation.Position is null && session.HasTravelHud(latest);
            fix = SelectNearFix(observation, fix, mayReuse);
            if (fix.Position is null && !mayReuse || latest.SystemTimestamp - lastSample.SystemTimestamp >= TimeSpan.FromMilliseconds(interval))
                break;
        }
        return (fix!, latest);
    }

    private async Task<(NavigationObservation Current, ForwardMotion Motion, bool CarriedForward)> TravelAsync(
        NavigationObservation current, MapPosition target, ForwardMotion motion, double? gain, MovementMode mode,
        ObstacleAttempts obstacle, CancellationToken token, FlightTurnWindow? turnWindow = null, bool flowThrough = false,
        Action? releaseTurnSwitchSuspend = null, double? effectiveArrivalRadius = null,
        Func<FrameSnapshot, bool>? stopWhenPromptVisible = null, bool groundTurnGrace = false)
    {
        var arrivalRadius = effectiveArrivalRadius is { } r && r > 0 ? r : session.ArrivalRadius;
        var smoothOpenWorldGround = context.SmoothHumanizedMode && !session.Mounted && target.MapId != HomeSceneReader.MapId;
        var generation = context.Execution.Generation;
        var adoptingCarried = context.SmoothHumanizedMode && turnWindow is null
            && _carriedHold is not null && _carriedHoldGeneration == generation;
        var handoffInitialError = adoptingCarried
            ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position!, target), motion.Heading))
            : 0;
        var handoffArrowGraceUsed = false;
        if (!adoptingCarried)
        {
            ReleaseCarriedHold();
            current = await FreshAsync(current, token);
        }
        else if (!context.Execution.IsObservationCurrent(current.Frame))
        {
            ReleaseCarriedHold();
            throw new ObservationInvalidatedException();
        }
        var checkpoint = current;
        var progress = new ForwardProgress(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target),
            session.Flying ? _measuredFlightSpeed : null);
        var previous = current;
        var missedOnce = false;
        var lastObservation = current.Frame;
        var lastTurn = adoptingCarried ? _carriedLastTurn : current.Frame.SystemTimestamp;
        (int Dx, double Heading)? pendingTurn = null;
        int pendingFlightDirection = 0;
        int divergingFlightSteers = 0;
        double lastFlightSteerAbsError = double.PositiveInfinity;
        var groundTurnGraceUntil = groundTurnGrace ? current.Frame.SystemTimestamp + TimeSpan.FromMilliseconds(480) : TimeSpan.MinValue;
        bool startingFlight = session.Flying && !adoptingCarried;
        bool inPostTurnCruise = false;
        int postTurnSteersLeft = 0;
        TimeSpan postTurnDeadline = TimeSpan.Zero;
        double postTurnBestError = double.PositiveInfinity;
        GameKey? auxLiftKey = null;
        TimeSpan auxLiftUntil = TimeSpan.Zero;
        IDisposable? auxSwitchSuspend = null;
        bool glideClimbUsed = false;
        double glideClimbStartDistance = double.PositiveInfinity;
        void LogTravelTurn(NavigationObservation result)
        {
            if (pendingTurn is not { } turn || result.Frame.SystemTimestamp - lastTurn < TimeSpan.FromMilliseconds(150)
                || result.FacingDegrees is not { } facing) return;
            context.Log($"行进微调结果：鼠标 dx={turn.Dx}，{turn.Heading:F1}° → {CameraSteering.Difference(facing - 90, 0):F1}°");
            pendingTurn = null;
        }
        var loggedAt = current.Frame.SystemTimestamp;
        var speed = mode == MovementMode.Walk ? Math.Min(15, motion.PixelsPerMillisecond * 1000) : motion.PixelsPerMillisecond * 1000;
        var moveToken = token;
        TimeSpan? heldSince = null;
        bool normalRelease = false;
        bool carryForward = false;
        IContinuousKeyHold? hold = null;
        IContinuousKeyHold? activeHold = null;
        FrameSnapshot renewed = current.Frame;
        TimeSpan? requestedAt = null, captureTime = null, matchTime = null;
        double? preMatchAgeMs = null, postMatchAgeMs = null;
        int flightAttempts = 0;
        long? lastGoodFrameId = null, lastRejectedFrameId = null;
        FrameSnapshot? sampled = null;
        NavigationObservation? measured = null;
        void BeginCapture()
        {
            requestedAt = Stopwatch.GetElapsedTime(0);
            captureTime = matchTime = null;
            preMatchAgeMs = postMatchAgeMs = null;
            flightAttempts = 0;
            lastGoodFrameId = lastRejectedFrameId = null;
            sampled = null;
            measured = null;
        }
        double HeadingError(NavigationObservation fix) => fix.FacingDegrees is { } direction && fix.Position is { } pos
            ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(pos, target), direction - 90))
            : double.PositiveInfinity;
        void ReportLoss(string reason)
        {
            if (!session.Flying || context.Diagnostic is null) return;
            var now = Stopwatch.GetElapsedTime(0);
            var basis = measured?.Position is { } fix && fix.SameMap(previous.Position!) ? measured : previous;
            static string Ms(TimeSpan? t) => t is { } d ? d.TotalMilliseconds.ToString("F0") : "-";
            static string Num(double? v) => v is { } d ? d.ToString("F0") : "-";
            var error = HeadingError(basis);
            context.Diagnostic($"飞行松键诊断 路线={session.RouteStep ?? "坐标导航"} " +
                $"上一帧龄ms={Ms(now - previous.Frame.SystemTimestamp)} 新帧龄ms={Ms(now - sampled?.SystemTimestamp)} " +
                $"有效间隔ms={Ms(measured?.Position is null ? null : measured.Frame.SystemTimestamp - previous.Frame.SystemTimestamp)} " +
                $"取帧ms={Ms(captureTime ?? (now - requestedAt))} 识别ms={Ms(matchTime)} " +
                $"尝试={flightAttempts} 识前龄ms={Num(preMatchAgeMs)} 识后龄ms={Num(postMatchAgeMs)} " +
                $"有效帧={lastGoodFrameId?.ToString() ?? "-"} 拒帧={lastRejectedFrameId?.ToString() ?? "-"} " +
                $"速度={speed:F1} 剩余={basis.Position!.DistanceTo(target):F1} 朝向误差={(double.IsFinite(error) ? error.ToString("F1") : "-")} " +
                $"新坐标={measured?.Position is not null} 云保护松键={activeHold?.CloudWatchdogReleased == true} 原因={reason}");
        }
        try
        {
            if (adoptingCarried)
            {
                hold = _carriedHold!;
                _carriedHold = null;
                _carriedHoldGeneration = -1;
                heldSince = _carriedHeldSince;
                _carriedHeldSince = default;
                var priorRenewed = _carriedRenewedFrame;
                _carriedRenewedFrame = null;
                _carriedMotion = null;
                _carriedLastTurn = default;
                activeHold = hold;
                renewed = priorRenewed ?? current.Frame;
                moveToken.ThrowIfCancellationRequested();
                if (priorRenewed is null || current.Frame.SystemTimestamp > priorRenewed.SystemTimestamp)
                {
                    await hold.RefreshAsync(current.Frame, moveToken);
                    renewed = current.Frame;
                }
            }
            else
            {
                moveToken.ThrowIfCancellationRequested();
                var startHoldToken = context.SmoothHumanizedMode && flowThrough && HoldToken.CanBeCanceled ? HoldToken : moveToken;
                hold = await context.Input.BeginKeyHoldAsync(current.Frame, GameKey.Forward, startHoldToken);
                activeHold = hold;
                heldSince = context.Execution.Elapsed;
                renewed = current.Frame;
                moveToken.ThrowIfCancellationRequested();
            }
            async Task RenewAsync(FrameSnapshot sample, CancellationToken ct)
            {
                if (sample.Id == renewed.Id || sample.SystemTimestamp <= renewed.SystemTimestamp) return;
                await hold!.RefreshAsync(sample, ct);
                renewed = sample;
            }
            async Task<NavigationObservation> ReadFlightAsync(FrameSnapshot sample, CancellationToken ct)
            {
                flightAttempts++;
                postMatchAgeMs = null;
                var attemptNow = Stopwatch.GetElapsedTime(0);
                // P0-5: If this sample is already >340ms old before terrain matching, peek once (<=35ms)
                // for a strictly newer same-viewport frame so we don't spend ~150ms matching a frame destined to expire.
                if (context.SmoothHumanizedMode && NavigationSession.Age(sample).TotalMilliseconds > 340)
                {
                    using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    peekCts.CancelAfter(35);
                    try
                    {
                        var fresher = await context.Frames.ReadForInputCheckAsync(sample.SystemTimestamp, peekCts.Token);
                        if (fresher is not null && fresher.Id > sample.Id && fresher.SystemTimestamp > sample.SystemTimestamp
                            && fresher.SameViewport(sample) && context.Execution.IsObservationCurrent(fresher))
                        {
                            sample = fresher;
                            attemptNow = Stopwatch.GetElapsedTime(0);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                sampled = sample;
                if (flightAttempts == 1 && requestedAt is { } reqAt)
                    captureTime = attemptNow - reqAt;
                preMatchAgeMs = NavigationSession.Age(sample).TotalMilliseconds;
                if (context.SmoothHumanizedMode && !NavigationSession.Fresh(sample))
                {
                    postMatchAgeMs = preMatchAgeMs;
                    lastRejectedFrameId = sample.Id;
                    var skipped = new NavigationObservation(sample, NavigationPage.Unknown, Diagnostic: "识别前画面已过期，跳过地形匹配");
                    measured = skipped;
                    return skipped;
                }
                if (sample.SameViewport(previous.Frame) && NavigationSession.Fresh(sample)
                    && NavigationSession.Age(previous.Frame).TotalMilliseconds <= FlightFixGapMilliseconds
                    && session.HasTravelHud(sample))
                    await RenewAsync(sample, ct);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    var result = await session.MinimapReader(sample, ct);
                    measured = result;
                    postMatchAgeMs = NavigationSession.Age(sample).TotalMilliseconds;
                    if (result.Position is not null && NavigationSession.Fresh(sample))
                        lastGoodFrameId = sample.Id;
                    else
                        lastRejectedFrameId = sample.Id;
                    return result;
                }
                finally { matchTime = Stopwatch.GetElapsedTime(started); }
            }
            var inputAt = Stopwatch.GetElapsedTime(0);
            var turnAllowsCruise = false;
            if (turnWindow is not null)
            {
                var allowCruiseCorrect = context.SmoothHumanizedMode && session.Flying && (gain ?? session.FlightCalibration?.Gain) is not null;
                try
                {
                    var fix = await ObserveFlightTurnAsync(context, session, current, target, turnWindow, hold, inputAt, speed, moveToken, allowCruiseCorrect);
                    if (fix is null) throw new TravelFixLost(previous, speed, "飞行转向未获得有效定位");
                    current = checkpoint = previous = fix;
                }
                catch (MinimapUnavailableException ex)
                {
                    throw new TravelFixLost(previous, speed, ex.Message, releaseRadius: 90);
                }
                finally
                {
                    // Release character-switch suspension BEFORE entering continuous cruise so long flights still switch characters.
                    releaseTurnSwitchSuspend?.Invoke();
                }
                if (turnWindow.SettledHeading is { } heading) motion = motion with { Heading = heading };
                turnAllowsCruise = turnWindow.Follow || turnWindow.CanCruiseCorrect;
                if (turnAllowsCruise)
                {
                    await RenewAsync(current.Frame, moveToken);
                    lastObservation = current.Frame;
                    progress = new(current.Frame.SystemTimestamp, current.Position!.DistanceTo(target), _measuredFlightSpeed);
                    if (turnWindow.CanCruiseCorrect)
                    {
                        inPostTurnCruise = true;
                        postTurnSteersLeft = 2;
                        postTurnDeadline = current.Frame.SystemTimestamp + TimeSpan.FromMilliseconds(700);
                        postTurnBestError = HeadingError(current);
                        context.Log($"飞行转向稳定（残差 {postTurnBestError:F1}°），保持 W 直接接入巡航纠偏");
                    }
                    else
                    {
                        context.Log("飞行转向完成，保持 W 继续直飞");
                    }
                }
            }
            else
            {
                releaseTurnSwitchSuspend?.Invoke();
            }
            if (session.Flying && (turnWindow is null || turnAllowsCruise)) hold.BeginFlightCruise();
            if (session.Flying && context.SmoothHumanizedMode && (turnWindow is null || turnAllowsCruise)
                && _queuedFlightLift is { } queuedLift)
            {
                _queuedFlightLift = null;
                try
                {
                    auxSwitchSuspend ??= session.SuspendAmbientInput is { } suspendAux ? await suspendAux(moveToken) : null;
                    await hold.SetAuxiliaryKeyAsync(current.Frame, queuedLift.Key, true, moveToken);
                    auxLiftKey = queuedLift.Key;
                    auxLiftUntil = context.Execution.Elapsed + queuedLift.Duration;
                    context.Log($"飞行中同步{(queuedLift.Key == GameKey.Jump ? "上升" : "下降")} {queuedLift.Duration.TotalSeconds:0.#} 秒");
                }
                catch (ObservationInvalidatedException)
                {
                    auxSwitchSuspend?.Dispose();
                    auxSwitchSuspend = null;
                    _queuedFlightLift = queuedLift;
                }
            }
            while (turnWindow is null || turnAllowsCruise)
            {
                var far = previous.Position!.DistanceTo(target) > Math.Max(30, speed * 1.6);
                var ageLimit = TravelLimit(session.Flying, missedOnce);
                requestedAt = captureTime = matchTime = null;
                sampled = null;
                measured = null;
                try { (current, lastObservation) = await ReadTravelAsync(far, lastObservation, previous, inputAt, ageLimit, moveToken,
                    session.Flying ? ReadFlightAsync : null, session.Flying ? BeginCapture : null); }
                catch (NavigationException ex) { throw new TravelFixLost(previous, speed, ex.Message); }
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                var bridgeHeadingError = current.FacingDegrees is { } bridgeFacing
                    ? Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(previous.Position, target), bridgeFacing - 90))
                    : HeadingError(previous);
                var canBridgeMiss = context.SmoothHumanizedMode && session.Flying
                    ? NavigationSession.Age(previous.Frame).TotalSeconds < 1.20
                        && current.Page is NavigationPage.Unknown or NavigationPage.World
                        && (current.DisplayedMapId is null || current.DisplayedMapId == previous.Position.MapId)
                        && CanBridgeFlightMiss(previous.Position.DistanceTo(target), session.ArrivalRadius, speed, bridgeHeadingError, 18)
                    : far && !missedOnce && (!session.Flying || (current.Page is NavigationPage.Unknown or NavigationPage.World
                        && (current.DisplayedMapId is null || current.DisplayedMapId == previous.Position.MapId)
                        && NavigationSession.Age(previous.Frame).TotalSeconds < ageLimit
                        && CanBridgeFlightMiss(previous.Position.DistanceTo(target), session.ArrivalRadius, speed, HeadingError(previous))));
                if (current.Position is null && canBridgeMiss && NavigationSession.Fresh(current.Frame)
                    && current.Frame.SameViewport(previous.Frame) && !current.HasPendingPosition
                    && session.HasTravelHud(current.Frame)
                    && generation == context.Execution.Generation && NavigationSession.Fresh(current.Frame))
                {
                    await RenewAsync(current.Frame, moveToken);
                    missedOnce = true;
                    pendingFlightDirection = 0;
                    continue;
                }
                if (current.Page != NavigationPage.World || current.Position is null) throw new TravelFixLost(previous, speed, current.Diagnostic, current.HasPendingPosition);
                missedOnce = false;
                LogTravelTurn(current);
                var dt = (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalSeconds;
                if (dt <= 0 || !current.Position.SameMap(previous.Position!) || (session.Flying
                    ? !FlightDisplacementPlausible(current.Position.DistanceTo(previous.Position!), dt)
                    : current.Position.DistanceTo(previous.Position!) > Math.Max(8, dt * 180)))
                    throw new TravelFixLost(previous, speed, "行进坐标与上一张定位帧不连续");
                var distance = current.Position.DistanceTo(target);
                var headingError = HeadingError(current);
                var now = current.Frame.SystemTimestamp;
                if (session.Flying && dt * 1000 > FlightFixGapMilliseconds)
                    throw new TravelFixLost(current, speed, "飞行连续定位帧间隔超过 1200 ms");
                if (NavigationSession.Age(previous.Frame).TotalSeconds > ageLimit)
                {
                    if (!session.Flying || !FreshFlightContinuation(previous, current, Stopwatch.GetElapsedTime(0))
                        || !session.HasTravelHud(current.Frame))
                        throw new TravelFixLost(current, speed, "前进定位观察超时");
                    if (NeedsCourseCorrection(headingError, distance, 12, session.ArrivalRadius)) break;
                }
                if (auxLiftKey is { } activeAux)
                {
                    var liftDone = context.Execution.Elapsed >= auxLiftUntil
                        || (glideClimbUsed && activeAux == GameKey.Jump && glideClimbStartDistance - distance >= 8);
                    if (liftDone)
                    {
                        await hold.SetAuxiliaryKeyAsync(current.Frame, activeAux, false, CancellationToken.None);
                        auxLiftKey = null;
                        auxSwitchSuspend?.Dispose();
                        auxSwitchSuspend = null;
                    }
                }
                if (stopWhenPromptVisible is not null && (!session.Mounted || session.Flying)
                    && distance <= PromptStopRadius(arrivalRadius, session.Flying)
                    && stopWhenPromptVisible(current.Frame))
                {
                    carryForward = false;
                    break;
                }
                var effectiveFlowRadius = stopWhenPromptVisible is not null && session.Flying
                    ? Math.Min(arrivalRadius, 8.5)
                    : FlowSwitchRadius(session.Flying, session.ArrivalRadius, speed);
                if (context.SmoothHumanizedMode && flowThrough
                    && distance <= effectiveFlowRadius)
                {
                    var renewFrame = lastObservation.SystemTimestamp > current.Frame.SystemTimestamp
                        && NavigationSession.Fresh(lastObservation) && session.HasTravelHud(lastObservation)
                        ? lastObservation : current.Frame;
                    await RenewAsync(renewFrame, moveToken);
                    carryForward = true;
                    break;
                }
                if (distance <= arrivalRadius) break;
                if (session.Flying && !(context.SmoothHumanizedMode && flowThrough)
                    && !NearFlightTarget(previous.Position!.DistanceTo(target), arrivalRadius, speed)
                    && NearFlightTarget(distance, arrivalRadius, speed)) break;
                if (current.Frame.Id != lastObservation.Id)
                {
                    pendingFlightDirection = 0;
                    var fallbackHeading = current.FacingDegrees is not null ? headingError :
                        Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(current.Position, target), motion.Heading));
                    if (NeedsCourseCorrection(fallbackHeading, distance, session.Flying ? 12 : 45, arrivalRadius)) break;
                    await RenewAsync(lastObservation, moveToken);
                    previous = current;
                    continue;
                }
                var wasWatching = progress.WatchingSlowFlight;
                var blocked = session.Flying ? progress.ObserveFlight(now, distance) : progress.Observe(now, distance);
                if (blocked || progress.WatchingSlowFlight)
                {
                    if (NeedsCourseCorrection(headingError, distance, 25, session.ArrivalRadius))
                    {
                        // The new facing must be known before deciding whether to steer around or jump.
                        if (current.FacingDegrees is null) throw new NavigationException("前进受阻，未确认朝向，已停止。");
                        motion = motion with { Heading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0) };
                        break;
                    }
                    if (!blocked)
                    {
                        if (!wasWatching) context.Log("飞行接近速度偏低，保持 W 观察能否通过");
                        await RenewAsync(current.Frame, moveToken);
                        checkpoint = previous = current;
                        continue;
                    }
                    if (session.LandingDelay > TimeSpan.Zero)
                    {
                        await RenewAsync(current.Frame, moveToken);
                        previous = current;
                        continue;
                    }
                    if (distance <= 8 && !session.Flying) throw new BlockedAhead(current);
                    if (!NavigationSession.Fresh(current.Frame)) throw new TravelFixLost(current, speed, "越障定位帧已过期");
                    if (session.Flying)
                    {
                        if (context.SmoothHumanizedMode && !glideClimbUsed && auxLiftKey is null)
                        {
                            // Instant W+Space tree/slope skim reflex: climb over canopies & gentle hills WITHOUT braking W!
                            glideClimbUsed = true;
                            glideClimbStartDistance = distance;
                            await RenewAsync(current.Frame, moveToken);
                            auxSwitchSuspend ??= session.SuspendAmbientInput is { } suspendSkim ? await suspendSkim(moveToken) : null;
                            await hold.SetAuxiliaryKeyAsync(current.Frame, GameKey.Jump, true, moveToken);
                            auxLiftKey = GameKey.Jump;
                            auxLiftUntil = context.Execution.Elapsed + TimeSpan.FromMilliseconds(1300);
                            context.Log($"飞行遇障，保持 W 同步拉升 1.3 秒越障 ({current.Position.X:F1}, {current.Position.Y:F1})");
                            progress = new(now, distance, _measuredFlightSpeed);
                            checkpoint = previous = current;
                            pendingTurn = null;
                            continue;
                        }
                        var escalateClimb = obstacle.NextIsDouble(current.Position, target, flying: true);
                        throw new FlightBlocked(current, escalateClimb);
                    }
                    var doubleJump = obstacle.NextIsDouble(current.Position, target, session.Flying);
                    await RenewAsync(current.Frame, moveToken);
                    try
                    {
                        await session.JumpAsync(hold, current.Frame, moveToken, doubleJump);
                        obstacle.Record(current.Position);
                        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    }
                    catch (ObservationInvalidatedException) when (generation != context.Execution.Generation)
                    {
                        throw new TravelFixLost(current, speed, "越障期间已中断，需要重新定位", releaseRadius: JumpRadius);
                    }
                    context.Log($"朝目标前进持续受阻，在 ({current.Position.X:F1}, {current.Position.Y:F1}) 保持 W 进行{(doubleJump ? "二段跳" : "一段跳")}");
                    inputAt = Stopwatch.GetElapsedTime(0);
                    progress = new(now, distance, session.Flying ? _measuredFlightSpeed : null);
                    checkpoint = previous = current;
                    pendingTurn = null;
                    continue;
                }
                if (wasWatching) context.Log("飞行已恢复接近目标，继续前进");
                var travelled = checkpoint.Position!.DistanceTo(current.Position);
                var elapsed = (current.Frame.SystemTimestamp - checkpoint.Frame.SystemTimestamp).TotalSeconds;
                if (startingFlight && AccumulateFlightStart(travelled, elapsed, headingError, distance,
                    previous.Position!.DistanceTo(target), session.ArrivalRadius))
                {
                    await RenewAsync(current.Frame, moveToken);
                    context.Log($"飞行起步继续观察：已移动 {travelled:F2}px，箭头偏差 {headingError:F1}°，距目标 {distance:F1}px");
                    previous = current;
                    continue;
                }
                startingFlight = false;
                var newDisplacement = travelled >= 2.5 && elapsed >= .2;
                if (newDisplacement)
                {
                    speed = travelled / elapsed;
                    if (session.Flying && speed is >= 4 and <= 180) _measuredFlightSpeed = speed;
                    var travelHeading = CameraSteering.Bearing(checkpoint.Position, current.Position);
                    // A fence can deflect displacement sideways while the character still faces the target.
                    if (headingError <= 25 && Math.Abs(CameraSteering.Difference(travelHeading, current.FacingDegrees!.Value - 90)) > 40)
                        travelHeading = CameraSteering.Difference(current.FacingDegrees.Value - 90, 0);
                    motion = new(travelHeading, speed / 1000);
                    checkpoint = current;
                }
                // Release once for the final walking approach; normal observation never lifts and presses W again.
                var observationLag = Math.Max(0, NavigationSession.Age(current.Frame).TotalSeconds);
                if (!session.Flying && !(context.SmoothHumanizedMode && flowThrough))
                {
                    var releaseDistance = smoothOpenWorldGround
                        ? Math.Clamp(Math.Max(arrivalRadius + 0.6, speed * (0.14 + observationLag)), 2.2, 7.5)
                        : (mode == MovementMode.Run ? Math.Max(12, speed * (.25 + observationLag))
                            : Math.Max(2.5, speed * (.12 + observationLag)));
                    if (distance <= releaseDistance) break;
                }
                await RenewAsync(current.Frame, moveToken);
                var bearingToTarget = CameraSteering.Bearing(current.Position, target);
                var error = CameraSteering.Difference(bearingToTarget, motion.Heading);
                double? arrowSignedError = current.FacingDegrees is { } curFacing
                    ? CameraSteering.Difference(bearingToTarget, curFacing - 90)
                    : null;
                if (context.SmoothHumanizedMode && session.Flying)
                {
                    // P1-1: Moderate-turn waypoint handoff (25..55 deg) transient single-frame arrow miss grace (<=120ms, no steering while missing).
                    if (adoptingCarried && !handoffArrowGraceUsed && current.FacingDegrees is null
                        && handoffInitialError is >= 25 and <= 55
                        && distance < previous.Position!.DistanceTo(target)
                        && distance > Math.Max(60, arrivalRadius * 2)
                        && NavigationSession.Fresh(current.Frame)
                        && session.HasTravelHud(current.Frame)
                        && generation == context.Execution.Generation
                        && (current.Frame.SystemTimestamp - previous.Frame.SystemTimestamp).TotalMilliseconds <= 120)
                    {
                        handoffArrowGraceUsed = true;
                        previous = current;
                        continue;
                    }
                    var cruiseError = BlendCruiseError(error, arrowSignedError, travelled);
                    if (inPostTurnCruise)
                    {
                        var postErr = double.IsFinite(headingError) ? headingError : Math.Abs(cruiseError);
                        if (postErr <= 8)
                        {
                            inPostTurnCruise = false;
                        }
                        else if (!double.IsFinite(headingError) || !session.HasTravelHud(current.Frame)
                            || postErr > postTurnBestError + 4
                            || current.Frame.SystemTimestamp >= postTurnDeadline && postErr > 10)
                        {
                            context.Log($"转向后巡航纠偏未收敛（当前偏差 {postErr:F1}°），松键重新转向");
                            break;
                        }
                        else if (postErr < postTurnBestError)
                        {
                            postTurnBestError = postErr;
                        }
                    }
                    var absCruiseErr = Math.Abs(cruiseError);
                    if (absCruiseErr < 6.5)
                    {
                        divergingFlightSteers = 0;
                        lastFlightSteerAbsError = double.PositiveInfinity;
                    }
                    var effectiveGain = gain ?? session.FlightCalibration?.Gain;
                    var (shouldSteer, shouldBreak, dx) = EvaluateFlightCruiseSteering(
                        cruiseError, headingError, distance, arrivalRadius, effectiveGain, divergingFlightSteers);
                    if (inPostTurnCruise && !shouldBreak && shouldSteer)
                    {
                        if (postTurnSteersLeft <= 0) { shouldSteer = false; }
                        else { dx = Math.Clamp(dx, -135, 135); }
                    }
                    if (shouldBreak)
                    {
                        context.Log($"飞行直线纠偏：航向偏差 {cruiseError:F2}°，箭头偏差 {headingError:F1}°，位移 {travelled:F2}px，距目标 {distance:F1}px");
                        break;
                    }
                    var minSteerInterval = TimeSpan.FromMilliseconds(inPostTurnCruise ? 240 : 340);
                    if (shouldSteer && current.Frame.SystemTimestamp - lastTurn >= minSteerInterval)
                    {
                        if (double.IsFinite(lastFlightSteerAbsError) && absCruiseErr >= lastFlightSteerAbsError - 1.5)
                            divergingFlightSteers++;
                        else
                            divergingFlightSteers = 0;
                        lastFlightSteerAbsError = absCruiseErr;
                        var sweepDuration = TimeSpan.FromMilliseconds(Math.Clamp(Math.Abs(dx) * 0.9, 65, 165));
                        context.Log($"飞行巡航微调：鼠标 dx={dx}，航向偏差 {cruiseError:F1}°，距目标 {distance:F1}px");
                        await context.Input.MovePointerRelativeSmoothAsync(current.Frame, dx, 0, sweepDuration, moveToken);
                        inputAt = lastTurn = current.Frame.SystemTimestamp + NavigationSession.Age(current.Frame);
                        checkpoint = current;
                        if (inPostTurnCruise) postTurnSteersLeft--;
                        pendingFlightDirection = 0;
                    }
                    else if (!startingFlight && auxLiftKey is null && !inPostTurnCruise
                        && distance > 65 && headingError < 18
                        && !(stopWhenPromptVisible is not null && distance < 50)
                        && (_lastFlightBoostAt is not { } lastBoostAt || context.Execution.Elapsed - lastBoostAt >= TimeSpan.FromSeconds(3.6)))
                    {
                        // Periodic Shift flight boost along open straightaways for 1.5-2x cruise speed.
                        _lastFlightBoostAt = context.Execution.Elapsed;
                        try
                        {
                            using var boostSwitchSuspend = session.SuspendAmbientInput is { } suspendBoost ? await suspendBoost(moveToken) : null;
                            await hold.PulseAuxiliaryAsync(current.Frame, GameKey.Sprint, TimeSpan.FromMilliseconds(160), moveToken);
                        }
                        catch (ObservationInvalidatedException) { }
                    }
                }
                else if (session.Flying)
                {
                    if (FlightTrackNeedsCorrection(error, headingError, distance, arrivalRadius,
                        newDisplacement, ref pendingFlightDirection))
                    {
                        context.Log($"飞行直线纠偏：航向偏差 {error:F2}°，箭头偏差 {headingError:F1}°，位移 {travelled:F2}px，距目标 {distance:F1}px");
                        break;
                    }
                }
                else
                {
                    var groundError = smoothOpenWorldGround && arrowSignedError is { } signedGround
                        ? signedGround : error;
                    var inTurnGrace = smoothOpenWorldGround && current.Frame.SystemTimestamp < groundTurnGraceUntil;
                    var breakAngle = smoothOpenWorldGround ? 62 : 40;
                    if (!inTurnGrace && NeedsCourseCorrection(groundError, distance, breakAngle, arrivalRadius))
                        break;
                    var groundSteerCooldown = TimeSpan.FromMilliseconds(smoothOpenWorldGround ? 230 : 400);
                    var groundGain = gain ?? (smoothOpenWorldGround ? session.EffectiveGroundTurnGain : null);
                    if (!inTurnGrace && (smoothOpenWorldGround || pendingTurn is null)
                        && current.FacingDegrees is { } facing && groundGain is { } response
                        && NeedsCourseCorrection(groundError, distance, smoothOpenWorldGround ? 6.5 : 5, arrivalRadius)
                        && current.Frame.SystemTimestamp - lastTurn >= groundSteerCooldown)
                    {
                        var clampedErr = smoothOpenWorldGround ? Math.Clamp(groundError, -32, 32) : Math.Clamp(groundError, -15, 15);
                        var damping = smoothOpenWorldGround ? 0.60 : 0.50;
                        var maxDx = smoothOpenWorldGround ? 220 : 120;
                        var dx = Math.Clamp((int)Math.Round(clampedErr / response * damping), -maxDx, maxDx);
                        if (dx != 0)
                        {
                            var before = CameraSteering.Difference(facing - 90, 0);
                            context.Log($"行进微调：鼠标 dx={dx}，转前 {before:F1}°");
                            if (context.SmoothHumanizedMode)
                                await context.Input.MovePointerRelativeSmoothAsync(current.Frame, dx, 0,
                                    TimeSpan.FromMilliseconds(Math.Clamp(Math.Abs(dx) * 0.75, 45, 130)), moveToken);
                            else
                                await context.Input.MovePointerRelativeAsync(current.Frame, dx, 0, moveToken);
                            inputAt = lastTurn = current.Frame.SystemTimestamp + NavigationSession.Age(current.Frame);
                            pendingTurn = (dx, before);
                            checkpoint = current;
                        }
                    }
                }
                if (current.Frame.SystemTimestamp - loggedAt >= TimeSpan.FromSeconds(1))
                {
                    context.Log($"持续前进：({current.Position.X:F1}, {current.Position.Y:F1})，距目标 {distance:F1}px");
                    loggedAt = current.Frame.SystemTimestamp;
                }
                previous = current;
            }
            normalRelease = true;
        }
        catch (TravelFixLost ex) when (session.Flying)
        {
            ReportLoss(ex.Message);
            throw;
        }
        catch (MovementFrameTimeoutException) when (session.Flying)
        {
            ReportLoss("飞行取帧超时，移动键已释放");
            throw new TravelFixLost(previous, speed, "飞行取帧超时，移动键已释放");
        }
        catch (ObservationInvalidatedException)
        {
            ReportLoss("前进输入帧已失效");
            throw new TravelFixLost(previous, speed, "前进输入帧已失效");
        }
        finally
        {
            var canCarry = carryForward && normalRelease && hold is not null
                && context.SmoothHumanizedMode && flowThrough
                && generation == context.Execution.Generation
                && !token.IsCancellationRequested
                && !HoldToken.IsCancellationRequested;
            if (auxLiftKey is { } danglingAux && hold is not null)
            {
                var remainingLift = auxLiftUntil - context.Execution.Elapsed;
                try { await hold.SetAuxiliaryKeyAsync(renewed, danglingAux, false, CancellationToken.None); }
                catch { }
                auxLiftKey = null;
                if (!glideClimbUsed && !token.IsCancellationRequested && remainingLift > TimeSpan.FromMilliseconds(120))
                    _queuedFlightLift = (danglingAux, remainingLift);
            }
            auxSwitchSuspend?.Dispose();
            auxSwitchSuspend = null;
            if (canCarry)
            {
                _carriedHold = hold;
                _carriedHoldGeneration = generation;
                _carriedHeldSince = heldSince ?? context.Execution.Elapsed;
                _carriedRenewedFrame = renewed;
                _carriedMotion = motion;
                _carriedLastTurn = lastTurn;
                hold = null;
            }
            else
            {
                if (hold is not null)
                {
                    try { hold.Dispose(); }
                    catch { context.Input.ReleaseAll(); }
                    hold = null;
                }
                ReleaseCarriedHold();
                if (session.Flying && heldSince is { } start)
                {
                    var longHold = context.Execution.Elapsed - start >= TimeSpan.FromSeconds(3);
                    if (normalRelease || longHold)
                    {
                        var sent = false;
                        try { sent = await BrakeNearTargetAsync(context, session, current, target, generation, longHold, speed, token); }
                        finally { _checkFlightDrift = longHold && !sent && generation != context.Execution.Generation; }
                    }
                }
            }
        }
        if (carryForward && _carriedHold is not null)
            return (current, motion, true);
        var releaseRadius = NavigationSession.TravelRecoveryRadius(current, speed);
        try { current = await LocateAsync("松开W后重新定位", token, context.SmoothHumanizedMode ? 120 : 250); }
        catch (MinimapUnavailableException ex) { throw new TravelFixLost(current, speed, ex.Message, releaseRadius: releaseRadius); }
        LogTravelTurn(current);
        if (pendingTurn is not null) context.Log("行进微调结束时未确认新的朝向");
        return (current, motion, false);
    }
}

// A window covers one continuous hold in one movement mode, using validated minimap positions only.
internal sealed class ForwardProgress(TimeSpan start, double initialDistance, double? measuredSpeed = null)
{
    private TimeSpan _lastGain = start, _windowStart = start;
    private double _best = initialDistance, _windowDistance = initialDistance;
    private double _normalSpeed = measuredSpeed ?? 0, _previousSpeed = measuredSpeed ?? 0;
    private int _slowWindows;
    private TimeSpan? _flightSlowSince;
    private double _flightSlowOriginDistance;

    internal bool WatchingSlowFlight => _flightSlowSince.HasValue;

    internal bool ObserveFlight(TimeSpan now, double distance)
    {
        if (_flightSlowSince is not { } since)
        {
            if (Observe(now, distance, stallSeconds: 1.1))
            {
                _flightSlowSince = _windowStart = now;
                _windowDistance = _flightSlowOriginDistance = distance;
            }
            return false;
        }

        // A slide along an obstacle can still carry the mount towards the waypoint.
        // Keep the normal-speed reference fixed while checking the recent approach.
        var seconds = (now - _windowStart).TotalSeconds;
        var gain = _windowDistance - distance;
        if (seconds > 0 && gain > Math.Max(.8, Math.Max(4, _normalSpeed) * .5 * seconds))
        {
            _flightSlowSince = null;
            _windowStart = _lastGain = now;
            _windowDistance = _best = distance;
            _slowWindows = 0;
            return false;
        }
        if (seconds >= 1)
        {
            _windowStart = now;
            _windowDistance = distance;
        }
        var slowSeconds = (now - since).TotalSeconds;
        // Dead-stopped against a tree/cliff (< 2px closer in 0.9s): skim-climb immediately (~2.0s total reaction).
        if (slowSeconds >= 0.9 && _flightSlowOriginDistance - distance < 2.0) return true;
        return slowSeconds >= 2.8;
    }

    public bool Observe(TimeSpan now, double distance, double stallSeconds = 1.8)
    {
        if (distance < _best - .8) { _best = distance; _lastGain = now; }
        if ((now - _lastGain).TotalSeconds >= stallSeconds) return true;
        var seconds = (now - _windowStart).TotalSeconds;
        if (seconds < 1) return false;
        var speed = Math.Max(0, (_windowDistance - distance) / seconds);
        _windowStart = now;
        _windowDistance = distance;
        if (_normalSpeed >= 4 && speed <= _normalSpeed * .5)
            return ++_slowWindows >= 2;
        _slowWindows = 0;
        // Learn from two consecutive windows, so one noisy position cannot set an inflated reference.
        _normalSpeed = Math.Min(_previousSpeed, speed);
        _previousSpeed = speed;
        return false;
    }
}

public sealed record ForwardMotion(double Heading, double PixelsPerMillisecond)
{
    public static ForwardMotion Measure(MapPosition before, MapPosition after, int milliseconds)
    {
        var distance = before.DistanceTo(after);
        if (distance is < 1.2 or > 35)
            throw new WaypointStuckException("W前进未得到可靠位移，可能被阻挡或发生位置跳变；已停止。");
        return new(CameraSteering.Bearing(before, after), distance / milliseconds);
    }
}

public static class CameraSteering
{
    internal static bool PartialFlightResponse(double? planned, double observed) =>
        planned is { } angle && Math.Abs(angle) <= 30 && Math.Abs(observed) >= 1 &&
        Math.Sign(observed) == Math.Sign(angle) && Math.Abs(angle) - Math.Abs(observed) > 5;

    public static double Difference(double target, double current) => (target - current + 540) % 360 - 180;
    public static double Bearing(MapPosition from, MapPosition to)
    { _ = from.DistanceTo(to); return Math.Atan2(to.Y - from.Y, to.X - from.X) * 180 / Math.PI; }
    internal static double UnwrapTurn(double observed, double expected) =>
        expected + Difference(observed, expected);

    internal static bool ConsistentDuringTurn(double before, double observed, double? expected)
    {
        var delta = Difference(observed, before);
        if (Math.Abs(delta) <= 15) return true;
        if (expected is not { } planned) return false;
        return Math.Abs(Difference(observed, before + planned)) <= 15 ||
            Math.Sign(delta) == Math.Sign(planned) && Math.Abs(delta) <= Math.Abs(planned);
    }

    public static bool ReliableGain(double change, double gain, double? expectedChange = null)
    {
        if (!double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2) return false;
        var angle = Math.Abs(change);
        if (expectedChange is { } expected && Math.Sign(expected) != Math.Sign(change)) return false;
        if (angle is >= 3 and <= 120) return true;
        // Near a half-turn the signed arrow angle wraps. Only accept a response consistent with calibration.
        if (expectedChange is not { } planned) return false;
        if (angle > 160) return Math.Abs(planned) >= 100 && Math.Abs(planned - change) <= 25;
        return angle > 120 && Math.Abs(planned) >= 60 && Math.Abs(planned - change) <= Math.Abs(planned) * .45;
    }
    public static double MeasureGain(double before, double after, int delta)
    {
        var change = Difference(after, before);
        var gain = change / delta;
        return ReliableGain(change, gain) ? gain : throw new NavigationException("未测得可靠镜头转向响应。");
    }
    public static int MouseDelta(double error, double gain)
    {
        // The caller supplies the shortest signed turn. Packet size bounds each input, not the target angle.
        if (!double.IsFinite(error) || !double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2)
            throw new NavigationException("转向角度或标定增益无效，需重新观测。");
        var delta = error / gain;
        return Math.Sign(delta) * Math.Max(1, (int)Math.Round(Math.Abs(delta)));
    }
}
