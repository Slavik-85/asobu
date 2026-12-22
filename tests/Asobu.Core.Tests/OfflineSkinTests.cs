using System.Buffers.Binary;
using System.IO.Compression;
using Asobu.Core.Instances;
using Asobu.Core.Minecraft;
using Asobu.Core.Skins;

namespace Asobu.Core.Tests;

/// <summary>
/// Wearing a skin without Mojang, by putting it over the default players in Minecraft's jar.
///
/// What matters most is what is left alone: the downloaded jar every account shares, and the
/// default players of whoever launches next.
/// </summary>
public class OfflineSkinTests : IDisposable
{
    private const string Uuid = "b50ad385-829d-3141-a216-7e7d7539ba7f";
    private const string Wide = "assets/minecraft/textures/entity/player/wide/steve.png";
    private const string Slim = "assets/minecraft/textures/entity/player/slim/zuri.png";
    private const string Old = "assets/minecraft/textures/entity/steve.png";

    private readonly AsobuPaths _paths = new(Directory.CreateTempSubdirectory("asobu-skin-").FullName);
    private readonly byte[] _skin = Png(64, 1);
    private readonly byte[] _oldSkin = Png(32, 2);

    public void Dispose() => Directory.Delete(_paths.Root, recursive: true);

    private static byte[] Png(int height, byte mark)
    {
        var bytes = new byte[64];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        signature.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 64);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), (uint)height);
        bytes[63] = mark;

        return bytes;
    }

    private static string Jar(string path, params (string Name, byte[] Bytes)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var (name, bytes) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }

        return path;
    }

    private static byte[]? Entry(string jar, string name)
    {
        using var zip = ZipFile.OpenRead(jar);
        if (zip.GetEntry(name) is not { } entry) return null;

        using var stream = entry.Open();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);

        return bytes.ToArray();
    }

    private string Vanilla(string id = "1.21.1") => Jar(_paths.VersionJarFile(id),
        ("META-INF/MANIFEST.MF", [1]), ("META-INF/MOJANGCS.SF", [2]), ("META-INF/MOJANGCS.RSA", [3]),
        ("a.class", [4]), ("assets/", []), (Wide, Png(64, 9)), (Slim, Png(64, 8)));

    private string? Dress(string? uuid, string loader = "vanilla", string? loaderVersion = null, string id = "1.21.1") =>
        OfflineSkin.Dress(_paths, new VersionJson { Id = id },
            new Instance { Id = "i", Name = "i", Folder = "i", MinecraftVersion = id, Loader = loader, LoaderVersion = loaderVersion }, uuid);

    [Fact]
    public void An_offline_account_runs_on_a_copy_with_every_default_player_replaced()
    {
        var vanilla = Vanilla();
        var before = File.ReadAllBytes(vanilla);
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        var jar = Dress(Uuid);

        Assert.NotNull(jar);
        Assert.Equal("1.21.1.jar", Path.GetFileName(jar));
        Assert.Equal(_skin, Entry(jar, Wide));
        Assert.Equal(_skin, Entry(jar, Slim));
        Assert.Equal([4], Entry(jar, "a.class")!);

        // A changed file in a jar that is still signed is one Java refuses to read.
        Assert.Null(Entry(jar, "META-INF/MOJANGCS.SF"));
        Assert.Null(Entry(jar, "META-INF/MOJANGCS.RSA"));

        Assert.Equal(before, File.ReadAllBytes(vanilla));
    }

    /// <summary>
    /// Java can't stream an entry that is both stored and followed by a data descriptor (bit 3),
    /// and Forge streams its jars. .NET's update mode writes empty entries exactly that way.
    /// </summary>
    [Fact]
    public void The_copy_can_be_streamed_by_java()
    {
        Vanilla();
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        var bytes = File.ReadAllBytes(Dress(Uuid)!);

        for (var at = 0; BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)) == 0x04034B50;)
        {
            var header = bytes.AsSpan(at, 30);
            Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) & 8);

            at += 30 + BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[28..])
                + BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
        }
    }

    [Fact]
    public void Anybody_else_runs_the_downloaded_jar()
    {
        Vanilla();
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        Assert.Null(Dress(null));
        Assert.Null(Dress("an account that never picked one"));
    }

    [Fact]
    public void Changing_skins_changes_the_copy()
    {
        Vanilla();
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);
        Dress(Uuid);

        var next = Png(64, 5);
        OfflineSkin.Save(_paths, Uuid, next, _oldSkin);

        var jar = Dress(Uuid)!;

        Assert.Equal(next, Entry(jar, Wide));
        Assert.Single(Directory.GetFiles(Path.Combine(_paths.VersionDir("1.21.1"), "skins"), "*", SearchOption.AllDirectories));
    }

    /// <summary>Windows won't replace a jar a running game has open.</summary>
    [Fact]
    public void A_jar_that_cant_be_put_back_stops_only_accounts_with_a_skin_of_their_own()
    {
        if (!OperatingSystem.IsWindows()) return;

        Vanilla();
        var built = Jar(Path.Combine(_paths.Libraries, "net/minecraft/client/1.21.1-1/client-1.21.1-1-extra.jar"), (Wide, Png(64, 9)));
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);
        Dress(Uuid, "forge", "52.1.0");

        using (File.OpenRead(built))
        {
            Assert.Throws<InvalidOperationException>(() => Dress(null, "forge", "52.1.0"));
            Assert.Null(Dress("an account that never picked one", "forge", "52.1.0"));
        }

        Assert.Null(Dress(null, "forge", "52.1.0"));
        Assert.Equal(Png(64, 9), Entry(built, Wide));
    }

    [Fact]
    public void A_loaders_jar_remembers_its_hash_from_before_the_skin()
    {
        Vanilla();
        var built = Jar(Path.Combine(_paths.Libraries, "net/minecraft/client/1.21.1-1/client-1.21.1-1-extra.jar"), (Wide, Png(64, 9)));
        var sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(built)));
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        Assert.Null(OfflineSkin.OriginalSha1(built));

        Dress(Uuid, "forge", "52.1.0");
        Dress(null, "forge", "52.1.0");

        Assert.Equal(sha1, OfflineSkin.OriginalSha1(built), ignoreCase: true);
    }

    /// <summary>1.7 stretches a 64×64 sheet over a 64×32 layout, so it gets the short one.</summary>
    [Fact]
    public void A_version_laid_out_for_the_short_sheet_gets_the_short_sheet()
    {
        Jar(_paths.VersionJarFile("1.7.10"), (Old, Png(32, 9)));
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        Assert.Equal(_oldSkin, Entry(Dress(Uuid, id: "1.7.10")!, Old));
    }

    /// <summary>Loaders read the players from a jar of their own, which every account shares.</summary>
    [Theory]
    [InlineData("fabric", "0.19.5", "instances/i/minecraft/.fabric/remappedJars/minecraft-1.21.1-0.19.5/client-intermediary.jar")]
    [InlineData("forge", "52.1.0", "cache/libraries/net/minecraftforge/forge/1.21.1-52.1.0/forge-1.21.1-52.1.0-client.jar")]
    [InlineData("neoforge", "21.1.200", "cache/libraries/net/minecraft/client/1.21.1-20240808.144430/client-1.21.1-20240808.144430-extra.jar")]
    public void A_loaders_own_jar_is_dressed_and_undressed(string loader, string version, string path)
    {
        Vanilla();
        var built = Jar(Path.Combine(_paths.Root, path), (Wide, Png(64, 9)), ("b.class", [6]));
        OfflineSkin.Save(_paths, Uuid, _skin, _oldSkin);

        Dress(Uuid, loader, version);
        Assert.Equal(_skin, Entry(built, Wide));

        Dress(null, loader, version);
        Assert.Equal(Png(64, 9), Entry(built, Wide));
        Assert.Equal([6], Entry(built, "b.class")!);
    }

    [Fact]
    public void The_old_resource_pack_is_taken_out()
    {
        var game = _paths.InstanceGameDir("i");
        OfflineSkin.RemovePack(game);

        var pack = Jar(Path.Combine(game, "resourcepacks", "asobu-skin.zip"), ("pack.mcmeta", [1]));
        OfflineSkin.RemovePack(game);

        Assert.False(File.Exists(pack));
    }

    [Fact]
    public void Launching_takes_the_old_pack_out_unless_it_is_the_only_skin_an_offline_account_has()
    {
        Vanilla();
        var pack = Jar(Path.Combine(_paths.InstanceGameDir("i"), "resourcepacks", "asobu-skin.zip"), ("pack.mcmeta", [1]));

        Dress(Uuid);
        Assert.True(File.Exists(pack));

        Dress(null);
        Assert.False(File.Exists(pack));
    }
}
