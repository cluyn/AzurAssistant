namespace AzurAssistant.Platform;

internal readonly record struct RelativeSweepStep(int Dx, int Dy, int DelayMs);

internal static class SmoothPointerCurve
{
    private const int MaxStepDelta = 60;
    private const int MinStepDelayMs = 4;
    private const int MaxBaseStepDelayMs = 16;
    private const int MaxBaseSteps = 160;

    internal static TimeSpan RecommendTurnDuration(int totalDx, int totalDy)
    {
        if (totalDx == 0 && totalDy == 0) return TimeSpan.Zero;
        var ms = Math.Clamp(Math.Round(70 + double.Hypot(totalDx, totalDy) * 0.25), 70d, 380d);
        return TimeSpan.FromMilliseconds(ms);
    }

    internal static IReadOnlyList<RelativeSweepStep> BuildRelativeSweep(int totalDx, int totalDy, TimeSpan duration, Random? jitter = null)
    {
        if (totalDx == 0 && totalDy == 0) return Array.Empty<RelativeSweepStep>();

        var effectiveMs = duration > TimeSpan.Zero
            ? duration.TotalMilliseconds
            : RecommendTurnDuration(totalDx, totalDy).TotalMilliseconds;

        var maxAbs = Math.Max(Math.Abs((long)totalDx), Math.Abs((long)totalDy));
        var timeSteps = effectiveMs / 8.0 >= MaxBaseSteps
            ? MaxBaseSteps
            : Math.Max(1, (int)Math.Round(effectiveMs / 8.0));
        var minStepsForCap = (int)Math.Min(MaxBaseSteps, Math.Ceiling(maxAbs * 1.6 / 55.0));
        var steps = Math.Clamp(Math.Max(timeSteps, minStepsForCap), 1, MaxBaseSteps);

        var avgDelay = effectiveMs / steps;
        var baseDelayMs = avgDelay >= MaxBaseStepDelayMs
            ? MaxBaseStepDelayMs
            : avgDelay <= MinStepDelayMs
                ? MinStepDelayMs
                : Math.Clamp((int)Math.Round(avgDelay), MinStepDelayMs, MaxBaseStepDelayMs);

        var result = new List<RelativeSweepStep>(steps);
        var prevX = 0;
        var prevY = 0;

        // Subtle zero-sum wrist arc for pure horizontal sweeps so camera pans feel organic without drifting pitch.
        var arcAmplitude = 0.0;
        if (jitter is not null && totalDy == 0 && Math.Abs(totalDx) >= 120 && steps >= 6)
        {
            var sign = jitter.Next(2) == 0 ? 1.0 : -1.0;
            arcAmplitude = sign * Math.Clamp(Math.Abs(totalDx) * 0.0045, 2.0, 7.0);
        }

        // Slightly asymmetric natural ease (faster initial wrist acceleration, softer settle into target).
        var accelBias = jitter is null ? 0.5 : 0.42 + jitter.NextDouble() * 0.10;

        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            double eased;
            if (t < accelBias)
            {
                var u = t / accelBias;
                eased = accelBias * u * u * u;
            }
            else
            {
                var u = (1.0 - t) / (1.0 - accelBias);
                eased = 1.0 - (1.0 - accelBias) * u * u * u;
            }
            var targetX = i == steps ? totalDx : (int)Math.Round(totalDx * eased);
            var arcOffset = i == steps ? 0.0 : Math.Sin(Math.PI * t) * arcAmplitude;
            var targetY = i == steps ? totalDy : (int)Math.Round(totalDy * eased + arcOffset);
            var stepDx = (long)targetX - prevX;
            var stepDy = (long)targetY - prevY;
            prevX = targetX;
            prevY = targetY;

            var isLast = i == steps;
            var maxStep = Math.Max(Math.Abs(stepDx), Math.Abs(stepDy));
            if (maxStep <= MaxStepDelta)
            {
                var delayMs = isLast
                    ? 0
                    : jitter is null
                        ? baseDelayMs
                        : Math.Max(MinStepDelayMs, baseDelayMs + jitter.Next(-2, 3));
                result.Add(new RelativeSweepStep((int)stepDx, (int)stepDy, delayMs));
                continue;
            }

            // Split any peak-slope or large-delta step into capped sub-steps while preserving exact total sum.
            var chunks = (int)((maxStep + MaxStepDelta - 1) / MaxStepDelta);
            var qx = stepDx / chunks;
            var rx = stepDx % chunks;
            var qy = stepDy / chunks;
            var ry = stepDy % chunks;
            var absRx = Math.Abs(rx);
            var absRy = Math.Abs(ry);
            var signRx = Math.Sign(rx);
            var signRy = Math.Sign(ry);
            var subBaseDelay = Math.Max(MinStepDelayMs, (int)Math.Round((double)baseDelayMs / chunks));

            for (var c = 0; c < chunks; c++)
            {
                var subDx = (int)(qx + (c < absRx ? signRx : 0));
                var subDy = (int)(qy + (c < absRy ? signRy : 0));
                var isFinalSub = isLast && c == chunks - 1;
                var subDelay = isFinalSub
                    ? 0
                    : jitter is null
                        ? subBaseDelay
                        : Math.Max(MinStepDelayMs, subBaseDelay + jitter.Next(-1, 2));
                result.Add(new RelativeSweepStep(subDx, subDy, subDelay));
            }
        }

        return result;
    }
}
