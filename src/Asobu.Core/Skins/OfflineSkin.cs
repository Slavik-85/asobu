using System.IO.Compression;
using System.Security.Cryptography;
using Asobu.Core.Download;
using Asobu.Core.Instances;
using Asobu.Core.Minecraft;

namespace Asobu.Core.Skins;

/// <summary>
/// Wearing a skin without Mojang, by replacing the one the game falls back to.
///
/// An offline account has no profile for the game to fetch a skin from, so it draws the default
/// player — a texture inside Minecraft's own jar. This is the old trick of opening that jar,
/// putting your skin over steve.png and deleting META-INF, done at launch.
///
/// The downloaded jar is never touched: every instance and account shares it, so an offline
/// account runs on a copy of its own. The jars a mod loader builds have no such copy, because the
/// loader looks for them by name. Those are changed where they are, and changed back from
/// Mojang's originals when somebody else launches.
/// </summary>
public static class OfflineSkin
{
    /// <summary>
    /// Everywhere the default player has been kept: char.png until 1.5, steve and alex until
    /// 1.19.3, and nine names in two arm widths since. The game picks one by hashing the uuid, so
    /// all of them are replaced.
    /// </summary>
    private static readonly string[] Defaults =
    [
        "mob/char.png",
        "assets/minecraft/textures/entity/steve.png",
        "assets/minecraft/textures/entity/alex.png",
        .. from arms in new[] { "wide", "slim" }
           from name in new[] { "alex", "ari", "efe", "kai", "makena", "noor", "steve", "sunny", "zuri" }
           select $"assets/minecraft/textures/entity/player/{arms}/{name}.png",
    ];

    private static string Folder(AsobuPaths paths) => Path.Combine(paths.Root, "skins", "offline");

    private static string SkinFile(AsobuPaths paths, string uuid) => Path.Combine(Folder(paths), uuid + ".png");
    private static string OldSkinFile(AsobuPaths paths, string uuid) => Path.Combine(Folder(paths), uuid + "-old.png");

    /// <summary>
    /// Keeps what an offline account wears. Two sheets, because the game stretches rather than
    /// converts these textures: 64×64, and the 64×32 that versions before 1.8 are laid out for.
    /// </summary>
    public static void Save(AsobuPaths paths, string uuid, byte[] png, byte[] oldPng)
    {
        Directory.CreateDirectory(Folder(paths));
        File.WriteAllBytes(SkinFile(paths, uuid), png);
        File.WriteAllBytes(OldSkinFile(paths, uuid), oldPng);
    }

