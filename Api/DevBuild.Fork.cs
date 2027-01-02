using LFHub.Db;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LFHub.Api;

/// <summary>
/// Fork: a development build of LoopFollow, handed over by its GitHub build and installed on an
/// iPhone from a link, in place of installing from Xcode. A development build keeps the watch's
/// Developer setting for frequent complication updates, which a TestFlight build does not.
/// <para>
/// PUT /dev/build takes the build with the upload token (LFHUB_DEVBUILD_TOKEN) and keeps the newest
/// one on the dyno's own disk, which a restart empties, and a copy in the database (DevBuildVault)
/// from which it is brought back after one, unless the database has no room for it.
/// GET /dev/install/{code} is the page with the install button, for the holder of the link code
/// (LFHUB_DEVBUILD_LINK); the manifest and the build itself are under it. With either setting
/// unset, none of these exist. With <c>kind=mac</c> the upload is the Mac app, zipped, which the
/// page offers beside the iPhone's with the command that installs it.
/// </para>
/// </summary>
public static partial class DevBuild
{
    public const string UploadPath = "/dev/build";
    public const string TokenHeader = "X-LFHub-DevBuild";

    /// The largest build taken. LoopFollow's is some 130 MB.
    public const long MaxBytes = 400L * 1024 * 1024;

    /// <param name="Title">The app's name, as its file on a Mac is called.</param>
    /// <param name="At">When it arrived, Unix seconds.</param>
    public sealed record Meta(string Bundle, string Version, string Build, string Commit, string Title, long At, long Bytes);

    public const string IPhone = "ios";
    public const string Mac = "mac";
    /// Trio's iPhone build, sent with <c>slot=trio</c>, kept apart from LoopFollow's.
    public const string Trio = "trio";

    /// The cap on a request's body where it is this upload's; null for every other request.
    public static long? BodyLimit(PathString path) => path.Equals(UploadPath) ? MaxBytes : null;

    [GeneratedRegex(@"^[A-Za-z0-9.\-]{1,120}$")]
    private static partial Regex Plain();

    /// An app's name: as `Plain`, and spaces.
    [GeneratedRegex(@"^[A-Za-z0-9.\- ]{1,60}$")]
    private static partial Regex Name();

