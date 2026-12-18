using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteSwitchPulse(
    TaskContext context,
    TimeSpan? groundInterval,
    RouteSwitchGate gate,
    Func<FrameSnapshot, bool> hasWorldHud,
    Func<bool>? isFlying = null,
    TimeSpan? flyingInterval = null)
{
    internal static readonly TimeSpan DefaultFlyingInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FastIntervalThreshold = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FastLogInterval = TimeSpan.FromSeconds(30);
    private const int FastLogEverySwitches = 30;
    private static readonly TimeSpan ModePollSlice = TimeSpan.FromMilliseconds(200);

    private int _slot = 1;

    public RouteSwitchPulse(TaskContext context, TimeSpan interval, RouteSwitchGate gate,
        Func<FrameSnapshot, bool> hasWorldHud)
        : this(context, interval, gate, hasWorldHud, isFlying: null, flyingInterval: null)
    {
    }

    public async Task RunAsync(CancellationToken token)
    {
        var effectiveFlyingInterval = flyingInterval ?? DefaultFlyingInterval;
        TimeSpan? ResolveInterval(bool flying) => flying ? effectiveFlyingInterval : groundInterval;

        var wasFlying = isFlying?.Invoke() ?? false;
        TimeSpan? next = ResolveInterval(wasFlying) is { } first ? gate.ActiveElapsed + first : null;
        var fastSwitches = 0;
        var fastSwitchesSinceLog = 0;
        TimeSpan? lastFastLogAt = null;
        TimeSpan? lastErrorLogAt = null;

        while (true)
        {
            await context.Execution.WaitAsync(token);
            var flying = isFlying?.Invoke() ?? false;
            var interval = ResolveInterval(flying);
            if (flying != wasFlying)
            {
                wasFlying = flying;
                next = interval is { } switched ? gate.ActiveElapsed + switched : null;
            }

            if (interval is not { } activeInterval || next is not { } due)
            {
                await context.Execution.DelayAsync(ModePollSlice, token);
                continue;
            }

            var fast = activeInterval <= FastIntervalThreshold;
            var retryDelay = TimeSpan.FromMilliseconds(fast ? 100 : 200);
            var remaining = due - gate.ActiveElapsed;
            if (remaining > TimeSpan.Zero || !gate.CanSwitch)
            {
                var sleep = remaining > TimeSpan.Zero
                    ? (isFlying is not null && remaining > ModePollSlice ? ModePollSlice : remaining)
                    : retryDelay;
                await context.Execution.DelayAsync(sleep, token);
                continue;
            }

            try
            {
                using var observationBudget = context.Execution.CreateDeadline(token);
                observationBudget.CancelAfter(TimeSpan.FromMilliseconds(fast ? 750 : 1000));
                var frame = await context.Frames.ReadAfterAsync(Stopwatch.GetElapsedTime(0), observationBudget.Token);
                var flyingNow = isFlying?.Invoke() ?? false;
                if (flyingNow != flying)
                {
                    wasFlying = flyingNow;
                    next = ResolveInterval(flyingNow) is { } updated ? gate.ActiveElapsed + updated : null;
                    continue;
                }

                if (gate.CanSwitch && NavigationSession.Fresh(frame) && hasWorldHud(frame)
                    && await gate.TrySwitchAsync(() => context.Input.TapSlotKeyAsync(frame, _slot, observationBudget.Token), observationBudget.Token))
                {
                    LogSwitch(activeInterval, fast, flyingNow, ref fastSwitches, ref fastSwitchesSinceLog, ref lastFastLogAt);
                    _slot = _slot % 3 + 1;
                    next = gate.ActiveElapsed + activeInterval;
                    continue;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (InputUnavailableException) { }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var now = context.Execution.Elapsed;
                if (lastErrorLogAt is null || now - lastErrorLogAt.Value >= TimeSpan.FromSeconds(15))
                {
                    lastErrorLogAt = now;
                    context.Log($"定时切换角色暂缓，将自动重试：{ex.Message}");
                }
            }

            await context.Execution.DelayAsync(retryDelay, token);
        }
    }

    private void LogSwitch(TimeSpan activeInterval, bool fast, bool flying,
        ref int fastSwitches, ref int fastSwitchesSinceLog, ref TimeSpan? lastFastLogAt)
    {
        if (!fast)
        {
            context.Log($"定时切换角色：切换到 {_slot}（间隔 {activeInterval.TotalSeconds:g} 秒）");
            return;
        }

        fastSwitches++;
        fastSwitchesSinceLog++;
        var now = context.Execution.Elapsed;
        if (fastSwitches == 1)
        {
            lastFastLogAt = now;
            fastSwitchesSinceLog = 0;
            context.Log(flying
                ? $"飞行定时切人已启动：切换到 {_slot}（每 {activeInterval.TotalSeconds:g} 秒轮换重置扫描 CD）"
                : $"定时切换角色已启动：切换到 {_slot}（间隔 {activeInterval.TotalSeconds:g} 秒）");
        }
        else if (fastSwitchesSinceLog >= FastLogEverySwitches
            || (lastFastLogAt is { } prev && now - prev >= FastLogInterval))
        {
            lastFastLogAt = now;
            fastSwitchesSinceLog = 0;
            context.Log(flying
                ? $"飞行定时切人运行中：已累计切换 {fastSwitches} 次（当前 {_slot}，间隔 {activeInterval.TotalSeconds:g} 秒）"
                : $"定时切换角色运行中：已累计切换 {fastSwitches} 次（当前 {_slot}，间隔 {activeInterval.TotalSeconds:g} 秒）");
        }
    }
}
