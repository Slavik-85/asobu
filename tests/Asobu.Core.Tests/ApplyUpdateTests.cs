using Asobu.Core;
using Asobu.Core.Download;
using Asobu.Core.Instances;
using Asobu.Core.Mods;

namespace Asobu.Core.Tests;

/// <summary>The Update button on the mods list, which has its own way in rather than reinstalling.</summary>
public class ApplyUpdateTests : IDisposable
{
    private readonly AsobuPaths _paths = new(Directory.CreateTempSubdirectory("asobu-update-").FullName);
    private readonly Instance _instance = new() { Id = "i", Name = "i", Folder = "i", MinecraftVersion = "1.21.1", Loader = "fabric" };

    public void Dispose() => Directory.Delete(_paths.Root, recursive: true);

    private sealed class Shop(byte[] jar) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(jar) });
    }

    private sealed class Heard : IProgress<DownloadProgress>
    {
        public List<double> Fractions { get; } = [];
        public void Report(DownloadProgress value) => Fractions.Add(value.Fraction);
    }

    private async Task<(string Mods, AsobuLauncher.ModSwapResult Result, List<double> Fractions)> Update(string installed)
    {
        var jar = new byte[500_000];
        var mods = ModScanner.ModsDirectory(_paths, _instance.Folder);
        Directory.CreateDirectory(mods);
        File.WriteAllText(Path.Combine(mods, installed), "old");

        var heard = new Heard();
        var result = await new AsobuLauncher(new HttpClient(new Shop(jar)), _paths).ApplyUpdateAsync(
            _instance,
            new AsobuLauncher.ModUpdate(
                Path.Combine(mods, installed), "a-1.jar", "a-2.jar", "https://cdn.test/a-2.jar", null, jar.Length, ModProvider.Modrinth),
            heard);

        return (mods, result, heard.Fractions);
    }

    [Theory]
    [InlineData("a-1.jar.disabled", "a-2.jar.disabled")]
    [InlineData("a-1.jar", "a-2.jar")]
    public async Task A_mod_is_as_on_or_off_after_an_update_as_before_it(string before, string after)
    {
        var (mods, result, _) = await Update(before);

        Assert.Equal(after, result.Installed);
        Assert.Equal([after], Directory.GetFiles(mods).Select(Path.GetFileName));
    }

    [Fact]
    public async Task The_bar_moves_while_one_file_downloads()
    {
        var (_, _, fractions) = await Update("a-1.jar");

        Assert.Equal(fractions.Order(), fractions);
        Assert.Contains(fractions, fraction => fraction is > 0 and < 1);
        Assert.Equal(1, fractions[^1]);
    }
}
