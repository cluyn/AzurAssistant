using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using KiboWebViewer;

// Support CLI password management: KiboWebViewer.exe --set-password <new-password>
string? cliSetPassword = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--set-password" && i + 1 < args.Length)
    {
        cliSetPassword = args[i + 1];
        break;
    }
}

var configPath = Environment.GetEnvironmentVariable("KIBO_WEB_CONFIG") ?? AuthService.GetDefaultConfigPath();
var markerRoot = Environment.GetEnvironmentVariable("KIBO_MARKER_ROOT") ?? KiboArchiveReader.GetDefaultMarkerRoot();
var caughtPath = KiboCaughtStore.ResolveCaughtPath(configPath);
var auth = new AuthService(configPath, cliSetPassword);

if (cliSetPassword is not null)
{
    Console.WriteLine($"访问密码已更新并保存到 {configPath}");
    return;
}

if (auth.GeneratedInitialPassword is { } initialPassword)
{
    Console.WriteLine("================================================");
    Console.WriteLine($"首次启动已生成访问密码: {initialPassword}");
    Console.WriteLine($"配置文件: {configPath}");
    Console.WriteLine("================================================");
}

var thumbnails = new ThumbnailCache();
var caughtStore = new KiboCaughtStore(caughtPath);
var broadcaster = new ArchiveEventBroadcaster(markerRoot);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
builder.WebHost.UseUrls($"http://{auth.Config.ListenHost}:{auth.Config.Port}");

var app = builder.Build();
app.Lifetime.ApplicationStopping.Register(() => broadcaster.Dispose());

// Security headers on every response
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "same-origin";
    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-cache";
    }
});

app.MapGet("/api/health", () => Results.Ok(new { ok = true }));

app.MapGet("/api/auth/status", (HttpContext ctx) =>
    Results.Ok(new { authenticated = auth.IsAuthenticated(ctx) }));

app.MapPost("/api/auth/login", async (HttpContext ctx) =>
{
    var ip = AuthService.GetClientIp(ctx);
    if (auth.IsRateLimited(ip, out var retryAfter))
    {
        ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
        return Results.Json(new { ok = false, message = $"尝试次数过多，请 {retryAfter} 秒后再试。", retryAfter }, statusCode: 429);
    }

    LoginRequest? body;
    try
    {
        body = await ctx.Request.ReadFromJsonAsync<LoginRequest>(ctx.RequestAborted);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { ok = false, message = "请求格式无效。" });
    }

    var password = body?.Password?.Trim() ?? "";
    if (!auth.VerifyPassword(ip, password))
    {
        await Task.Delay(Random.Shared.Next(180, 360), ctx.RequestAborted);
        return Results.Json(new { ok = false, message = "访问密码不正确，请重试。" }, statusCode: 401);
    }

    var token = auth.IssueSessionToken();
    ctx.Response.Cookies.Append(AuthService.CookieName, token, auth.BuildCookieOptions(ctx));
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/logout", (HttpContext ctx) =>
{
    ctx.Response.Cookies.Delete(AuthService.CookieName, auth.BuildCookieOptions(ctx));
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/cards", (HttpContext ctx, string? date) =>
{
    if (!auth.IsAuthenticated(ctx))
        return Results.Json(new { error = "unauthorized" }, statusCode: 401);

    ctx.Response.Headers["Cache-Control"] = "no-store";
    var data = KiboArchiveReader.Read(markerRoot, date, caughtStore.Snapshot());
    return Results.Ok(data);
});

app.MapPost("/api/cards/caught", async (HttpContext ctx) =>
{
    if (!auth.IsAuthenticated(ctx))
        return Results.Json(new { error = "unauthorized" }, statusCode: 401);

    CaughtToggleRequest? body;
    try
    {
        body = await ctx.Request.ReadFromJsonAsync<CaughtToggleRequest>(ctx.RequestAborted);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { ok = false, message = "请求格式无效。" });
    }

    if (body is null || body.Caught is null || body.Id is null)
        return Results.BadRequest(new { ok = false, message = "请求参数缺失。" });

    var rawId = body.Id;
    var cardId = rawId.Trim();
    if (cardId.Length == 0 || rawId.Length > 200 || cardId.Length > 200 || cardId.Any(char.IsControl))
        return Results.BadRequest(new { ok = false, message = "无效的记录标识。" });

    var caught = body.Caught.Value;
    string? caughtAt;
    try
    {
        caughtAt = caughtStore.SetCaught(cardId, caught);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"保存捕获状态失败: {ex.Message}");
        return Results.Json(new { ok = false, message = "保存标记状态失败，请稍后重试。" }, statusCode: 500);
    }

    broadcaster.BroadcastUpdate("caught", cardId, caught, caughtAt);
    return Results.Ok(new { ok = true, id = cardId, caught, caughtAt });
});

app.MapGet("/api/image/{date}/{fileName}", async (HttpContext ctx, string date, string fileName, string? mode) =>
{
    if (!auth.IsAuthenticated(ctx))
        return Results.StatusCode(401);

    var safePath = KiboArchiveReader.ResolveSafeImagePath(markerRoot, date, fileName);
    if (safePath is null)
        return Results.NotFound();

    var result = await thumbnails.GetOrCreateAsync(safePath, mode ?? "thumb", ctx.RequestAborted);
    if (result is null)
        return Results.NotFound();

    ctx.Response.Headers["Cache-Control"] = "private, max-age=604800, immutable";
    return Results.File(result.Value.Bytes, result.Value.ContentType);
});

