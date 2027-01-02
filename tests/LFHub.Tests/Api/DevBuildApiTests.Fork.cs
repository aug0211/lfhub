using System.Net;
using LFHub.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.Api;

/// <summary>
/// Fork: a development build handed to the hub and installed from a link (DevBuild), on a test
/// server with the build kept in a folder of its own.
/// </summary>
public sealed class DevBuildApiTests : IAsyncLifetime
{
    private const string Upload = "upload-token-for-tests";
    private const string Link = "link-code-for-tests";
    private const string Query = "?bundle=com.example.LoopFollow&version=9.1.0&build=97&commit=abc1234";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 30, 17, 0, 0, TimeSpan.Zero));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lfhub-devbuild-tests-" + Guid.NewGuid().ToString("N"));
    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_time);
        _app = builder.Build();
        DevBuild.Map(_app, Upload, Link, _dir);
        await _app.StartAsync(Ct);
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private async Task<HttpResponseMessage> Put(string query, string? token, byte[] body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, DevBuild.UploadPath + query)
        {
            Content = new ByteArrayContent(body),
        };
        if (token is not null) request.Headers.Add(DevBuild.TokenHeader, token);
        return await _client.SendAsync(request, Ct);
    }

    private static byte[] Build(int size = 4096)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)(i * 31);
        return bytes;
    }

    [Fact]
    public async Task Upload_NeedsTheToken()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Put(Query, null, Build())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Put(Query, "wrong", Build())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct)).StatusCode);
    }

    [Fact]
    public async Task Upload_NeedsWhatTheManifestNames()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Put("?bundle=com.example.LoopFollow", Upload, Build())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Put(Query.Replace("abc1234", "abc<1234"), Upload, Build())).StatusCode);
    }

    [Fact]
    public async Task ABuild_IsInstalledFromTheLink()
    {
        var build = Build();
        var answer = await Put(Query, Upload, build);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains($"stored {build.Length}", await answer.Content.ReadAsStringAsync(Ct));

        var page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("itms-services://?action=download-manifest", page);
        Assert.Contains("9.1.0 (97)", page);
        Assert.Contains("12:00 PM ET", page);

        var manifest = await (await _client.GetAsync($"/dev/install/{Link}/manifest.plist", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.StartsWith("<?xml", manifest);
        Assert.Contains("<string>com.example.LoopFollow</string>", manifest);
        Assert.Contains($"/dev/install/{Link}/app.ipa</string>", manifest);

        var file = await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(build, await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task TheLink_NeedsItsCode()
    {
        await Put(Query, Upload, Build());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/install/wrong", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/install/wrong/manifest.plist", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/install/wrong/app.ipa", Ct)).StatusCode);
    }

    [Fact]
    public async Task WithNoBuild_ThePageSaysSo()
    {
        var page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("No build is waiting", page);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/dev/install/{Link}/manifest.plist", Ct)).StatusCode);
    }

    [Fact]
    public async Task ANewerBuild_ReplacesTheOneBefore()
    {
        await Put(Query, Upload, Build(2048));
        var newer = Build(8192);
        await Put(Query.Replace("build=97", "build=98"), Upload, newer);
        var file = await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct);
        Assert.Equal(newer, await file.Content.ReadAsByteArrayAsync(Ct));
        var page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("9.1.0 (98)", page);
    }

    [Fact]
    public async Task TheMacBuild_IsOfferedBesideTheIPhones()
    {
        var mac = Build(3000);
        var answer = await Put(Query.Replace("build=97", "build=55") + "&kind=mac&app=Loop%20Follow", Upload, mac);
        Assert.Contains($"stored {mac.Length}", await answer.Content.ReadAsStringAsync(Ct));

        // The Mac's alone: its section, and no iPhone button.
        var page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("· Mac</h2>", page);
        Assert.Contains("9.1.0 (55)", page);
        Assert.Contains("/Applications/Loop Follow.app", page);
        Assert.DoesNotContain("itms-services", page);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct)).StatusCode);

        var file = await _client.GetAsync($"/dev/install/{Link}/mac.zip", Ct);
        Assert.Equal(mac, await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/install/wrong/mac.zip", Ct)).StatusCode);

        // With the iPhone's too, both show, each its own build.
        var phone = Build(5000);
        await Put(Query, Upload, phone);
        page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("LoopFollow · iPhone</h2>", page);
        Assert.Contains("· Mac</h2>", page);
        Assert.Equal(phone, await (await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct)).Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(mac, await (await _client.GetAsync($"/dev/install/{Link}/mac.zip", Ct)).Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task TriosBuild_IsKeptApartFromLoopFollows()
    {
        var phone = Build(5000);
        await Put(Query, Upload, phone);
        var trio = Build(4000);
        var answer = await Put(Query.Replace("build=97", "build=12") + "&slot=trio&app=Trio", Upload, trio);
        Assert.Contains($"stored {trio.Length}", await answer.Content.ReadAsStringAsync(Ct));

        var page = await (await _client.GetAsync($"/dev/install/{Link}", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("LoopFollow · iPhone</h2>", page);
        Assert.Contains("Trio · iPhone</h2>", page);
        Assert.Contains("trio.plist", page);

        // Each its own build.
        Assert.Equal(phone, await (await _client.GetAsync($"/dev/install/{Link}/app.ipa", Ct)).Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(trio, await (await _client.GetAsync($"/dev/install/{Link}/trio.ipa", Ct)).Content.ReadAsByteArrayAsync(Ct));
        var manifest = await (await _client.GetAsync($"/dev/install/{Link}/trio.plist", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("/trio.ipa", manifest);
        Assert.Contains("<string>Trio</string>", manifest);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/install/wrong/trio.ipa", Ct)).StatusCode);
    }

    [Fact]
    public async Task AnAppsName_MayNotCarryACommand()
    {
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Put(Query + "&kind=mac&app=" + Uri.EscapeDataString("x'; rm -rf ~"), Upload, Build())).StatusCode);
    }

    [Fact]
    public void TheMacCommand_InstallsFromTheLink()
    {
        var command = DevBuild.MacCommand(new DevBuild.Meta("b", "9.1.0", "55", "abc", "Loop Follow", 0, 1), "https://hub.example/dev/install/c/mac.zip");
        Assert.Contains("curl -fL 'https://hub.example/dev/install/c/mac.zip'", command);
        Assert.Contains("ditto -x -k /tmp/lf-mac.zip /Applications", command);
        Assert.Contains("open '/Applications/Loop Follow.app'", command);
    }

    [Fact]
    public void TheDatabaseLine_GivesSizeAgainstCapacity_AndWhetherBuildsAreKept()
    {
        const long mb = 1024 * 1024;
        var room = DevBuild.DatabaseLine(212 * mb, 1024 * mb, 650 * mb);
        Assert.Contains("Database: 212 MB of 1,024 MB (20%)", room);
        Assert.Contains("kept across restarts while it stays under 650 MB", room);

        var full = DevBuild.DatabaseLine(700 * mb, 1024 * mb, 650 * mb);
        Assert.Contains("Database: 700 MB of 1,024 MB (68%)", full);
        Assert.Contains("not kept across restarts", full);
    }

    [Fact]
    public void OnlyTheUpload_MayBeLarge()
    {
        Assert.Equal(DevBuild.MaxBytes, DevBuild.BodyLimit("/dev/build"));
        Assert.Null(DevBuild.BodyLimit("/v1/bundle"));
        Assert.Null(DevBuild.BodyLimit("/dev/install/x/app.ipa"));
    }
}