    /// With a `vault`, each build is also kept in the database, and after a restart, which empties
    /// the disk, brought back from it.
    public static void Map(WebApplication app, string? uploadToken, string? linkCode, string? directory = null,
        DevBuildVault? vault = null)
    {
        if (string.IsNullOrEmpty(uploadToken) || string.IsNullOrEmpty(linkCode)) return;
        var time = app.Services.GetRequiredService<TimeProvider>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LFHub.DevBuild");
        var dir = directory ?? Path.Combine(Path.GetTempPath(), "lfhub-devbuild");
        // Each kind's newest build and what it is.
        string BuildFile(string kind) => Path.Combine(dir, kind == Mac ? "mac.zip" : kind == Trio ? "trio.ipa" : "app.ipa");
        string AboutFile(string kind) => Path.Combine(dir, kind == Mac ? "mac.txt" : kind == Trio ? "trio.txt" : "meta.json");
        var gate = new SemaphoreSlim(1, 1);
        // Set while builds are brought back from the database after a start.
        var restoring = vault is not null;
        if (vault is not null)
        {
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    await vault.EnsureAsync();
                    Directory.CreateDirectory(dir);
                    foreach (var slot in DevBuildVault.Slots)
                    {
                        if (File.Exists(BuildFile(slot)) && File.Exists(AboutFile(slot))) continue;
                        if (await vault.RestoreAsync(slot, BuildFile(slot)) is not { } about) continue;
                        File.WriteAllText(AboutFile(slot), about);
                        log.LogInformation("Development build ({Kind}) brought back from the database", slot);
                    }
                }
                catch (Exception e)
                {
                    log.LogWarning("Development builds not brought back from the database: {Why}", e.Message);
                }
                finally
                {
                    restoring = false;
                    gate.Release();
                }
            }));
        }
        // Wrong tokens and codes, across the hub, so neither can be guessed at speed.
        var wrong = new SlidingWindowLimiter<string>(10, TimeSpan.FromMinutes(1), time);

        bool Same(string? given, string secret) => given is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(secret));

        Meta? Read(string kind = IPhone)
        {
            var metaFile = AboutFile(kind);
            try
            {
                if (!File.Exists(metaFile) || !File.Exists(BuildFile(kind))) return null;
                // One value a line, in the record's order; the hub is built without reflection,
                // so not as JSON.
                var lines = File.ReadAllLines(metaFile);
                return lines.Length >= 7 && long.TryParse(lines[5], out var at) && long.TryParse(lines[6], out var size)
                    ? new Meta(lines[0], lines[1], lines[2], lines[3], lines[4], at, size)
                    : null;
            }
            catch
            {
                return null;
            }
        }

        IResult? Refuse(string? code)
        {
            if (Same(code, linkCode)) return null;
            return wrong.TryTake("link") ? Results.NotFound() : Results.StatusCode(429);
        }

        app.MapPut(UploadPath, async (HttpContext ctx) =>
        {
            if (!Same(ctx.Request.Headers[TokenHeader].ToString(), uploadToken))
            {
                ctx.Response.StatusCode = wrong.TryTake("upload") ? 401 : 429;
                return;
            }
            var q = ctx.Request.Query;
            string bundle = q["bundle"].ToString(), version = q["version"].ToString(), build = q["build"].ToString(),
                commit = q["commit"].ToString();
            var kind = q["slot"].ToString() == Trio ? Trio : q["kind"].ToString() == Mac ? Mac : IPhone;
            var title = q["app"].ToString() is { Length: > 0 } named ? named : kind == Trio ? "Trio" : "LoopFollow";
            var ipa = BuildFile(kind);
            var metaFile = AboutFile(kind);
            if (!Plain().IsMatch(bundle) || !Plain().IsMatch(version) || !Plain().IsMatch(build) || !Plain().IsMatch(commit)
                || !Name().IsMatch(title))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("bundle, version, build and commit are needed, in letters, digits, dots and dashes\n");
                return;
            }
            if (!await gate.WaitAsync(0))
            {
                ctx.Response.StatusCode = 409;
                await ctx.Response.WriteAsync("another build is arriving\n");
                return;
            }
            try
            {
                // The answer starts before the build has arrived, so the platform's wait for a first
                // byte does not end the upload; its last line says how it went.
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync("receiving\n");
                await ctx.Response.Body.FlushAsync();

                Directory.CreateDirectory(dir);
                var arriving = ipa + ".part";
                long bytes;
                await using (var file = File.Create(arriving))
                {
                    await ctx.Request.Body.CopyToAsync(file, ctx.RequestAborted);
                    bytes = file.Length;
                }
                if (bytes < 1024)
                {
                    File.Delete(arriving);
                    await ctx.Response.WriteAsync("failed: no build in the request\n");
                    return;
                }
                File.Move(arriving, ipa, overwrite: true);
                var meta = new Meta(bundle, version, build, commit, title, time.GetUtcNow().ToUnixTimeSeconds(), bytes);
                string[] lines = [meta.Bundle, meta.Version, meta.Build, meta.Commit, meta.Title, meta.At.ToString(), meta.Bytes.ToString()];
                File.WriteAllLines(metaFile, lines);
                if (vault is not null)
                {
                    // Kept in the database too, unless that would crowd it; the build is on disk either way.
                    try
                    {
                        var why = await vault.SaveAsync(kind, ipa, string.Join('\n', lines) + "\n", async () =>
                        {
                            // A line now and then, so the platform does not take the wait for a stall.
                            await ctx.Response.WriteAsync("saving\n");
                            await ctx.Response.Body.FlushAsync();
                        });
                        await ctx.Response.WriteAsync(why is null
                            ? "kept across restarts\n"
                            : $"not kept across restarts: {why}\n");
                        if (why is not null) log.LogWarning("Development build ({Kind}) not kept in the database: {Why}", kind, why);
                    }
                    catch (Exception e)
                    {
                        log.LogWarning("Development build ({Kind}) not kept in the database: {Why}", kind, e.Message);
                        await ctx.Response.WriteAsync("not kept across restarts: the database refused it\n");
                    }
                }
                log.LogInformation("Development build ({Kind}) {Version} ({Build}) of {Commit} stored, {Megabytes} MB",
                    kind, version, build, commit, bytes / (1024 * 1024));
                await ctx.Response.WriteAsync($"stored {bytes}\n");
            }
            catch (Exception e)
            {
                log.LogWarning("Development build not stored: {Why}", e.Message);
                if (!ctx.RequestAborted.IsCancellationRequested)
                    await ctx.Response.WriteAsync("failed: " + e.GetType().Name + "\n");
            }
            finally
            {
                gate.Release();
            }
        });

        app.MapGet("/dev/install/{code}", async (string code, HttpContext ctx) =>
        {
            if (Refuse(code) is { } no) return no;
            ctx.Response.Headers.CacheControl = "no-store";
            // At the foot of the page: how full the database is, measured now.
            var foot = "";
            if (vault is not null)
            {
                try
                {
                    foot = DatabaseLine(await vault.SizeAsync(ctx.RequestAborted), DevBuildVault.Capacity, vault.SaveLimit);
                }
                catch (Exception e)
                {
                    log.LogWarning("Database size not read for the install page: {Why}", e.Message);
                    foot = "<p class=\"s d\">Database size: could not be read just now.</p>";
                }
            }
            var meta = Read();
            var mac = Read(Mac);
            var trio = Read(Trio);
            if (meta is null && mac is null && trio is null)
                return Results.Content(restoring
                    ? Page("Builds are coming back", "<p>The hub has just restarted and is bringing its development builds back. Reload this page in a minute.</p>" + foot)
                    : Page("No build is waiting", "<p>The hub has no development build right now. Run the build again, then reload this page.</p>" + foot),
                    "text/html; charset=utf-8");
            var under = $"https://{ctx.Request.Host}/dev/install/{Uri.EscapeDataString(code)}";
            string When(Meta m) => TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone)
                ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(m.At), zone).ToString("MMM d, h:mm tt") + " ET"
                : DateTimeOffset.FromUnixTimeSeconds(m.At).ToString("MMM d, HH:mm") + " UTC";
            string Summary(Meta m) => $"""
                <p class="v">{WebUtility.HtmlEncode(m.Version)} ({WebUtility.HtmlEncode(m.Build)})</p>
                <p>Commit {WebUtility.HtmlEncode(m.Commit)} · built {WebUtility.HtmlEncode(When(m))} · {m.Bytes / (1024 * 1024)} MB</p>
                """;
            var body = new StringBuilder();
            if (meta is not null)
            {
                var link = "itms-services://?action=download-manifest&url=" + Uri.EscapeDataString(under + "/manifest.plist");
                body.Append($"""
                    <h2>LoopFollow · iPhone</h2>
                    {Summary(meta)}
                    <p><a class="b" href="{WebUtility.HtmlEncode(link)}">Install on this iPhone</a></p>
                    <p class="s">Open this page in Safari on the iPhone. After tapping Install, the app updates on the Home Screen; the watch gets its copy from the iPhone.</p>
                    """);
            }
            if (mac is not null)
            {
                body.Append($"""
                    <h2>LoopFollow · Mac</h2>
                    {Summary(mac)}
                    <p class="s">On the Mac, paste this into Terminal. It closes {WebUtility.HtmlEncode(mac.Title)}, puts the new copy in Applications and opens it.</p>
                    <pre>{WebUtility.HtmlEncode(MacCommand(mac, under + "/mac.zip"))}</pre>
                    <p class="s">Or <a href="{WebUtility.HtmlEncode(under + "/mac.zip")}">download the zip</a>; a copy downloaded in a browser has to be allowed under System Settings, Privacy &amp; Security before it opens.</p>
                    """);
            }
            if (trio is not null)
            {
                var link = "itms-services://?action=download-manifest&url=" + Uri.EscapeDataString(under + "/trio.plist");
                body.Append($"""
                    <h2>Trio · iPhone</h2>
                    {Summary(trio)}
                    <p><a class="b" href="{WebUtility.HtmlEncode(link)}">Install Trio on this iPhone</a></p>
                    <p class="s">Open this page in Safari on the iPhone that runs Trio. The watch gets its copy from the iPhone.</p>
                    """);
            }
            body.Append(foot);
            return Results.Content(Page("Development builds", body.ToString()), "text/html; charset=utf-8");
        });

        app.MapGet("/dev/install/{code}/manifest.plist", (string code, HttpContext ctx) =>
        {
            if (Refuse(code) is { } no) return no;
            if (Read() is not { } meta) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-store";
            var url = $"https://{ctx.Request.Host}/dev/install/{Uri.EscapeDataString(code)}/app.ipa";
            return Results.Content(Manifest(meta, url), "text/xml; charset=utf-8");
        });

        app.MapGet("/dev/install/{code}/app.ipa", (string code) =>
        {
            if (Refuse(code) is { } no) return no;
            return Read() is null
                ? Results.NotFound()
                : Results.File(BuildFile(IPhone), "application/octet-stream", "LoopFollow.ipa", enableRangeProcessing: true);
        });

        app.MapGet("/dev/install/{code}/trio.plist", (string code, HttpContext ctx) =>
        {
            if (Refuse(code) is { } no) return no;
            if (Read(Trio) is not { } meta) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-store";
            var url = $"https://{ctx.Request.Host}/dev/install/{Uri.EscapeDataString(code)}/trio.ipa";
            return Results.Content(Manifest(meta, url), "text/xml; charset=utf-8");
        });

        app.MapGet("/dev/install/{code}/trio.ipa", (string code) =>
        {
            if (Refuse(code) is { } no) return no;
            return Read(Trio) is null
                ? Results.NotFound()
                : Results.File(BuildFile(Trio), "application/octet-stream", "Trio.ipa", enableRangeProcessing: true);
        });

        app.MapGet("/dev/install/{code}/mac.zip", (string code) =>
        {
            if (Refuse(code) is { } no) return no;
            return Read(Mac) is null
                ? Results.NotFound()
                : Results.File(BuildFile(Mac), "application/zip", "LoopFollow-mac.zip", enableRangeProcessing: true);
        });
    }

    /// The line at the foot of the install page: the database's size against what its plan allows,
    /// and whether a build can still be kept in it.
    public static string DatabaseLine(long used, long capacity, long saveLimit)
    {
        const long mb = 1024 * 1024;
        var percent = capacity > 0 ? used * 100 / capacity : 0;
        var room = used < saveLimit
            ? $"Builds are kept across restarts while it stays under {saveLimit / mb:N0} MB."
            : $"It is past {saveLimit / mb:N0} MB, so new builds are not kept across restarts.";
        return $"<p class=\"s d\">Database: {used / mb:N0} MB of {capacity / mb:N0} MB ({percent}%). {room}</p>";
    }

    /// What installs the Mac app from Terminal: a download made there is not held back as one made
    /// in a browser is.
    public static string MacCommand(Meta mac, string zipUrl) =>
        $"osascript -e 'quit app \"{mac.Title}\"'; curl -fL '{zipUrl}' -o /tmp/lf-mac.zip && rm -rf '/Applications/{mac.Title}.app' "
        + $"&& ditto -x -k /tmp/lf-mac.zip /Applications && open '/Applications/{mac.Title}.app'";

    /// The manifest iOS reads to install a build from a link.
    public static string Manifest(Meta meta, string ipaUrl) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>items</key>
          <array>
            <dict>
              <key>assets</key>
              <array>
                <dict>
                  <key>kind</key><string>software-package</string>
                  <key>url</key><string>{SecurityElement.Escape(ipaUrl)}</string>
                </dict>
              </array>
              <key>metadata</key>
              <dict>
                <key>bundle-identifier</key><string>{SecurityElement.Escape(meta.Bundle)}</string>
                <key>bundle-version</key><string>{SecurityElement.Escape(meta.Version)}</string>
                <key>kind</key><string>software</string>
                <key>title</key><string>{SecurityElement.Escape(meta.Title)}</string>
              </dict>
            </dict>
          </array>
        </dict>
        </plist>
        """;

    private static string Page(string title, string body) => $$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>{{WebUtility.HtmlEncode(title)}}</title>
        <style>
        body{font:17px -apple-system,system-ui,sans-serif;background:#0b0c0f;color:#eef1f5;margin:0;padding:32px 22px;max-width:520px}
        h1{font-size:24px;margin:0 0 14px} h2{font-size:19px;margin:30px 0 8px;color:#fff} p{line-height:1.45;color:#c3c9d2}
        pre{white-space:pre-wrap;word-break:break-all;background:#161a20;border:1px solid #2a303a;border-radius:10px;padding:12px;font:13px ui-monospace,Menlo,monospace;color:#dfe5ee;user-select:all}
        .d{margin-top:40px;padding-top:14px;border-top:1px solid #2a303a} .v{font-size:20px;color:#fff;margin:0 0 4px}
        .b{display:block;text-align:center;background:#30d158;color:#04140a;font-weight:600;padding:15px;border-radius:14px;text-decoration:none;margin:22px 0}
        .s{font-size:14px;color:#8e97a3}
        </style></head><body><h1>{{WebUtility.HtmlEncode(title)}}</h1>
        {{body}}
        </body></html>
        """;
}
