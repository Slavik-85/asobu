using System.Net;
using Asobu.Core.Minecraft;

namespace Asobu.Core.Tests;

/// <summary>
/// Which loaders are on offer when their services misbehave. The four are asked together, so one
/// that throws takes the rest with it, and one that failed must not look like one with no builds.
/// </summary>
public class LoaderLookupTests
{
    private const string Fabric = "meta.fabricmc.net";
    private const string Forge = "files.minecraftforge.net";
    private const string NeoForge = "maven.neoforged.net";

    /// <summary>The services as they really answer, each of which can be swapped for a bad day.</summary>
    private sealed class Services : HttpMessageHandler
    {
        public Dictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> Hosts { get; } = new()
        {
            [Fabric] = Says("""[{"loader":{"version":"0.20.1","stable":true}}]"""),
            [Forge] = Says("""{"promos":{"26.4.1-latest":"68.0.2"}}"""),
            [NeoForge] = Says("""{"versions":["21.0.167","21.1.267","21.1.268","26.3.0.1-beta","26.3.0.119","26.4.1.5-beta"]}"""),
        };

        public static Func<CancellationToken, Task<HttpResponseMessage>> Says(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });

        public static async Task<HttpResponseMessage> Stalls(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("never answers");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Hosts[request.RequestUri!.Host](token);
    }

    private static HttpClient Client(Services services) => new(services) { Timeout = TimeSpan.FromMilliseconds(150) };

    [Fact]
    public async Task A_service_that_stalls_is_an_answer_missing_not_an_error()
    {
        var services = new Services { Hosts = { [Fabric] = Services.Stalls, [Forge] = Services.Stalls, [NeoForge] = Services.Stalls } };
        var fabric = new FabricStyleMeta(Client(services), LoaderFlavour.Fabric);
        var catalog = new LoaderCatalog(Client(services));

        Assert.Null(await fabric.GetLatestLoaderAsync("26.4.1"));
        Assert.Null(await catalog.GetForgeVersionAsync("26.4.1"));
        Assert.Null(await catalog.GetNeoForgeVersionAsync("26.3"));

        Assert.True(fabric.IsUnreachable);
        Assert.True(catalog.ForgeUnreachable);
        Assert.True(catalog.NeoForgeUnreachable);
    }

    [Fact]
    public async Task A_service_that_comes_back_is_asked_again()
    {
        var services = new Services();
        var working = services.Hosts[Forge];
        var catalog = new LoaderCatalog(Client(services));

        services.Hosts[Forge] = _ => throw new HttpRequestException("no route");
        Assert.Null(await catalog.GetForgeVersionAsync("26.4.1"));
        Assert.True(catalog.ForgeUnreachable);

        services.Hosts[Forge] = working;
        Assert.Equal("68.0.2", await catalog.GetForgeVersionAsync("26.4.1"));
        Assert.False(catalog.ForgeUnreachable);
    }

    /// <summary>Two lookups at once, the failed one finishing last. Forge is known, so it isn't lost.</summary>
    [Fact]
    public async Task A_late_failure_does_not_undo_an_answer_already_held()
    {
        var services = new Services();
        var working = services.Hosts[Forge];
        var catalog = new LoaderCatalog(Client(services));

        services.Hosts[Forge] = Services.Stalls;
        var stalled = catalog.GetForgeVersionAsync("26.4.1");

        services.Hosts[Forge] = working;
        Assert.Equal("68.0.2", await catalog.GetForgeVersionAsync("26.4.1"));

        await stalled;
        Assert.False(catalog.ForgeUnreachable);
    }

    /// <summary>Fabric answers 400 for a version it never supported, which is a real "none".</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "[]", false)]
    [InlineData(HttpStatusCode.NotFound, "{}", false)]
    [InlineData(HttpStatusCode.Forbidden, "", true)]
    [InlineData(HttpStatusCode.OK, "<html>This site is blocked</html>", true)]
    public async Task Having_no_build_is_told_apart_from_not_answering(HttpStatusCode status, string body, bool unreachable)
    {
        var services = new Services { Hosts = { [Fabric] = Services.Says(body, status) } };
        var fabric = new FabricStyleMeta(Client(services), LoaderFlavour.Fabric);

        Assert.Null(await fabric.GetLatestLoaderAsync("1.8.9"));
        Assert.Equal(unreachable, fabric.IsUnreachable);
    }

    [Fact]
    public async Task Calling_the_lookup_off_still_calls_it_off()
    {
        var services = new Services { Hosts = { [Fabric] = Services.Stalls } };
        using var changedMind = new CancellationTokenSource(20);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FabricStyleMeta(Client(services), LoaderFlavour.Fabric).GetLatestLoaderAsync("26.4.1", changedMind.Token));
    }

    /// <summary>Stable builds only, under both ways Minecraft has numbered itself.</summary>
    [Theory]
    [InlineData("1.21", "21.0.167")]
    [InlineData("1.21.1", "21.1.268")]
    [InlineData("26.3", "26.3.0.119")]
    [InlineData("26.4.1", null)]
    [InlineData("26.3-snapshot-2", null)]
    [InlineData("25w14a", null)]
    public async Task NeoForge_is_found_for_old_and_new_version_numbers(string minecraft, string? build) =>
        Assert.Equal(build, await new LoaderCatalog(Client(new Services())).GetNeoForgeVersionAsync(minecraft));
}
