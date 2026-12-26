using System;
using System.Collections.Generic;
using System.Globalization;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Asobu.Core;
using Asobu.Core.Instances;
using Asobu.Core.Minecraft;
using Asobu.Core.Mods;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Asobu.App.ViewModels;

/// <summary>One row in the version list.</summary>
public sealed class VersionRow(VersionSummary summary)
{
    public VersionSummary Summary { get; } = summary;

    public string Id => Summary.Id;

    public string Kind => Summary.Type switch
    {
        "release" => "Release",
        "snapshot" => "Snapshot",
        "old_beta" => "Beta",
        "old_alpha" => "Alpha",
        var other => other,
    };

    public string Released => Summary.ReleaseTime.ToString("MMM yyyy", CultureInfo.InvariantCulture);
}

/// <summary>What installing a version would actually cost, in plain language.</summary>
public sealed record VersionDetail(
    string Id,
    string Kind,
    string Java,
    string AssetIndex,
    string Libraries,
    string ClientSize,
    string LibrarySize,
    string AssetSize,
    string TotalSize);

public partial class VersionPickerViewModel(AsobuLauncher launcher, Action<Instance> onCreated, Action onBack) : ViewModelBase
{
    private readonly List<VersionRow> _all = [];
    private CancellationTokenSource? _detailRequest;
    private bool _loaded;

    /// <summary>Which Minecraft versions each performance mod publishes for. Fetched once.</summary>
    private readonly Dictionary<string, IReadOnlyList<string>> _modVersions = [];

