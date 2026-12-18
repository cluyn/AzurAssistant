using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Interaction;

public enum PickupKind { Gather, Mining, Logging }

public sealed record PickupItem(ClientPoint Icon, string Name, int VisibleRows, PickupKind Kind = PickupKind.Gather)
{
    public bool IsMysteryEgg => Kind == PickupKind.Gather && Name == EggPickupReward.ItemName;
    public bool IsEgg => Kind == PickupKind.Gather && PickupAllowlistCatalog.IsEggName(Name);
    public string Key => $"{Kind}:{Name}:{VisibleRows}:{Icon.Y / 10}";
}
public enum PickupBlockReason { None, Excluded, Unrecognized }

public sealed record PickupObservation(PickupItem? Candidate = null, PickupBlockReason BlockReason = PickupBlockReason.None)
{
    public bool Blocked => BlockReason != PickupBlockReason.None;
}
public interface IPickupSelection
{
    Task<EggPickupPage> ReadEggPageAsync(FrameSnapshot frame, CancellationToken token) => Task.FromResult(EggPickupPage.Unknown);
    bool ReconfirmsSelection(FrameSnapshot previous, FrameSnapshot current, PickupItem item) => false;
    Task<bool> ConfirmSelectionAsync(FrameSnapshot previous, FrameSnapshot current, PickupItem item, CancellationToken token)
        => Task.FromResult(ReconfirmsSelection(previous, current, item));
}

public interface IPickupRecognizer : IPickupSelection
{
    (int Selected, int[] Alternatives)? ReadRows(FrameSnapshot frame) => null;
    bool IsPromptVisible(FrameSnapshot frame);
    bool IsInteractKeyVisible(FrameSnapshot frame) => IsPromptVisible(frame);
    bool IsToolActive(FrameSnapshot frame, PickupKind kind) => false;
    bool AllowsPickup(string name) => true;
    Task<PickupObservation> ReadAsync(FrameSnapshot frame, CancellationToken token, bool verifyAbsence = false);
}

/// <summary>Recognizes the selected collectible row only. The caller establishes its world-page boundary.</summary>
public sealed class PickupRecognizer : IPickupRecognizer
{
    private readonly PpOcrReader _ocr;
    private readonly InteractionAssets _assets;
    private readonly Func<PickupPreferences>? _preferences;
    internal PickupRecognizer(PpOcrReader ocr, InteractionAssets assets, Func<PickupPreferences>? preferences = null)
    { _ocr = ocr; _assets = assets; _preferences = preferences; }
    public static PickupRecognizer Load(PpOcrReader ocr, string? directory = null, Func<PickupPreferences>? preferences = null) => new(ocr,
        InteractionAssets.Load(directory ?? Path.Combine(AppContext.BaseDirectory, "assets", "realtime")), preferences);