    /// <summary>
    /// Gets Minecraft's files wearing what this launch should show, and returns the client jar to
    /// run in place of the downloaded one, or null to run that. A null uuid is an account with a
    /// skin of its own, which gets the original players back.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A running game holds a jar that still has an offline skin in it, and this account isn't offline.
    /// </exception>
    public static string? Dress(AsobuPaths paths, VersionJson version, Instance instance, string? offlineUuid)
    {
        var worn = offlineUuid is not null && File.Exists(SkinFile(paths, offlineUuid));

        // An offline account that hasn't worn a skin since the pack went away keeps the pack: it's
        // the only copy of the skin it has on.
        if (worn || offlineUuid is null) RemovePack(paths.InstanceGameDir(instance.Folder));

        // Nobody here has ever worn one, so there is nothing to put on or take off.
        if (!Directory.Exists(Folder(paths))) return null;

        try
        {
            var original = paths.VersionJarFile(version.JarVersionId);
            var wanted = Originals(original);
            byte[] skin = [];

            if (worn)
            {
                skin = File.ReadAllBytes(SkinFile(paths, offlineUuid!));
                var old = File.ReadAllBytes(OldSkinFile(paths, offlineUuid!));

                wanted = wanted.ToDictionary(
                    pair => pair.Key, pair => SkinPng.Size(pair.Value).Height == 32 ? old : skin);
            }

            // ForgeWrapper checks these against its own hashes on every start and rebuilds any that differ.
            var held = !ForgeWrapper.IsWrapped(version)
                       && LoaderJars(paths, instance).Select(jar => TryWear(jar, jar, wanted)).ToList().Contains(false);

            if (held && offlineUuid is null)
                throw new InvalidOperationException(
                    $"An offline account's skin is still in files {instance.Name} shares with another instance. "
                    + "Close any other Minecraft that's running, then start this one again.");

            if (!worn) return null;

            // A folder per skin, so a new one never waits for a running game to let go of the last.
            // The same file name in each, which Forge matches on to keep this jar off its module path.
            var copies = Path.Combine(paths.VersionDir(version.JarVersionId), "skins", offlineUuid!);
            var current = Convert.ToHexString(SHA1.HashData(skin))[..12];
            var copy = Path.Combine(copies, current, version.JarVersionId + ".jar");
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);

            TryWear(original, copy, wanted);

            foreach (var last in Directory.GetDirectories(copies).Where(path => Path.GetFileName(path) != current))
            {
                try { Directory.Delete(last, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }

            return File.Exists(copy) ? copy : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or SkinException)
        {
            // Playing as Steve beats not playing.
            return null;
        }
    }

    /// <summary>The default players as Mojang ships them, by where they sit in the jar.</summary>
    private static Dictionary<string, byte[]> Originals(string jar)
    {
        using var zip = ZipFile.OpenRead(jar);

        return Defaults
            .Select(zip.GetEntry)
            .OfType<ZipArchiveEntry>()
            .ToDictionary(entry => entry.FullName, Read);
    }

    /// <summary>
    /// The jars a loader reads the default players from instead of the client's. Fabric and Quilt
    /// keep a remapped copy in the instance and never check it against the jar it came from; Forge
    /// and NeoForge split or patch one into the shared libraries.
    /// </summary>
    private static List<string> LoaderJars(AsobuPaths paths, Instance instance)
    {
        if (!instance.IsModded) return [];

        var game = paths.InstanceGameDir(instance.Folder);

        if (instance.UsesFabricFamily)
            return [.. new[] { ".fabric", ".quilt", Path.Combine(".cache", "quilt_loader") }
                .Select(cache => Path.Combine(game, cache, "remappedJars"))
                .Where(Directory.Exists)
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*.jar", SearchOption.AllDirectories))];

        var net = Path.Combine(paths.Libraries, "net");

        var split = Folders(Path.Combine(net, "minecraft", "client")).Where(folder =>
            Path.GetFileName(folder) is var name
            && (name == instance.MinecraftVersion || name.StartsWith(instance.MinecraftVersion + "-", StringComparison.Ordinal)));

        var patched = new[] { "minecraftforge", "neoforged" }
            .SelectMany(vendor => Folders(Path.Combine(net, vendor)))
            .SelectMany(Folders)
            .Where(folder => instance.LoaderVersion is { Length: > 0 } build
                             && Path.GetFileName(folder).EndsWith(build, StringComparison.Ordinal));

        return [.. split.Concat(patched).SelectMany(folder => Directory.EnumerateFiles(folder, "*.jar"))];

        static IEnumerable<string> Folders(string path) =>
            Directory.Exists(path) ? Directory.EnumerateDirectories(path) : [];
    }

    /// <summary>
    /// Writes <paramref name="jar"/> with the wanted players in it to <paramref name="destination"/>,
    /// which may be the same file. False when it couldn't be, which is usually a running game
    /// holding it open; it is left as it was.
    /// </summary>
    private static bool TryWear(string jar, string destination, Dictionary<string, byte[]> wanted)
    {
        var building = destination + ".building";

        try
        {
            if (File.Exists(destination) && Wears(destination, wanted)) return true;

            // Built beside it and moved into place, so an interrupted launch never leaves half a jar.
            // Written out entry by entry: ZipArchiveMode.Update leaves empty entries in a form Java
            // can't stream, and streaming is how Forge opens its jars.
            using (var source = ZipFile.OpenRead(jar))
            using (var stream = File.Create(building))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var entry in source.Entries)
                {
                    // The "delete META-INF" step: Java refuses a changed file while the jar is still signed.
                    if (IsSignature(entry)) continue;

                    using var to = zip.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();

                    if (wanted.TryGetValue(entry.FullName, out var png))
                    {
                        to.Write(png);
                        continue;
                    }

                    using var from = entry.Open();
                    from.CopyTo(to);
                }
            }

            if (jar == destination && !File.Exists(jar + OriginalSha1Suffix))
                File.WriteAllText(jar + OriginalSha1Suffix, Downloader.Sha1Async(jar).GetAwaiter().GetResult());

            File.Move(building, destination, overwrite: true);

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try { File.Delete(building); }
            catch (Exception held) when (held is IOException or UnauthorizedAccessException) { }

            // A jar that isn't one never had a skin put in it.
            return e is InvalidDataException;
        }
    }

    private const string OriginalSha1Suffix = ".original-sha1";

    /// <summary>
    /// What a loader's jar hashed to before a skin first went in, or null if none has. Taking the
    /// skin out puts the players back but not the same bytes, and Forge's installer goes by the hash.
    /// </summary>
    public static string? OriginalSha1(string jar) =>
        File.Exists(jar + OriginalSha1Suffix) ? File.ReadAllText(jar + OriginalSha1Suffix) : null;

    /// <summary>Whether every default player this jar has is already the wanted one.</summary>
    private static bool Wears(string jar, Dictionary<string, byte[]> wanted)
    {
        using var zip = ZipFile.OpenRead(jar);

        return wanted.All(pair => zip.GetEntry(pair.Key) is not { } entry || Read(entry).AsSpan().SequenceEqual(pair.Value));
    }

    private static bool IsSignature(ZipArchiveEntry entry) =>
        entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)
        && Path.GetExtension(entry.FullName).ToUpperInvariant() is ".SF" or ".RSA" or ".DSA" or ".EC";

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);

        return bytes.ToArray();
    }

    /// <summary>
    /// Takes out the resource pack earlier builds of Asobu did this with, which would otherwise
    /// cover whatever is in the jar.
    /// </summary>
    public static void RemovePack(string gameDir)
    {
        try
        {
            File.Delete(Path.Combine(gameDir, "resourcepacks", "asobu-skin.zip"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No such folder, or in use by a running game. The next launch tries again.
        }
    }
}