    public ObservableCollection<VersionRow> Versions { get; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string LatestRelease { get; set; } = "";

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool FilterReleases { get; set; } = true;
    [ObservableProperty] public partial bool FilterSnapshots { get; set; }
    [ObservableProperty] public partial bool FilterAll { get; set; }

    [ObservableProperty] public partial VersionRow? SelectedVersion { get; set; }
    [ObservableProperty] public partial VersionDetail? Detail { get; set; }
    [ObservableProperty] public partial bool IsLoadingDetail { get; set; }
    [ObservableProperty] public partial string InstanceName { get; set; } = "";

    // ---- Mod loader.

    [ObservableProperty] public partial bool UseVanilla { get; set; } = true;
    [ObservableProperty] public partial bool UseFabric { get; set; }
    [ObservableProperty] public partial bool UseForge { get; set; }
    [ObservableProperty] public partial bool UseNeoForge { get; set; }
    [ObservableProperty] public partial bool UseQuilt { get; set; }

    /// <summary>The build each loader offers for this version, or null when it offers none.</summary>
    [ObservableProperty] public partial string? FabricVersion { get; set; }
    [ObservableProperty] public partial string? ForgeVersion { get; set; }
    [ObservableProperty] public partial string? NeoForgeVersion { get; set; }
    [ObservableProperty] public partial string? QuiltVersion { get; set; }
    [ObservableProperty] public partial bool IsCheckingLoaders { get; set; }

    /// <summary>Which loaders couldn't be asked, or null when every one of them answered.</summary>
    [ObservableProperty] public partial string? LoaderProblem { get; set; }

    public bool HasLoaderProblem => LoaderProblem is { Length: > 0 };

    partial void OnLoaderProblemChanged(string? value) => OnPropertyChanged(nameof(HasLoaderProblem));

    // ---- Optional extras.

    [ObservableProperty] public partial bool IncludePerformanceMod { get; set; }
    [ObservableProperty] public partial string PerformanceModName { get; set; } = "Sodium";
    [ObservableProperty] public partial bool CanUsePerformanceMod { get; set; }

    /// <summary>Set while the ticked mod is being fetched, which happens before the page changes.</summary>
    [ObservableProperty] public partial bool IsFetchingExtras { get; set; }

    /// <summary>
    /// Whether the box currently offers OptiFine rather than one of the two on Modrinth. Kept
    /// rather than worked out again at save time: by then the loader and version may have moved,
    /// and what somebody ticked is what should be recorded.
    /// </summary>
    private bool _performanceIsOptiFine;

    /// <summary>Read once. OptiFine's list is one page and changes a few times a year.</summary>
    private IReadOnlyList<string>? _optiFineVersions;
    [ObservableProperty] public partial string PerformanceModNote { get; set; } = "";

    public bool HasNoSelection => SelectedVersion is null;
    /// <summary>A loader already picked has answered, so the rest needn't be waited for.</summary>
    public bool CanCreate => Detail is not null && InstanceName.Trim().Length > 0
                             && (!IsCheckingLoaders || HasLoader) && !IsFetchingExtras;

    public bool FabricAvailable => FabricVersion is { Length: > 0 };
    public bool ForgeAvailable => ForgeVersion is { Length: > 0 };
    public bool NeoForgeAvailable => NeoForgeVersion is { Length: > 0 };
    public bool QuiltAvailable => QuiltVersion is { Length: > 0 };

    /// <summary>
    /// Whether any loader is chosen. The extras only exist on top of a loader, so with none
    /// picked there is nothing to offer and the whole block goes away rather than sitting there
    /// greyed out explaining itself.
    /// </summary>
    public bool HasLoader => Loader != Loaders.Vanilla;

    public string LoaderSummary => Loader switch
    {
        Loaders.Fabric => $"Fabric {FabricVersion}",
        Loaders.Forge => $"Forge {ForgeVersion}",
        Loaders.NeoForge => $"NeoForge {NeoForgeVersion}",
        Loaders.Quilt => $"Quilt {QuiltVersion}",
        _ => "Vanilla · no mod loader",
    };

    partial void OnDetailChanged(VersionDetail? value) => OnPropertyChanged(nameof(CanCreate));
    partial void OnInstanceNameChanged(string value) => OnPropertyChanged(nameof(CanCreate));
    partial void OnIsCheckingLoadersChanged(bool value) => OnPropertyChanged(nameof(CanCreate));
    partial void OnIsFetchingExtrasChanged(bool value) => OnPropertyChanged(nameof(CanCreate));

    partial void OnFabricVersionChanged(string? value) => OnLoaderAvailabilityChanged(nameof(FabricAvailable));
    partial void OnForgeVersionChanged(string? value) => OnLoaderAvailabilityChanged(nameof(ForgeAvailable));
    partial void OnNeoForgeVersionChanged(string? value) => OnLoaderAvailabilityChanged(nameof(NeoForgeAvailable));
    partial void OnQuiltVersionChanged(string? value) => OnLoaderAvailabilityChanged(nameof(QuiltAvailable));

    private void OnLoaderAvailabilityChanged(string property)
    {
        OnPropertyChanged(property);
        OnPropertyChanged(nameof(LoaderSummary));

        // A loader might not exist for the version just clicked; don't leave its chip selected.
        // Cleared here rather than left to the radio group: these flags are independent in the
        // view model, and relying on the view to write false back would leave Loader wrong for
        // however long the group takes to notice.
        if ((UseFabric && !FabricAvailable) || (UseForge && !ForgeAvailable)
            || (UseNeoForge && !NeoForgeAvailable) || (UseQuilt && !QuiltAvailable))
        {
            UseFabric = false;
            UseForge = false;
            UseNeoForge = false;
            UseQuilt = false;
            UseVanilla = true;
        }
    }

    partial void OnUseVanillaChanged(bool value) => OnLoaderChanged();
    partial void OnUseFabricChanged(bool value) => OnLoaderChanged();
    partial void OnUseForgeChanged(bool value) => OnLoaderChanged();
    partial void OnUseNeoForgeChanged(bool value) => OnLoaderChanged();
    partial void OnUseQuiltChanged(bool value) => OnLoaderChanged();

    private void OnLoaderChanged()
    {
        OnPropertyChanged(nameof(LoaderSummary));
        OnPropertyChanged(nameof(HasLoader));
        OnPropertyChanged(nameof(CanCreate));

        _ = RefreshPerformanceModAsync();
    }

    private string Loader =>
        UseFabric && FabricAvailable ? Loaders.Fabric
        : UseForge && ForgeAvailable ? Loaders.Forge
        : UseNeoForge && NeoForgeAvailable ? Loaders.NeoForge
        : UseQuilt && QuiltAvailable ? Loaders.Quilt
        : Loaders.Vanilla;

    private string? LoaderVersion => Loader switch
    {
        Loaders.Fabric => FabricVersion,
        Loaders.Forge => ForgeVersion,
        Loaders.NeoForge => NeoForgeVersion,
        Loaders.Quilt => QuiltVersion,
        _ => null,
    };

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (SelectedVersion is not { } row || InstanceName.Trim() is not { Length: > 0 } name) return;

        var loader = Loader;
        var wanted = IncludePerformanceMod && CanUsePerformanceMod
            ? _performanceIsOptiFine ? OptiFine.Marker : Modrinth.PerformanceModFor(loader)
            : null;

        var instance = launcher.Instances.Create(name, row.Id, loader, LoaderVersion, wanted);

        // Fetched here rather than left for the first launch. Everything else an instance needs is
        // large and belongs with the launch that needs it, but a performance mod is one jar and it
        // was asked for by ticking a box a moment ago — finding an empty mods folder afterwards
        // reads as the tick having done nothing.
        if (wanted is { Length: > 0 })
        {
            IsFetchingExtras = true;

            try
            {
                await launcher.InstallPerformanceModAsync(instance);
            }
            catch (Exception e)
            {
                // The instance exists and is perfectly good without it, and the launch will try
                // again. Worth saying, not worth refusing to make the instance over.
                Error = $"{PerformanceModName} could not be fetched: {e.Message}. It will be tried again on launch.";
            }
            finally
            {
                IsFetchingExtras = false;
            }
        }

        onCreated(instance);
    }

