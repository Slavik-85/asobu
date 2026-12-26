using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Asobu.Core.Minecraft;

/// <summary>One loader build available for a given Minecraft version.</summary>
public sealed record LoaderBuild(string Version, bool Stable);

/// <summary>
/// One question to a loader's service, answered or not but never thrown.
///
/// The four are asked together, so whatever escapes one takes the other three's answers with it.
/// A service that stalled did exactly that: HttpClient reports its own timeout as a cancellation,
/// which nothing caught, and one blocked site left the picker offering nothing but Vanilla.
/// </summary>
internal static class LoaderService
{
    /// <summary>Long enough for Quilt's 700 KB on a slow line, short enough to sit through.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The answer, and whether there was one. Reached with nothing is the service saying it has
    /// no such version; not reached is anything that leaves that unknown.
    /// </summary>
    public static async Task<(T? Answer, bool Reached)> AskAsync<T>(
        HttpClient http, string url, CancellationToken cancellationToken) where T : class
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);

        try
        {
            using var response = await http.GetAsync(url, patience.Token).ConfigureAwait(false);

            // How Fabric and Quilt each say they have nothing for a Minecraft version.
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound) return (null, true);

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);

            return (await JsonSerializer
                .DeserializeAsync<T>(stream, MojangJson.Options, patience.Token)
                .ConfigureAwait(false), true);
        }
        // A page that isn't JSON counts: it is a provider's block notice, not the loader's answer.
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException
                                  || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, false);
        }
    }
}

/// <summary>
/// A Fabric-style metadata service. Both Fabric and Quilt run one, at the same routes and with
/// the same answers, because Quilt is a fork of Fabric and kept the API — so one client serves
/// both and the differences fit in the record below.
///
/// What such a service hands back is a ready-made launcher profile whose inheritsFrom points at
/// the vanilla version — exactly the shape <see cref="VersionResolver"/> already flattens, with
/// libraries carrying bare Maven coordinates plus a repository root, which
/// <see cref="MinecraftInstaller"/> already knows how to fetch. So neither loader needs any new
/// install machinery: each is one more version document.
/// </summary>
/// <param name="Name">For error messages, so a failure says which service did not answer.</param>
/// <param name="Root">Where its loader list and profiles live.</param>
/// <param name="ProfilePrefix">The stem of the profile id it publishes.</param>
/// <param name="MarksStable">
/// Whether the service says outright which builds are stable. Fabric does, on every entry; Quilt
/// does not send the field at all, so stability has to be read off the version string instead.
/// </param>
public sealed record LoaderFlavour(string Name, string Root, string ProfilePrefix, bool MarksStable)
{
    public static readonly LoaderFlavour Fabric = new(
        "Fabric", "https://meta.fabricmc.net/v2/versions/loader/", "fabric-loader", MarksStable: true);

    public static readonly LoaderFlavour Quilt = new(
        "Quilt", "https://meta.quiltmc.org/v3/versions/loader/", "quilt-loader", MarksStable: false);
}

public sealed class FabricStyleMeta(HttpClient http, LoaderFlavour flavour)
{
    /// <summary>Whether the last lookup got no answer, as opposed to the answer "none".</summary>
    public bool IsUnreachable { get; private set; }

    public string ProfileId(string loaderVersion, string gameVersion) =>
        $"{flavour.ProfilePrefix}-{loaderVersion}-{gameVersion}";