app.MapGet("/api/events", async (HttpContext ctx) =>
{
    if (!auth.IsAuthenticated(ctx))
    {
        ctx.Response.StatusCode = 401;
        return;
    }

    ctx.Response.Headers["Content-Type"] = "text/event-stream; charset=utf-8";
    ctx.Response.Headers["Cache-Control"] = "no-cache, no-transform";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var (id, reader) = broadcaster.Subscribe();
    try
    {
        await ctx.Response.WriteAsync("event: ready\ndata: {\"ok\":true}\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

        using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(20));
        var readTask = reader.ReadAsync(ctx.RequestAborted).AsTask();
        var beatTask = heartbeat.WaitForNextTickAsync(ctx.RequestAborted).AsTask();

        while (!ctx.RequestAborted.IsCancellationRequested)
        {
            var finished = await Task.WhenAny(readTask, beatTask);
            if (finished == readTask)
            {
                var payload = await readTask;
                await ctx.Response.WriteAsync($"event: update\ndata: {payload}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                readTask = reader.ReadAsync(ctx.RequestAborted).AsTask();
            }
            else
            {
                if (!await beatTask) break;
                await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                beatTask = heartbeat.WaitForNextTickAsync(ctx.RequestAborted).AsTask();
            }
        }
    }
    catch (OperationCanceledException) { }
    finally
    {
        broadcaster.Unsubscribe(id);
    }
});

app.MapFallbackToFile("index.html");

Console.WriteLine($"KiboWebViewer 监听: http://{auth.Config.ListenHost}:{auth.Config.Port}");
Console.WriteLine($"监控目录: {markerRoot}");
Console.WriteLine($"捕获记录: {caughtStore.FilePath}");
await app.RunAsync();

file sealed record LoginRequest(string? Password);
file sealed record CaughtToggleRequest(string? Id, bool? Caught);

file sealed class ArchiveEventBroadcaster : IDisposable
{
    private readonly string _root;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();
    private readonly Timer _debounceTimer;
    private readonly Timer _pollTimer;
    private FileSystemWatcher? _watcher;
    private string _lastFingerprint = "";
    private bool _disposed;

    public ArchiveEventBroadcaster(string root)
    {
        _root = root;
        _debounceTimer = new Timer(_ => CheckAndBroadcast(), null, Timeout.Infinite, Timeout.Infinite);
        _pollTimer = new Timer(_ =>
        {
            EnsureWatcher();
            CheckAndBroadcast();
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(6));
        EnsureWatcher();
    }

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _subscribers[id] = ch;
        return (id, ch.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
            ch.Writer.TryComplete();
    }

    public void BroadcastUpdate(string reason = "state", string? cardId = null, bool? caught = null, string? caughtAt = null)
    {
        if (_disposed) return;
        var payload = JsonSerializer.Serialize(new
        {
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            reason,
            id = cardId,
            caught,
            caughtAt
        });
        foreach (var (_, ch) in _subscribers)
            ch.Writer.TryWrite(payload);
    }

    private void EnsureWatcher()
    {
        if (_disposed || _watcher is not null || !Directory.Exists(_root)) return;
        try
        {
            var watcher = new FileSystemWatcher(_root, "*.*")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChange = (_, _) => ScheduleCheck();
            RenamedEventHandler onRename = (_, _) => ScheduleCheck();
            watcher.Created += onChange;
            watcher.Changed += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += onRename;
            _watcher = watcher;
        }
        catch { }
    }

    private void ScheduleCheck()
    {
        if (_disposed) return;
        try { _debounceTimer.Change(600, Timeout.Infinite); } catch { }
    }

    private void CheckAndBroadcast()
    {
        if (_disposed) return;
        var fp = ComputeFingerprint();
        if (fp == _lastFingerprint) return;
        _lastFingerprint = fp;
        var payload = JsonSerializer.Serialize(new { ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        foreach (var (_, ch) in _subscribers)
            ch.Writer.TryWrite(payload);
    }

    private string ComputeFingerprint()
    {
        if (!Directory.Exists(_root)) return "";
        try
        {
            var entries = Directory.EnumerateFiles(_root, "特殊奇波*.png", SearchOption.AllDirectories)
                .Select(p =>
                {
                    var fi = new FileInfo(p);
                    return $"{p}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                })
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            var notesPath = Path.Combine(_root, "kibo-ai-notes.json");
            if (File.Exists(notesPath))
            {
                var nfi = new FileInfo(notesPath);
                entries.Add($"ai-notes|{nfi.Length}|{nfi.LastWriteTimeUtc.Ticks}");
            }
            return string.Join('\n', entries);
        }
        catch
        {
            return _lastFingerprint;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Dispose();
        _pollTimer.Dispose();
        _watcher?.Dispose();
        foreach (var (_, ch) in _subscribers)
            ch.Writer.TryComplete();
        _subscribers.Clear();
    }
}
