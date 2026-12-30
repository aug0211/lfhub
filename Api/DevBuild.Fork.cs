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
/// one on the dyno's own disk, so it is gone when the dyno restarts and the build is then run again.
/// GET /dev/install/{code} is the page with the install button, for the holder of the link code
/// (LFHUB_DEVBUILD_LINK); the manifest and the build itself are under it. With either setting
/// unset, none of these exist.
/// </para>
/// </summary>
public static partial class DevBuild
{
    public const string UploadPath = "/dev/build";
    public const string TokenHeader = "X-LFHub-DevBuild";

    /// The largest build taken. LoopFollow's is some 130 MB.
    public const long MaxBytes = 400L * 1024 * 1024;

    /// <param name="At">When it arrived, Unix seconds.</param>
    public sealed record Meta(string Bundle, string Version, string Build, string Commit, string Title, long At, long Bytes);

    /// The cap on a request's body where it is this upload's; null for every other request.
    public static long? BodyLimit(PathString path) => path.Equals(UploadPath) ? MaxBytes : null;

    [GeneratedRegex(@"^[A-Za-z0-9.\-]{1,120}$")]
    private static partial Regex Plain();

    public static void Map(WebApplication app, string? uploadToken, string? linkCode, string? directory = null)
    {
        if (string.IsNullOrEmpty(uploadToken) || string.IsNullOrEmpty(linkCode)) return;
        var time = app.Services.GetRequiredService<TimeProvider>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LFHub.DevBuild");
        var dir = directory ?? Path.Combine(Path.GetTempPath(), "lfhub-devbuild");
        var ipa = Path.Combine(dir, "app.ipa");
        var metaFile = Path.Combine(dir, "meta.json");
        var gate = new SemaphoreSlim(1, 1);
        // Wrong tokens and codes, across the hub, so neither can be guessed at speed.
        var wrong = new SlidingWindowLimiter<string>(10, TimeSpan.FromMinutes(1), time);

        bool Same(string? given, string secret) => given is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(secret));

        Meta? Read()
        {
            try
            {
                if (!File.Exists(metaFile) || !File.Exists(ipa)) return null;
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
            if (!Plain().IsMatch(bundle) || !Plain().IsMatch(version) || !Plain().IsMatch(build) || !Plain().IsMatch(commit))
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
                var meta = new Meta(bundle, version, build, commit, "LoopFollow", time.GetUtcNow().ToUnixTimeSeconds(), bytes);
                File.WriteAllLines(metaFile,
                    [meta.Bundle, meta.Version, meta.Build, meta.Commit, meta.Title, meta.At.ToString(), meta.Bytes.ToString()]);
                log.LogInformation("Development build {Version} ({Build}) of {Commit} stored, {Megabytes} MB",
                    version, build, commit, bytes / (1024 * 1024));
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

        app.MapGet("/dev/install/{code}", (string code, HttpContext ctx) =>
        {
            if (Refuse(code) is { } no) return no;
            ctx.Response.Headers.CacheControl = "no-store";
            var meta = Read();
            if (meta is null)
                return Results.Content(Page("No build is waiting",
                    "<p>The hub has no development build right now. It keeps one until it restarts, about once a day. Run the build again, then reload this page.</p>"),
                    "text/html; charset=utf-8");
            var manifest = $"https://{ctx.Request.Host}/dev/install/{Uri.EscapeDataString(code)}/manifest.plist";
            var link = "itms-services://?action=download-manifest&url=" + Uri.EscapeDataString(manifest);
            var eastern = TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone)
                ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(meta.At), zone).ToString("MMM d, h:mm tt") + " ET"
                : DateTimeOffset.FromUnixTimeSeconds(meta.At).ToString("MMM d, HH:mm") + " UTC";
            var body = $"""
                <p class="v">{WebUtility.HtmlEncode(meta.Version)} ({WebUtility.HtmlEncode(meta.Build)})</p>
                <p>Commit {WebUtility.HtmlEncode(meta.Commit)} · built {WebUtility.HtmlEncode(eastern)} · {meta.Bytes / (1024 * 1024)} MB</p>
                <p><a class="b" href="{WebUtility.HtmlEncode(link)}">Install on this iPhone</a></p>
                <p class="s">Open this page in Safari on the iPhone. After tapping Install, the app updates on the Home Screen; the watch gets its copy from the iPhone.</p>
                """;
            return Results.Content(Page("LoopFollow development build", body), "text/html; charset=utf-8");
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
                : Results.File(ipa, "application/octet-stream", "LoopFollow.ipa", enableRangeProcessing: true);
        });
    }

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
        h1{font-size:24px;margin:0 0 14px} p{line-height:1.45;color:#c3c9d2} .v{font-size:20px;color:#fff;margin:0 0 4px}
        .b{display:block;text-align:center;background:#30d158;color:#04140a;font-weight:600;padding:15px;border-radius:14px;text-decoration:none;margin:22px 0}
        .s{font-size:14px;color:#8e97a3}
        </style></head><body><h1>{{WebUtility.HtmlEncode(title)}}</h1>
        {{body}}
        </body></html>
        """;
}