    /// <summary>
    /// Loader builds for a Minecraft version, newest first. Empty when the loader has none.
    ///
    /// Sorted here rather than trusted: Fabric answers newest-first, but Quilt's list arrives in
    /// no order at all — 0.20.0-beta.9 ahead of 0.24.0 — so taking the first entry would offer a
    /// year-old prerelease as the current build.
    /// </summary>
    public async Task<IReadOnlyList<LoaderBuild>> GetLoadersAsync(
        string gameVersion, CancellationToken cancellationToken = default)
    {
        var (entries, reached) = await LoaderService
            .AskAsync<List<LoaderEntry>>(http, flavour.Root + Uri.EscapeDataString(gameVersion), cancellationToken)
            .ConfigureAwait(false);

        IsUnreachable = !reached;

        return [.. (entries ?? [])
            .Where(e => e.Loader is { Version.Length: > 0 })
            .Select(e => new LoaderBuild(
                e.Loader!.Version,
                flavour.MarksStable ? e.Loader.Stable : IsStableVersion(e.Loader.Version)))
            .OrderByDescending(build => build, Newest)];
    }

    /// <summary>The newest stable build, falling back to the newest of any kind.</summary>
    public async Task<string?> GetLatestLoaderAsync(string gameVersion, CancellationToken cancellationToken = default)
    {
        var loaders = await GetLoadersAsync(gameVersion, cancellationToken).ConfigureAwait(false);

        return loaders.FirstOrDefault(l => l.Stable)?.Version ?? loaders.FirstOrDefault()?.Version;
    }

    public async Task<VersionJson> GetProfileAsync(
        string gameVersion, string loaderVersion, CancellationToken cancellationToken = default)
    {
        var url = $"{flavour.Root}{Uri.EscapeDataString(gameVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";

        await using var stream = await http.GetStreamAsync(url, cancellationToken).ConfigureAwait(false);

        return await JsonSerializer
            .DeserializeAsync<VersionJson>(stream, MojangJson.Options, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException($"{flavour.Name} returned no profile for {gameVersion}.");
    }

    /// <summary>
    /// Anything carrying a prerelease tag is not stable. Only consulted for a service that does
    /// not say — Quilt marks nothing stable, and every one of its builds would otherwise look
    /// like a beta, leaving the picker offering a beta to everybody.
    /// </summary>
    private static bool IsStableVersion(string version) =>
        !version.Contains("beta", StringComparison.OrdinalIgnoreCase)
        && !version.Contains("alpha", StringComparison.OrdinalIgnoreCase)
        && !version.Contains("pre", StringComparison.OrdinalIgnoreCase)
        && !version.Contains("rc", StringComparison.OrdinalIgnoreCase);

    private static readonly IComparer<LoaderBuild> Newest = Comparer<LoaderBuild>.Create(Compare);

    /// <summary>
    /// Orders two builds oldest to newest: the numbers left to right, and where those tie, a
    /// release ahead of the prerelease that led to it — 0.24.0 beats 0.24.0-beta.3.
    /// </summary>
    private static int Compare(LoaderBuild? left, LoaderBuild? right)
    {
        var a = Numbers(left?.Version);
        var b = Numbers(right?.Version);

        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var difference = (i < a.Count ? a[i] : 0).CompareTo(i < b.Count ? b[i] : 0);
            if (difference != 0) return difference;
        }

        // Same numbers: whichever is not a prerelease is the later one.
        return IsStableVersion(left?.Version ?? "").CompareTo(IsStableVersion(right?.Version ?? ""));
    }

    /// <summary>
    /// The numeric run at the front — "0.24.0" is 0, 24, 0 — stopping at the first prerelease
    /// tag, so the "9" of "-beta.9" cannot outrank a patch number.
    /// </summary>
    private static List<int> Numbers(string? version)
    {
        var numbers = new List<int>();
        if (version is null) return numbers;

        foreach (var part in version.Split(['.', '-', '+'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var value)) break;
            numbers.Add(value);
        }

        return numbers;
    }

    private sealed class LoaderEntry
    {
        [JsonPropertyName("loader")] public LoaderInfo? Loader { get; init; }
    }

    private sealed class LoaderInfo
    {
        [JsonPropertyName("version")] public string Version { get; init; } = "";

        /// <summary>Fabric sends this; Quilt does not, and defaults it to false.</summary>
        [JsonPropertyName("stable")] public bool Stable { get; init; }
    }
}
