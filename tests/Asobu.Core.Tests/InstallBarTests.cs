using System.Net;
using Asobu.Core;
using Asobu.Core.Download;
using Asobu.Core.Mods;

namespace Asobu.Core.Tests;

/// <summary>A mod and what it brings fill one bar between them, instead of one each.</summary>
public sealed class InstallBarTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("asobu-bar-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>"mod" needs "lib", which needs "core". Together they are 1,000,000 bytes.</summary>
    private sealed class Shop : HttpMessageHandler
    {
        /// <summary>The one whose lookup never comes back, as HttpClient reports it.</summary>
        public string? Slow { get; init; }

        /// <summary>The one whose first download dies partway.</summary>
        public string? Drops { get; set; }

        private static readonly Dictionary<string, (int Size, string? Needs)> Mods = new()
        {
            ["mod"] = (100_000, "lib"), ["lib"] = (700_000, "core"), ["core"] = (200_000, null),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;

            foreach (var (id, (size, needs)) in Mods)
            {
                if (url == $"https://cdn.test/{id}.jar" && Drops == id)
                {
                    Drops = null;
                    return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new Dropping(size)) { Headers = { ContentLength = size } } });
                }

                if (url.Contains($"/project/{id}/version?") && Slow == id) throw new TaskCanceledException("timed out");

                if (url == $"https://cdn.test/{id}.jar")
                    return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(new byte[size]) });

                if (url.Contains($"/project/{id}/version?"))
                    return Task.FromResult(new HttpResponseMessage { Content = new StringContent($$"""
                        [{"version_type":"release",
                          "dependencies":[{{(needs is null ? "" : $$"""{"project_id":"{{needs}}","dependency_type":"required"}""")}}],
                          "files":[{"url":"https://cdn.test/{{id}}.jar","filename":"{{id}}.jar","primary":true,"size":{{size}}}]}]
                        """) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>Gives half of what it promised and then fails.</summary>
    private sealed class Dropping(int size) : MemoryStream(new byte[size / 2])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? throw new IOException("dropped") : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class Heard : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Reports { get; } = [];
        public void Report(DownloadProgress value) => Reports.Add(value);
    }

    private async Task<(ModInstallResult Result, List<DownloadProgress> Reports)> Install(Shop shop, string? already = null)
    {
        var launcher = new AsobuLauncher(new HttpClient(shop), new AsobuPaths(_root));
        var instance = launcher.Instances.Create("Test", "1.21.1", "fabric", "0.16.0");
        var heard = new Heard();

        if (already is not null)
        {
            var mods = ModScanner.ModsDirectory(launcher.Paths, instance.Folder);
            Directory.CreateDirectory(mods);
            File.WriteAllBytes(Path.Combine(mods, already), new byte[700_000]);
        }

        var result = await launcher.InstallModAsync(
            instance, new CatalogueMod(new ModListing(ModProvider.Modrinth, "mod", "Mod", "", "", null, 1, ""), null), progress: heard);

        return (result, heard.Reports);
    }

    [Fact]
    public async Task A_dependency_already_there_takes_up_none_of_the_bar()
    {
        var (_, reports) = await Install(new Shop(), already: "lib.jar");

        Assert.All(reports, report => Assert.Equal(300_000, report.BytesTotal));
        Assert.Equal(1, reports[^1].Fraction);
    }

    [Fact]
    public async Task A_dependency_nobody_can_look_up_doesnt_stop_the_mod()
    {
        var (result, reports) = await Install(new Shop { Slow = "lib" });

        Assert.Equal("mod.jar", result.FileName);
        Assert.Empty(result.Dependencies);
        Assert.Equal(1, reports[^1].Fraction);
    }

    [Fact]
    public async Task A_download_that_starts_over_doesnt_send_the_bar_back()
    {
        var (result, reports) = await Install(new Shop { Drops = "lib" });
        var fractions = reports.Select(report => report.Fraction).ToList();

        Assert.Equal(["lib.jar", "core.jar"], result.Dependencies);
        Assert.Equal(fractions.Order(), fractions);
        Assert.Equal(1, fractions[^1]);
    }

    [Fact]
    public async Task The_bar_fills_once_across_a_mod_and_its_dependencies()
    {
        var (result, reports) = await Install(new Shop());

        Assert.Equal("mod.jar", result.FileName);
        Assert.Equal(["lib.jar", "core.jar"], result.Dependencies);

        var fractions = reports.Select(report => report.Fraction).ToList();

        Assert.All(reports, report => Assert.Equal(1_000_000, report.BytesTotal));
        Assert.Equal(fractions.Order(), fractions);
        Assert.Contains(0.1, fractions);
        Assert.Contains(0.8, fractions);
        Assert.Single(fractions.Distinct(), 1.0);
    }
}