    /// <summary>
    /// A performance mod only makes sense on a loader, and only where the mod actually publishes
    /// a build. Both are checked rather than guessed at from a minimum version number, so this
    /// stays right as the mod adds support for new Minecraft releases.
    /// </summary>
    private async Task RefreshPerformanceModAsync()
    {
        var loader = Loader;

        if (loader == Loaders.Vanilla)
        {
            CanUsePerformanceMod = false;
            IncludePerformanceMod = false;
            return;
        }

        var project = Modrinth.PerformanceModFor(loader);
        PerformanceModName = project == Modrinth.Embeddium ? "Embeddium" : "Sodium";

        if (!_modVersions.TryGetValue(project, out var supported))
            _modVersions[project] = supported = await launcher.Modrinth.GetGameVersionsAsync(project);

        var version = SelectedVersion?.Id;
        CanUsePerformanceMod = version is not null && supported.Contains(version, StringComparer.OrdinalIgnoreCase);

        // Nothing from Embeddium on Forge is where OptiFine earns its place: the older Forge
        // versions it does not cover are exactly the ones OptiFine has had builds for since long
        // before either existed. Asked in that order and never the other way round — OptiFine is
        // closed-source and comes off a website rather than a repository, so it is what to reach
        // for when the open one has nothing, not instead of it.
        _performanceIsOptiFine = false;

        if (!CanUsePerformanceMod && version is not null && loader == Loaders.Forge)
        {
            _optiFineVersions ??= await launcher.OptiFine.GetGameVersionsAsync();

            if (_optiFineVersions.Contains(version, StringComparer.OrdinalIgnoreCase))
            {
                _performanceIsOptiFine = true;
                CanUsePerformanceMod = true;
                PerformanceModName = "OptiFine";
            }
        }

        PerformanceModNote = CanUsePerformanceMod
            ? _performanceIsOptiFine
                ? "Renders far faster. Embeddium has no build this far back, so this is OptiFine, "
                  + "from optifine.net. Installed on first launch."
                : "Renders far faster. Installed on first launch."
            : $"{PerformanceModName} has no build for {version}.";

        // Suggested rather than merely offered: on a modded instance this is what almost everyone
        // wants, and it costs one click to decline.
        IncludePerformanceMod = CanUsePerformanceMod;
    }

    [RelayCommand]
    private void Back() => onBack();

