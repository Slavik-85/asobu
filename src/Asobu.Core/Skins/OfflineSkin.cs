using System.IO.Compression;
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
    public static string? Dress(AsobuPaths paths, VersionJson version, Instance instance, string? offlineUuid)
    {
        // Nobody here has ever worn one, so there is nothing to put on or take off.
        if (!Directory.Exists(Folder(paths))) return null;

        try
        {
            var original = paths.VersionJarFile(version.JarVersionId);
            var worn = offlineUuid is not null && File.Exists(SkinFile(paths, offlineUuid));
            var wanted = Originals(original);

            if (worn)
            {
                var skin = File.ReadAllBytes(SkinFile(paths, offlineUuid!));
                var old = File.ReadAllBytes(OldSkinFile(paths, offlineUuid!));

                wanted = wanted.ToDictionary(
                    pair => pair.Key, pair => SkinPng.Size(pair.Value).Height == 32 ? old : skin);
            }

            foreach (var jar in LoaderJars(paths, instance)) TryWear(jar, jar, wanted);

            if (!worn) return null;

            // Under the same file name, which Forge matches on to keep this jar off its module path.
            var copy = Path.Combine(
                paths.VersionDir(version.JarVersionId), "skins", offlineUuid!, version.JarVersionId + ".jar");
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);

            TryWear(original, copy, wanted);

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
    /// which may be the same file. Left as it is when a running game holds it open.
    /// </summary>
    private static void TryWear(string jar, string destination, Dictionary<string, byte[]> wanted)
    {
        var building = destination + ".building";

        try
        {
            if (File.Exists(destination) && Wears(destination, wanted)) return;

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

            File.Move(building, destination, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try { File.Delete(building); }
            catch (Exception held) when (held is IOException or UnauthorizedAccessException) { }
        }
    }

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
            // No such folder, or in use by a running game. It will go next time.
        }
    }
}
