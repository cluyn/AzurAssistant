using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Game.Navigation;

public sealed record CollectSummary(bool ToolUsed, int PickedCount, int EggsCollected);

/// <summary>Observes the selected interaction while the route owns input. Movement is released before sending F.</summary>
public sealed class NavigationPickup(TaskContext context, IPickupRecognizer recognizer)
{
    // Route position is checked before and after harvesting, independently of the interaction HUD.
    private async Task<PickupKind?> InteractAsync(FrameSnapshot observed, PickupObservation selected, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(observed) || selected.Blocked || selected.Candidate is not { } item)
        {
            return null;
        }
        var isTool = item.Kind is PickupKind.Logging or PickupKind.Mining;
        var hadAlternatives = isTool && recognizer.ReadRows(observed) is { Alternatives.Length: > 0 };
        var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
        if (fresh is null || fresh.Id <= observed.Id || !observed.SameViewport(fresh)
            || !context.Execution.IsObservationCurrent(observed) || !context.Execution.IsObservationCurrent(fresh) || !NavigationSession.Fresh(fresh)
            || !await recognizer.ConfirmSelectionAsync(observed, fresh, item, token)
            || !NavigationSession.Fresh(fresh) || !context.Execution.IsObservationCurrent(fresh)
            || item.Kind == PickupKind.Gather && !recognizer.AllowsPickup(item.Name))
        {
            return null;
        }
        try { await context.Input.PressKeyAsync(fresh, GameKey.Interact, token); }
        catch (ObservationInvalidatedException) { return null; }
        context.Log(item.Kind == PickupKind.Gather ? $"拾取：{item.Name}" : item.Name);
        if (item.IsEgg)
            await EggPickupReward.DismissAsync(context, fresh, recognizer, token, expectShowcase: item.IsMysteryEgg);
        else if (isTool)
        {
            if (!await ToolActivity.WaitAsync(context, fresh, item.Kind, recognizer.IsToolActive, token))
            {
                throw new NavigationException("按 F 后未观察到工具效率标记，采集结果待确认，已停步。");
            }
            context.Log("采集动作已结束");
            await WaitForInteractionListAsync(hadAlternatives, token);
        }
        return item.Kind;
    }

    private async Task WaitForInteractionListAsync(bool hadAlternatives, CancellationToken token)
    {
        // Tool animations hide F. A row observed before the animation can return later
        // than the efficiency badge; require a sustained, visibly empty world HUD to leave.
        var quietPeriod = TimeSpan.FromMilliseconds(hadAlternatives ? 2500 : 750);
        var started = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        var after = Stopwatch.GetElapsedTime(0);
        TimeSpan? emptySince = null;
        while (context.Execution.Elapsed - started < TimeSpan.FromSeconds(7))
        {
            var frame = await ReadAtWaypointAsync(after, token);
            after = frame.SystemTimestamp;
            var seen = await recognizer.ReadAsync(frame, token, verifyAbsence: true);
            if (context.Execution.Generation != generation || !context.Execution.IsObservationCurrent(frame))
                throw new ObservationInvalidatedException();
            var rows = recognizer.ReadRows(frame);
            if (seen.Candidate is not null || rows is { Alternatives.Length: > 0 }) return;
            // A lone excluded row also constitutes a cleared list once it has settled.
            var cleared = seen.BlockReason == PickupBlockReason.Excluded
                || (seen.BlockReason == PickupBlockReason.None && rows is null);
            if (cleared)
            {
                emptySince ??= after;
                if (after - emptySince >= quietPeriod) return;
            }
            else emptySince = null;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
        }
        throw new NavigationException("工具动作后交互列表仍未稳定，已停步。");
    }

    private async Task<FrameSnapshot> ReadAtWaypointAsync(TimeSpan after, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(after, deadline.Token);
                if (frame.SystemTimestamp > after && context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame)) return frame;
                after = frame.SystemTimestamp > after ? frame.SystemTimestamp : after;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(30), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("到点后未取得新的有效画面，已停步。"); }
    }

    public async Task<bool> CollectAsync(CancellationToken token) =>
        (await CollectDetailedAsync(token, expectEgg: false)).ToolUsed;

    public async Task<CollectSummary> CollectDetailedAsync(CancellationToken token, bool expectEgg = false)
    {
        var last = Stopwatch.GetElapsedTime(0);
        var visited = new HashSet<int>();
        var eggPriorityChecked = new HashSet<int>();
        var toolUsed = false;
        var pickedCount = 0;
        var eggsCollected = 0;
        var confirmGatherCleared = false;
        var misses = 0;
        var unreadable = 0;
        var scrollRetries = 0;
        var unstableListFrames = 0;
        var sawBlockedPrompt = false;
        var generation = context.Execution.Generation;
        int? scrollFrom = null;
        string? previousKey = null;
        var repeats = 0;
        var pollDelayMs = context.SmoothHumanizedMode ? 180 : 250;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var frame = await ReadAtWaypointAsync(last, token);
            last = frame.SystemTimestamp;
            if (generation != context.Execution.Generation)
            {
                // The character might have moved during a pause. Reconfirm the waypoint before any collection.
                throw new ObservationInvalidatedException();
            }
            var check = await recognizer.ReadAsync(frame, token);
            if (!context.Execution.IsObservationCurrent(frame)) continue;
            if (check.Candidate is { } item && !check.Blocked)
            {
                misses = 0;
                // On egg waypoints, if a non-egg (e.g. 灌木) is selected while other collectible rows exist,
                // inspect the alternative rows first so eggs are prioritized over nearby bushes.
                if (expectEgg && eggsCollected == 0 && !item.IsEgg
                    && recognizer.ReadRows(frame) is { Alternatives.Length: > 0 } priorityRows)
                {
                    eggPriorityChecked.Add(priorityRows.Selected);
                    var uninspected = priorityRows.Alternatives.Where(index => !eggPriorityChecked.Contains(index))
                        .OrderBy(index => Math.Abs(index - priorityRows.Selected)).Cast<int?>().FirstOrDefault();
                    if (uninspected is { } nextRow)
                    {
                        var nextScrollRetries = scrollFrom == priorityRows.Selected ? scrollRetries + 1 : 0;
                        if (nextScrollRetries < 3)
                        {
                            var freshPriority = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
                            if (freshPriority is not null && freshPriority.Id > frame.Id && frame.SameViewport(freshPriority)
                                && context.Execution.IsObservationCurrent(freshPriority) && NavigationSession.Fresh(freshPriority, 1000)
                                && recognizer.ReadRows(freshPriority) is { } proof && proof.Selected == priorityRows.Selected
                                && proof.Alternatives.Contains(nextRow))
                            {
                                try
                                {
                                    await context.Input.ScrollAsync(freshPriority, Math.Sign(priorityRows.Selected - nextRow), token);
                                    scrollRetries = nextScrollRetries;
                                    scrollFrom = priorityRows.Selected;
                                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(pollDelayMs), token);
                                    continue;
                                }
                                catch (ObservationInvalidatedException) { }
                            }
                        }
                    }
                }
                if (previousKey == item.Key && repeats >= 12)
                    throw new NavigationException("同一点位连续交互后目标仍相同，已停步。");
                var kind = await InteractAsync(frame, check, token);
                if (kind is null)
                {
                    if (++unreadable >= 4) throw new NavigationException("点位采集选中行持续变化，未能确认输入。");
                }
                else
                {
                    if (item.Key != previousKey) repeats = 0;
                    previousKey = item.Key;
                    repeats++;
                    pickedCount++;
                    if (item.IsEgg) eggsCollected++;
                    toolUsed |= kind != PickupKind.Gather;
                    confirmGatherCleared = kind == PickupKind.Gather && !item.IsEgg;
                    unreadable = 0;
                    visited.Clear();
                    eggPriorityChecked.Clear();
                    scrollFrom = null;
                    scrollRetries = 0;
                    if (!confirmGatherCleared)
                    {
                        previousKey = null;
                        repeats = 0;
                        continue;
                    }
                }
            }
            else if (recognizer.ReadRows(frame) is { } rows)
            {
                if (check.Blocked) sawBlockedPrompt = true;
                previousKey = null;
                repeats = 0;
                misses = 0;
                if (check.BlockReason == PickupBlockReason.Unrecognized && recognizer.IsPromptVisible(frame) && ++unreadable < 3)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(pollDelayMs), token);
                    continue;
                }
                visited.Add(rows.Selected);
                var other = rows.Alternatives.Where(index => !visited.Contains(index))
                    .OrderBy(index => Math.Abs(index - rows.Selected)).Cast<int?>().FirstOrDefault();
                if (other is null)
                {
                    if (expectEgg && eggsCollected == 0 && sawBlockedPrompt)
                        context.Log("蛋点交互列表已扫描完毕，但未发现可拾取的蛋条目");
                    return new(toolUsed, pickedCount, eggsCollected);
                }
                var nextScrollRetries = scrollFrom == rows.Selected ? scrollRetries + 1 : 0;
                if (nextScrollRetries >= 3) throw new NavigationException("滚轮操作后 F 选中行仍未切换，已停步。");
                // OCR may have taken time; verify the list again before scrolling.
                var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
                if (fresh is null || fresh.Id <= frame.Id || !frame.SameViewport(fresh) || !context.Execution.IsObservationCurrent(frame)
                    || !context.Execution.IsObservationCurrent(fresh) || !NavigationSession.Fresh(fresh, 1000)
                    || recognizer.ReadRows(fresh) is not { } proof || proof.Selected != rows.Selected
                    || !proof.Alternatives.Contains(other.Value) || !NavigationSession.Fresh(fresh, 1000))
                {
                    if (++unstableListFrames >= 4) throw new NavigationException("点位交互列表持续变化，未能确认滚轮目标。");
                    continue;
                }
                try { await context.Input.ScrollAsync(fresh, Math.Sign(rows.Selected - other.Value), token); }
                catch (ObservationInvalidatedException)
                {
                    if (++unstableListFrames >= 4) throw new NavigationException("滚轮操作前持续未取得可用画面，已停步。");
                    continue;
                }
                unstableListFrames = 0;
                scrollRetries = nextScrollRetries;
                scrollFrom = rows.Selected;
            }
            else if (check.BlockReason != PickupBlockReason.Unrecognized || ++unreadable >= 3)
            {
                if (check.Blocked || recognizer.IsInteractKeyVisible(frame)) sawBlockedPrompt = true;
                previousKey = null;
                repeats = 0;
                // Wait patiently after stopping/landing OR after picking a bush (animation hides F for ~600-900ms)
                // so a nearby egg prompt has time to appear instead of exiting prematurely on frame 1.
                var requiredMisses = confirmGatherCleared
                    ? (expectEgg && eggsCollected == 0 ? 5 : 3)
                    : (expectEgg && eggsCollected == 0 ? 3 : (context.SmoothHumanizedMode ? 2 : 1));
                if (++misses >= requiredMisses)
                {
                    if (expectEgg && eggsCollected == 0 && sawBlockedPrompt)
                        context.Log("蛋点曾出现 F 交互提示但未能识别为可拾取蛋");
                    return new(toolUsed, pickedCount, eggsCollected);
                }
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(pollDelayMs), token);
        }
    }
}