    public async Task EnsureLoadedAsync()
    {
        if (_loaded) return;
        _loaded = true;

        IsLoading = true;
        Error = null;
        try
        {
            var manifest = await launcher.Meta.GetManifestAsync();
            LatestRelease = manifest.Latest.Release;
            _all.AddRange(manifest.Versions.Select(v => new VersionRow(v)));
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Error = $"Could not reach Mojang: {ex.Message}";
            _loaded = false;
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnFilterReleasesChanged(bool value) => ApplyFilter();
    partial void OnFilterSnapshotsChanged(bool value) => ApplyFilter();
    partial void OnFilterAllChanged(bool value) => ApplyFilter();

    private void ApplyFilter()
    {
        if (_all.Count == 0) return;

        var matches = _all.Where(row => FilterAll
            || (FilterSnapshots && row.Summary.Type == "snapshot")
            || (FilterReleases && row.Summary.IsRelease));

        var search = SearchText.Trim();
        if (search.Length > 0)
            matches = matches.Where(row => row.Id.Contains(search, StringComparison.OrdinalIgnoreCase));

        Versions.Clear();
        foreach (var row in matches) Versions.Add(row);
    }

    partial void OnSelectedVersionChanged(VersionRow? value)
    {
        OnPropertyChanged(nameof(HasNoSelection));
        if (value is not null) InstanceName = value.Id;

        FabricVersion = ForgeVersion = NeoForgeVersion = QuiltVersion = null;

        _ = LoadDetailAsync(value);
        _ = LoadLoadersAsync(value);
    }

    /// <summary>
    /// Which lookup is the current one. Counted rather than told apart by version: clicking away
    /// and back asks about the same version twice, and the first may still be waiting on a site
    /// that has stalled.
    /// </summary>
    private int _loaderRun;

    /// <summary>
    /// Asks all four loaders at once what they have for this version. Each is allowed to answer
    /// "nothing" — Fabric starts at 1.14, NeoForge at 1.20.2 — and a stale answer for a version
    /// the user has already clicked away from is dropped.
    /// </summary>
    private async Task LoadLoadersAsync(VersionRow? row)
    {
        var run = ++_loaderRun;
        LoaderProblem = null;
        if (row is null) return;

        IsCheckingLoaders = true;
        var lost = new List<string>();

        try
        {
            // Each shown as it arrives, so one slow site doesn't hold back the other three.
            await Task.WhenAll(
                Show("Fabric", launcher.Fabric.GetLatestLoaderAsync(row.Id), build => FabricVersion = build),
                Show("Forge", launcher.Loaders.GetForgeVersionAsync(row.Id), build => ForgeVersion = build),
                Show("NeoForge", launcher.Loaders.GetNeoForgeVersionAsync(row.Id), build => NeoForgeVersion = build),
                Show("Quilt", launcher.Quilt.GetLatestLoaderAsync(row.Id), build => QuiltVersion = build));

            if (run == _loaderRun && lost.Count > 0)
                LoaderProblem = $"Couldn't reach {string.Join(", ", lost.Order())}. Your connection may be blocking "
                                + (lost.Count == 1 ? "its site" : "their sites") + "; a VPN can help.";
        }
        finally
        {
            if (run == _loaderRun) IsCheckingLoaders = false;
        }

        async Task Show(string name, Task<string?> asking, Action<string> show)
        {
            var build = await asking;
            if (run != _loaderRun) return;

            // Nothing is never written over something. Trying again can fail where the first go
            // worked, and that would take away a loader already picked.
            if (build is not null) show(build);
            else if (launcher.UnreachableLoaders.Contains(name)) lost.Add(name);
        }
    }

    /// <summary>Asks again, keeping whatever has already answered and been picked.</summary>
    [RelayCommand]
    private Task RetryLoadersAsync() => LoadLoadersAsync(SelectedVersion);

    private async Task LoadDetailAsync(VersionRow? row)
    {
        // A fast click through the list must not let a stale response overwrite a newer one.
        _detailRequest?.Cancel();
        Detail = null;
        if (row is null) return;

        var request = new CancellationTokenSource();
        _detailRequest = request;
        IsLoadingDetail = true;
        try
        {
            var version = await launcher.Meta.GetResolvedVersionAsync(row.Id, request.Token);
            if (!request.IsCancellationRequested) Detail = Describe(row, version);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) Error = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_detailRequest, request)) IsLoadingDetail = false;
        }
    }

    private static VersionDetail Describe(VersionRow row, VersionJson version)
    {
        var platform = RuleContext.Current;
        var libraries = version.Libraries.Where(l => RuleEvaluator.Allows(l, platform)).ToList();

        var librarySize = libraries.Sum(l => l.Downloads?.Artifact?.Size ?? 0);
        var clientSize = version.ClientJar?.Size ?? 0;
        var assetSize = version.AssetIndex?.TotalSize ?? 0;

        return new VersionDetail(
            Id: version.Id,
            Kind: row.Kind,
            // Versions older than 1.17 carry no javaVersion block; they all want Java 8.
            Java: $"Java {version.JavaVersion?.MajorVersion ?? 8}",
            AssetIndex: version.AssetIndex?.Id ?? version.Assets ?? "unknown",
            Libraries: $"{libraries.Count} of {version.Libraries.Count} needed on this PC",
            ClientSize: Format.Bytes(clientSize),
            LibrarySize: Format.Bytes(librarySize),
            AssetSize: Format.Bytes(assetSize),
            TotalSize: Format.Bytes(clientSize + librarySize + assetSize));
    }
}