    public Task<EggPickupPage> ReadEggPageAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (frame.Width != _assets.Width || frame.Height != _assets.Height) return Task.FromResult(EggPickupPage.Unknown);
        if (_assets.HasWorldHud(frame)) return Task.FromResult(EggPickupPage.World);
        return EggPickupReward.ReadAsync(_ocr, frame, token);
    }

    public bool IsToolActive(FrameSnapshot frame, PickupKind kind) =>
        _assets.HasToolActivity && frame.Width == _assets.Width && frame.Height == _assets.Height
        && kind != PickupKind.Gather && _assets.Find(frame, "tool-efficiency-label") is not null
        && _assets.Find(frame, kind == PickupKind.Logging ? "logging-active-tool" : "mining-active-tool") is not null;

    public bool AllowsPickup(string name) =>
        PickupAllowlistCatalog.Default.Allows(name, _preferences?.Invoke() ?? PickupPreferences.AllEnabled);
    private (ClientPoint Center, PickupKind Kind)? Collectible(FrameSnapshot frame, PixelRegion row, bool allowSoftGather = false)
    {
        var gather = _assets.Find(frame, "pickup-icon", row);
        var mining = _assets.Version != "1.1" ? _assets.Find(frame, "mining-icon", row) : null;
        var logging = _assets.Version != "1.1" ? _assets.Find(frame, "logging-icon", row) : null;
        var strict = (gather, mining, logging) switch
        {
            ({ } icon, null, null) => (icon.Center, PickupKind.Gather),
            (null, { } icon, null) => (icon.Center, PickupKind.Mining),
            (null, null, { } icon) => (icon.Center, PickupKind.Logging),
            _ => ((ClientPoint Center, PickupKind Kind)?)null
        };
        if (strict is not null || !allowSoftGather) return strict;
        // Bright foliage or dimmed dormant rows can reduce pickup-icon score slightly below 0.85.
        // Accept a soft gather match only when talk/weave/tool icons are clearly absent.
        if (_assets.MatchScore(frame, "talk-icon", row) >= 0.75) return null;
        if (_assets.HasAdditionalHud && _assets.MatchScore(frame, "weave-interaction-icon", row) >= 0.75) return null;
        if (_assets.Version != "1.1"
            && (_assets.MatchScore(frame, "mining-icon", row) >= 0.75 || _assets.MatchScore(frame, "logging-icon", row) >= 0.75))
            return null;
        var softGather = _assets.FindWithThreshold(frame, "pickup-icon", 0.73, row);
        return softGather is not null ? (softGather.Center, PickupKind.Gather) : null;
    }

    // Dormant rows are indented. Their icons only authorize scrolling; F always requires a fresh selected row.
    public (int Selected, int[] Alternatives)? ReadRows(FrameSnapshot frame)
    {
        if (frame.Width != _assets.Width || frame.Height != _assets.Height || _assets.FindInteractKey(frame) is not { } key) return null;
        var selected = (int)Math.Round((key.Center.Y - _assets.FirstRowY) / (double)_assets.RowSpacing);
        var alternatives = new List<int>();
        for (var index = 0; index < _assets.MaxVisibleRows; index++)
        {
            if (index == selected) continue;
            var y = key.Center.Y + (index - selected) * _assets.RowSpacing;
            var region = new PixelRegion(_assets.IconSearchX, y - _assets.RowHeight / 2, _assets.IconSearchWidth + 16, _assets.RowHeight);
            if (Collectible(frame, region, allowSoftGather: true) is not null) alternatives.Add(index);
        }
        return (selected, alternatives.ToArray());
    }

    public bool IsInteractKeyVisible(FrameSnapshot frame) =>
        frame.Width == _assets.Width && frame.Height == _assets.Height && _assets.FindInteractKey(frame) is not null;

    public bool IsPromptVisible(FrameSnapshot frame)
    {
        if (frame.Width != _assets.Width || frame.Height != _assets.Height || _assets.FindInteractKey(frame) is not { } key) return false;
        var row = new PixelRegion(_assets.IconSearchX, key.Center.Y - _assets.RowHeight / 2, _assets.IconSearchWidth, _assets.RowHeight);
        return _assets.Find(frame, "talk-icon", row) is null && Collectible(frame, row, allowSoftGather: true) is not null;
    }
    public async Task<PickupObservation> ReadAsync(FrameSnapshot frame, CancellationToken token, bool verifyAbsence = false)
    {
        token.ThrowIfCancellationRequested();
        if (frame.Width != _assets.Width || frame.Height != _assets.Height) return new(BlockReason: PickupBlockReason.Unrecognized);
        var key = _assets.FindInteractKey(frame);
        if (key is null)
            return verifyAbsence && !HasClearInteractionArea(frame) ? new(BlockReason: PickupBlockReason.Unrecognized) : new();
        var row = new PixelRegion(_assets.IconSearchX, key.Center.Y - _assets.RowHeight / 2, _assets.IconSearchWidth, _assets.RowHeight);
        if (_assets.Find(frame, "talk-icon", row) is not null) return new(BlockReason: PickupBlockReason.Excluded);
        var otherIcon = _assets.HasAdditionalHud ? _assets.Find(frame, "weave-interaction-icon", row)?.Center : null;
        var collectible = otherIcon is null ? Collectible(frame, row, allowSoftGather: true) : null;
        var center = collectible?.Center ?? otherIcon;
        if (center is not { } icon || Math.Abs(icon.Y - key.Center.Y) > _assets.MaxRowDistance)
            return new(BlockReason: PickupBlockReason.Unrecognized);
        if (collectible is { Kind: PickupKind.Logging or PickupKind.Mining } tool)
            return new(new(icon, tool.Kind == PickupKind.Logging ? "砍树" : "挖矿", 1, tool.Kind));
        var nameRegion = new PixelRegion(icon.X + _assets.NameOffsetX,
            icon.Y - _assets.RowHeight / 2, _assets.NameWidth, _assets.RowHeight);
        var text = await _ocr.ReadAsync(frame, token, nameRegion, 2);
        var name = ReadName(text, .70, AllowsPickup);
        var compact = _assets.HasAdditionalHud ? CompactNameRegion(frame, nameRegion) : null;
        if (compact is { } compactArea
            && (name.Length == 0 || name.Any(character => !char.IsLetterOrDigit(character))
                || text.Any(line => line.X + line.Width > compactArea.X + compactArea.Width)))
        {
            // The selected label can end well before the scenery showing through its translucent row.
            var shortText = await _ocr.ReadAsync(frame, token, compactArea, 2);
            var shortName = ReadName(shortText, .72, AllowsPickup);
            if (shortName.Length > 0) { name = shortName; text = shortText; }
        }
        if (collectible is not null && !AllowsPickup(name) && ShouldRetryOcrMisread(name))
        {
            // Nearest-neighbor 2x upscaling can introduce staircase artifacts or clip tight 2-char
            // Chinese labels on slightly soft/compressed frames (e.g. 宝箱->宝机/宝销, 金麦->金专).
            // Only retry at native 1x scale when the label is empty or a short non-catalog string,
            // avoiding extra OCR latency on clearly-recognized disabled official items or long UI labels.
            bool TryAdopt(IReadOnlyList<TextRegion> candidateText, double minConfidence)
            {
                var candidate = ReadName(candidateText, minConfidence, AllowsPickup);
                if (candidate.Length == 0 || !AllowsPickup(candidate)) return false;
                var resolved = PickupAllowlistCatalog.Default.CanonicalName(candidate);
                if (!PickupAllowlistCatalog.IsEggName(resolved) && HasTrailingGlyph(frame, nameRegion, candidate, candidateText))
                    return false;
                name = candidate;
                text = candidateText;
                return true;
            }
            var adopted = false;
            if (compact is { } compactSpan)
                adopted = TryAdopt(await _ocr.ReadAsync(frame, token, compactSpan, 1), .70);
            if (!adopted)
                TryAdopt(await _ocr.ReadAsync(frame, token, nameRegion, 1), .70);
        }
        if (name.Length == 0 && collectible is not null)
        {
            // Low-contrast translucent row fallback: retry once with local contrast enhancement.
            var contrastText = await _ocr.ReadAsync(frame, token, compact ?? nameRegion, 2, OcrPreprocessing.LocalContrast);
            var contrastName = ReadName(contrastText, .66, AllowsPickup);
            if (contrastName.Length > 0 && AllowsPickup(contrastName))
            {
                name = contrastName;
                text = contrastText;
            }
        }
        if (!name.Any(char.IsLetterOrDigit)) return new(BlockReason: PickupBlockReason.Unrecognized);
        if (collectible is null || !AllowsPickup(name)) return new(BlockReason: PickupBlockReason.Excluded);
        var canonical = PickupAllowlistCatalog.Default.CanonicalName(name);
        if (!PickupAllowlistCatalog.IsEggName(canonical) && HasTrailingGlyph(frame, nameRegion, name, text))
            return new(BlockReason: PickupBlockReason.Unrecognized);
        var count = 0;
        for (var i = 0; i < _assets.MaxVisibleRows; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Collectible(frame, new(_assets.IconSearchX,
                _assets.FirstRowY + i * _assets.RowSpacing - _assets.RowHeight / 2, _assets.IconSearchWidth, _assets.RowHeight), allowSoftGather: true) is not null) count++;
        }
        return new(new(icon, canonical, Math.Max(1, count), collectible.Value.Kind));
    }

    public bool ReconfirmsSelection(FrameSnapshot previous, FrameSnapshot current, PickupItem item)
    {
        if (item.Kind == PickupKind.Gather && !AllowsPickup(item.Name) || !previous.SameViewport(current) || current.Width != _assets.Width || current.Height != _assets.Height
            || _assets.FindInteractKey(current) is not { } key)
            return false;
        var row = new PixelRegion(_assets.IconSearchX, key.Center.Y - _assets.RowHeight / 2, _assets.IconSearchWidth, _assets.RowHeight);
        if (_assets.Find(current, "talk-icon", row) is not null || Collectible(current, row, allowSoftGather: true) is not { } selected
            || selected.Kind != item.Kind
            || Math.Abs(selected.Center.X - item.Icon.X) > 2 || Math.Abs(selected.Center.Y - item.Icon.Y) > 2) return false;
        if (item.Kind != PickupKind.Gather) return true;
        var left = item.Icon.X + _assets.NameOffsetX;
        var width = Math.Min(_assets.NameWidth, Math.Max(48, item.Name.Length * 24 + 20));
        var glyphPixels = 0;
        var before = previous.Pixels.Span;
        var after = current.Pixels.Span;
        for (var start = left; start < left + _assets.NameWidth; start += 12)
        {
            var changed = 0;
            var union = 0;
            for (var y = item.Icon.Y - 12; y <= item.Icon.Y + 12; y++)
            for (var x = start; x < Math.Min(start + 12, left + _assets.NameWidth); x++)
            {
                var first = y * previous.Stride + 4 * x;
                var second = y * current.Stride + 4 * x;
                var wasInk = IsNameInk(before[first], before[first + 1], before[first + 2]);
                var isInk = IsNameInk(after[second], after[second + 1], after[second + 2]);
                if (wasInk != isInk) changed++;
                if (wasInk || isInk) union++;
            }
            // Each strip must agree, including empty space following the label, to catch a new suffix or a single different glyph.
            if (changed > Math.Max(2, union * .12)) return false;
            if (start < left + width) glyphPixels += union - changed;
        }
        return glyphPixels >= 24;
    }

    public async Task<bool> ConfirmSelectionAsync(FrameSnapshot previous, FrameSnapshot current, PickupItem item, CancellationToken token)
    {
        if (!previous.SameViewport(current)) return false;
        if (ReconfirmsSelection(previous, current, item)) return true;
        // Scenery can move behind the selected row. Independently read the full label on the input frame.
        var check = await ReadAsync(current, token);
        return check.Candidate is { } selected && selected.Kind == item.Kind && selected.Name == item.Name
            && Math.Abs(selected.Icon.X - item.Icon.X) <= 3 && Math.Abs(selected.Icon.Y - item.Icon.Y) <= 3;
    }

    private static bool IsNameInk(int b, int g, int r) =>
        b <= 170 && g < 155 && r < 146 && b >= g && b - r is >= 7 and <= 65 && g - r is >= 0 and <= 48;

    private static bool HasTrailingGlyph(FrameSnapshot frame, PixelRegion area, string name, IReadOnlyList<TextRegion> text)
    {
        // Chinese glyphs advance 18 pixels in the normalized selected row. OCR can drop a faded
        // suffix while returning a fully confident allowed prefix. Use the detected text bounds for variable
        // advances and for the egg label, whose optional punctuation may be in the box but absent from OCR.
        var start = name != EggPickupReward.ItemName && name.All(c => c is >= '\u3400' and <= '\u9fff')
            ? area.X + 4 + 18 * name.Length
            : (int)Math.Ceiling(text.Max(block => block.X + block.Width)) + 3;
        var end = Math.Min(start + 17, area.X + area.Width - 2);
        var mid = area.Y + area.Height / 2;
        var pixels = frame.Pixels.Span;
        var columns = 0;
        var strokes = 0;
        var occupiedRows = 0;
        for (var x = start; x < end; x++)
        {
            var column = 0;
            for (var dy = -9; dy <= 9; dy++)
            {
                var i = (mid + dy) * frame.Stride + x * 4 + 1;
                var bright = Math.Max(Math.Max(pixels[i - 8], pixels[i + 8]),
                    Math.Max(pixels[i - 2 * frame.Stride], pixels[i + 2 * frame.Stride]));
                if (bright - pixels[i] < 12) continue;
                column++;
                occupiedRows |= 1 << (dy + 9);
            }
            if (column >= 2) columns++;
            strokes += column;
        }
        return columns >= 6 && strokes >= 36 && System.Numerics.BitOperations.PopCount((uint)occupiedRows) >= 8;
    }

    internal static string ReadName(IReadOnlyList<TextRegion> text, double minimumConfidence, Func<string, bool>? allows = null)
    {
        if (text.Count == 0) return "";
        if (!text.Any(t => t.Confidence < minimumConfidence))
            return string.Concat(text.OrderBy(t => t.Y).ThenBy(t => t.X).Select(t => string.Concat(t.Text.Where(c => !char.IsWhiteSpace(c)))));
        // Ignore low-confidence punctuation/scenery fragments if the primary text boxes read cleanly.
        var core = text.Where(t => t.Text.Any(char.IsLetterOrDigit) && t.Confidence >= minimumConfidence - 0.02)
            .OrderBy(t => t.Y).ThenBy(t => t.X).ToArray();
        if (core.Length > 0)
        {
            var joined = string.Concat(core.Select(t => string.Concat(t.Text.Where(c => !char.IsWhiteSpace(c)))));
            if (allows is null || allows(joined)) return joined;
        }
        // Mild confidence rescue (0.60+) strictly when OCR already resolves to an allowed egg/gather item.
        if (allows is not null)
        {
            var rescued = string.Concat(text.Where(t => t.Text.Any(char.IsLetterOrDigit) && t.Confidence >= 0.60)
                .OrderBy(t => t.Y).ThenBy(t => t.X).Select(t => string.Concat(t.Text.Where(c => !char.IsWhiteSpace(c)))));
            if (rescued.Length > 0 && allows(rescued)) return rescued;
        }
        return "";
    }

    private static PixelRegion? CompactNameRegion(FrameSnapshot frame, PixelRegion area)
    {
        // The selected row uses blue-grey glyphs on a pale background, with roughly 18 pixels per Chinese character.
        var pixels = frame.Pixels.Span;
        var lastInk = -1;
        for (var x = 0; x < area.Width; x++)
        {
            var ink = 0;
            for (var y = area.Y + area.Height / 2 - 12; y <= area.Y + area.Height / 2 + 12; y++)
            {
                var at = y * frame.Stride + (area.X + x) * 4;
                int b = pixels[at], g = pixels[at + 1], r = pixels[at + 2];
                if (IsNameInk(b, g, r)) ink++;
            }
            if (ink >= 2) lastInk = x;
            else if (lastInk < 0 && x > 16) return null;
            else if (lastInk >= 0 && x - lastInk > 24)
            {
                var width = Math.Min(area.Width, lastInk + 41);
                return width < area.Width ? area with { Width = width } : null;
            }
        }
        return null;
    }

    internal static bool ShouldRetryOcrMisread(string name)
    {
        if (name.Length == 0) return true;
        if (name.Length > 4) return false;
        return !PickupAllowlistCatalog.Default.IsOfficial(name) && !PickupAllowlistCatalog.IsEggName(name);
    }

    private bool HasClearInteractionArea(FrameSnapshot frame)
    {
        // An animation can hide the F glyph while the row or the world controls are still transitioning.
        if (_assets.Find(frame, "world-menu") is null || _assets.Find(frame, "world-hud") is null) return false;
        var rows = new PixelRegion(_assets.IconSearchX, _assets.FirstRowY - _assets.RowHeight / 2,
            _assets.IconSearchWidth, _assets.RowHeight + (_assets.MaxVisibleRows - 1) * _assets.RowSpacing);
        return _assets.Find(frame, "talk-icon", rows) is null && _assets.Find(frame, "pickup-icon", rows) is null
            && (_assets.Version == "1.1" || _assets.Find(frame, "mining-icon", rows) is null
                && _assets.Find(frame, "logging-icon", rows) is null);
    }
}
