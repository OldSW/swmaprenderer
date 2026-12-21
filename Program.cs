using Microsoft.Extensions.Configuration;
using SwMapRenderer;
using SwMapRenderer.Assets;
using SwMapRenderer.Map;
using SwMapRenderer.Rendering;
using SwMapRenderer.Tiling;

if (CommandLine.WantsHelp(args))
{
    Console.WriteLine(CommandLine.HelpText);
    return 0;
}

try
{
    var options = LoadOptions(args);
    options.Validate();

    if (options.Serve)
    {
        await RenderServer.RunAsync(options.Listen, () => RenderForServer(options));
        return 0;
    }

    return RunOnce(options);
}
catch (Exception e) when (IsRunFailure(e))
{
    return Report(e);
}

/// <summary>
/// One full run of <paramref name="options"/>: open the client files, build the scene, and write
/// the image or the pyramid. Everything is opened afresh, so a serving process that is triggered
/// again picks up edits to the shard files this configuration names.
/// </summary>
static int RunOnce(RenderOptions options)
{
    using var files = UoFiles.Open(options, Warn);

    if (options.Verbose)
    {
        Console.WriteLine($"Data folder : {Path.GetFullPath(options.DataPath)}");
        Console.WriteLine($"Facet       : map{options.Map} ({files.Dimensions.Width}x{files.Dimensions.Height} tiles)");
        Console.WriteLine($"Tile data   : {files.TileData.Format} format, " +
                          $"{files.TileData.StaticData.Length} static entries");
        Console.WriteLine($"Hues        : {files.Hues.HueCount}");

        if (files.Items is { } items)
        {
            var s = items.Stats;
            string expanded = string.Join(", ", new[]
            {
                s.Multis > 0 ? $"{s.Multis:N0} multis" : null,
                s.Designs > 0 ? $"{s.Designs:N0} house designs" : null,
            }.Where(part => part != null));

            Console.WriteLine($"Items       : {s.Items:N0} from {Path.GetFullPath(options.Items!)} " +
                              $"-> {s.Tiles:N0} statics" +
                              (expanded.Length > 0 ? $" ({expanded} expanded)" : string.Empty) +
                              (s.OffMap + s.Unresolved > 0 ? $", {s.OffMap + s.Unresolved:N0} skipped" : string.Empty));
        }

        if (files.Mobiles is { } mobiles)
        {
            var m = mobiles.Stats;
            Console.WriteLine($"Mobiles     : {m.Mobiles:N0} from {Path.GetFullPath(options.Mobiles!)} " +
                              $"-> {m.Drawn:N0} drawn as {m.Sprites:N0} frames" +
                              (m.Dressed > 0 ? $" ({m.Dressed:N0} dressed)" : string.Empty) +
                              (m.OffMap + m.Unresolved > 0
                                  ? $", {m.OffMap + m.Unresolved:N0} skipped"
                                  : string.Empty));
        }

        Console.WriteLine($"Centre      : {options.X},{options.Y}  zoom {options.Zoom:0.##}");
    }

    var scene = new MapScene(files, options);

    return options.IsTiling
        ? RunTiling(scene, options)
        : RunSingleImage(scene, options, files);
}

/// <summary>
/// A render triggered through <c>--serve</c>. A failure is reported and the server keeps going,
/// so a bad file can be fixed and the render triggered again without restarting the process.
/// </summary>
static void RenderForServer(RenderOptions options)
{
    try
    {
        RunOnce(options);
    }
    catch (Exception e) when (IsRunFailure(e))
    {
        Report(e);
    }
}

/// <summary>The errors a run is expected to hit, as opposed to a bug. They print a message, not a stack.</summary>
static bool IsRunFailure(Exception e) =>
    e is OptionsException or FileNotFoundException or InvalidDataException or DirectoryNotFoundException
        or IOException or UnauthorizedAccessException or NotSupportedException;

/// <summary>Prints a failed run and returns the exit code it maps to.</summary>
static int Report(Exception e)
{
    switch (e)
    {
        case OptionsException:
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine("Run with --help to see the available options.");
            return 2;
        case FileNotFoundException:
            Console.Error.WriteLine($"error: {e.Message}");
            return 3;
        default:
            Console.Error.WriteLine($"error: {e.Message}");
            return 4;
    }
}

static int RunSingleImage(MapScene scene, RenderOptions options, UoFiles files)
{
    if (!files.Map.IsValidX(options.X) || !files.Map.IsValidY(options.Y))
    {
        Warn($"Centre tile {options.X},{options.Y} lies outside map{options.Map} " +
             $"({files.Dimensions.Width}x{files.Dimensions.Height}); the view will be mostly empty.");
    }

    var renderer = new SceneRenderer(scene);
    var stats = renderer.Render(renderer.CentredProjection);

    Save(renderer.Output, options);

    if (options.Verbose)
    {
        Console.WriteLine($"View range  : {stats.Range.ApproximateCount} tiles " +
                          $"(A {stats.Range.AMin}..{stats.Range.AMax}, B {stats.Range.BMin}..{stats.Range.BMax})");
        Console.WriteLine($"Drawn       : {stats.LandDrawn} land, {stats.StaticsDrawn} statics" +
                          (stats.MobilesDrawn > 0 ? $", {stats.MobilesDrawn} mobiles" : string.Empty));
        Console.WriteLine($"Render time : {stats.Elapsed.TotalMilliseconds:0} ms");
    }

    var format = options.ResolvedFormat;
    WarnIfAlphaWillBeLost(options, format);

    // An explicit --format wins over the extension, which is what you want when writing to a
    // pipe-ish name, and confusing when it silently disagrees with the name on disk.
    var byExtension = ImageOutput.FromPath(options.Output);
    if (byExtension != null && byExtension.Extension != format.Extension)
    {
        Warn($"writing {format.Name} into '{Path.GetFileName(options.Output)}', whose extension " +
             $"says {byExtension.Name}. --format wins; rename the output to match.");
    }

    Console.WriteLine($"Wrote {options.Width}x{options.Height} {format.Name} " +
                      $"to {Path.GetFullPath(options.Output)}");
    return 0;
}

/// <summary>
/// A transparent background asked of a format that cannot carry one is a silent surprise
/// otherwise: the image comes back opaque and the caller only finds out by looking.
/// </summary>
static void WarnIfAlphaWillBeLost(RenderOptions options, ImageFormat format)
{
    if (format.SupportsAlpha || options.BackgroundColor.W >= 1f)
        return;

    Console.Error.WriteLine($"warning: {format.Name} has no transparency, so the background was " +
                            $"flattened to opaque. Pass --background to choose the colour.");
}

static int RunTiling(MapScene scene, RenderOptions options)
{
    var files = scene.Files;
    var grid = new SliceGrid(
        files.Dimensions, options.SliceTiles, options.Zoom,
        files.Art.MaxStaticWidth, files.Art.MaxStaticHeight, options.NorthUp);

    string directory = Path.GetFullPath(options.Tiles!);

    // A north-up pyramid sits in its own folder beside the isometric one, which may already be
    // there and must not be skipped or mixed with it. The page itself stays in the map folder.
    string tileDirectory = options.NorthUp ? Path.Combine(directory, LeafletViewer.NorthUpFolder) : directory;
    // A north-up run also writes the isometric pyramid, from the same renders. Its grid is the
    // isometric one over the same facet.
    var isoGrid = options.NorthUp
        ? new SliceGrid(files.Dimensions, options.SliceTiles, options.Zoom,
            files.Art.MaxStaticWidth, files.Art.MaxStaticHeight)
        : null;
    var generator = new PyramidGenerator(scene, grid, tileDirectory, isoGrid, options.NorthUp ? directory : null);
    var plan = generator.Plan();

    var format = options.ResolvedFormat;

    // Read before anything is rendered. A marker file that cannot be parsed should fail the run
    // in its first second rather than after an hour of slices, and --dry-run should catch it.
    var poiSources = options.ResolvePoiSources().Select((source, i) => source with { Order = i }).ToList();
    var embedded = poiSources
        .Where(source => source.Kind == PoiSourceKind.File)
        .Select(source => (Source: source, Pois: PointsOfInterest.Load(source.Location, options.Map, files.Dimensions, source)))
        .ToList();
    var fetched = poiSources.Where(source => source.Kind == PoiSourceKind.Url).ToList();
    var pois = embedded.Count > 0 ? PointsOfInterest.Combine([.. embedded.Select(e => e.Pois)]) : null;

    Console.WriteLine($"Facet       : map{options.Map} ({grid.Map.Width}x{grid.Map.Height} tiles)");
    Console.WriteLine($"Format      : {format.Name}" +
                      (format.IsLossy ? $" at quality {options.Quality}" : " (lossless)"));
    Console.WriteLine($"Canvas      : {grid.CanvasWidth}x{grid.CanvasHeight} px at {options.Zoom:0.##}x " +
                      $"({grid.SliceSize}px slices of {grid.TilesPerSlice}x{grid.TilesPerSlice} tiles)");
    if (grid.NorthUp)
        Console.WriteLine("Projection  : north-up (resampled from the isometric view, sprites tilted)");
    Console.WriteLine($"Region      : tiles {plan.Region.X0},{plan.Region.Y0} .. {plan.Region.X1},{plan.Region.Y1}" +
                      (options.ParsedRegions.Count > 1 ? $" ({options.ParsedRegions.Count} rectangles)" : ""));
    Console.WriteLine($"Levels      : {plan.MinZoom}..{plan.MaxZoom} of 0..{grid.MaxZoom} " +
                      $"(level {plan.MaxZoom} is {grid.TilePixelsAtLevel(plan.MaxZoom):0.##}px per tile)");
    Console.WriteLine($"Slices      : {plan.NativeSliceCount:N0} to render, {plan.TotalSliceCount:N0} in total");

    foreach (var (source, loaded) in embedded)
    {
        Console.WriteLine($"Markers     : {loaded.Stats.Kept:N0} from {Path.GetFullPath(source.Location)}{DescribeSkips(loaded.Stats)}");

        if (loaded.Stats is { Kept: 0, Records: > 0 })
        {
            Warn($"none of the {loaded.Stats.Records:N0} records in '{source.Location}' became a marker on " +
                 $"map{options.Map}. A record needs a name and a position, and one naming a facet has " +
                 $"to name this one.");
        }
    }

    foreach (var source in fetched)
    {
        Console.WriteLine($"Markers     : fetched by the page from {source.Location}" +
                          (source.RefreshSeconds > 0 ? $", every {source.RefreshSeconds}s" : ""));
    }

    // Order of magnitude, from measured constants. Cost follows the slice's pixel area rather
    // than the slice count: --max-zoom changes how many slices there are, while --zoom changes
    // how big each one is, and both need to move the number.
    int threads = options.Threads > 0 ? options.Threads : Environment.ProcessorCount;
    Console.WriteLine($"Rough cost  : ~{Format(plan.Estimate(threads) * format.TimeFactor)} on {threads} threads, " +
                      $"~{FormatSize(plan.TotalSliceCount * plan.MegabytesPerSlice * format.SizeFactor)} on disk");

    if (plan.MaxZoomWasCapped)
    {
        Warn($"--max-zoom {options.MaxZoom} is deeper than this grid goes; using {plan.MaxZoom}. " +
             $"The number of levels follows --slice-tiles, not --zoom. To render finer than " +
             $"{grid.TilePixelsAtLevel(plan.MaxZoom):0.##}px per tile, raise --zoom.");
    }

    WarnIfAlphaWillBeLost(options, format);

    if (generator.DetectForeignFormat(plan) is { } foreign)
    {
        Warn($"{tileDirectory} already holds {foreign.Name} slices. A resume only looks for " +
             $"{format.Name}, so this run would render everything again and leave both formats " +
             $"side by side. Delete the directory, or pass --format {foreign.Name}.");
    }

    if (options.DryRun)
    {
        Console.WriteLine();
        Console.WriteLine("Dry run; nothing written. Narrow it with --region, or cap --max-zoom.");
        return 0;
    }

    Directory.CreateDirectory(tileDirectory);

    // --verbose already narrates progress line by line, and a bar redrawn between those lines
    // would be overwritten by them. Without a terminal the bar logs a line per 10% instead.
    var bar = options.Verbose ? null : new ProgressBar();
    PyramidResult result;
    try
    {
        result = generator.Generate(options.Verbose ? Console.WriteLine : null, bar);
    }
    finally
    {
        bar?.Finish();
    }

    string page = LeafletViewer.Write(grid, plan, options.Map, directory, options.ResolvedFormat,
        pois, fetched, options.Template, options.ParsedStart, options.BaseUrl, options.SubmitUrl,
        options.ResolvePreselected(), options.NorthUp ? LeafletViewer.NorthUpFolder : null, isoGrid,
        options.ParsedRegions);

    Console.WriteLine();
    Console.WriteLine($"Rendered {result.Rendered:N0} slices, downsampled {result.Downsampled:N0}, " +
                      $"skipped {result.SkippedEmpty:N0} empty and {result.SkippedExisting:N0} already present " +
                      $"in {Format(result.Elapsed)}.");
    // A file:// URI rather than the bare path: terminals turn it into something clickable, and
    // it survives the spaces and non-ASCII that a path picks up from --tiles.
    Console.WriteLine($"Open {new Uri(page).AbsoluteUri}");
    return 0;
}

/// <summary>What the marker file offered that did not end up on the page, and why.</summary>
static string DescribeSkips(PoiStats stats)
{
    var reasons = new[]
    {
        stats.OtherMap > 0 ? $"{stats.OtherMap:N0} on other facets" : null,
        stats.Unnamed > 0 ? $"{stats.Unnamed:N0} unnamed" : null,
        stats.NoPosition > 0 ? $"{stats.NoPosition:N0} with no position" : null,
        stats.OffMap > 0 ? $"{stats.OffMap:N0} off the map" : null,
    }.Where(reason => reason != null);

    return reasons.Any() ? $" ({string.Join(", ", reasons)} skipped)" : string.Empty;
}

static string FormatSize(double megabytes) =>
    megabytes >= 1024 ? $"{megabytes / 1024:N1} GB" : $"{megabytes:N0} MB";

static string Format(TimeSpan span) =>
    span.TotalHours >= 1 ? $"{span.TotalHours:0.#}h" :
    span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0.#}m" :
    $"{span.TotalSeconds:0.#}s";

static RenderOptions LoadOptions(string[] args)
{
    var normalized = CommandLine.Normalize(args);

    // The config file's own path can come from the command line or the environment, so those
    // are read first, on their own, to find out which file to put between appsettings.json and
    // them. Like --data, a relative path is resolved against the working directory.
    string? configFile = new ConfigurationBuilder()
        .AddEnvironmentVariables("SWMAP_")
        .AddCommandLine(normalized, CommandLine.SwitchMappings)
        .Build()[CommandLine.ConfigKey];

    var builder = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true);

    if (!string.IsNullOrEmpty(configFile))
    {
        string path = Path.GetFullPath(configFile);
        if (!File.Exists(path))
            throw new OptionsException([$"Config file '{path}' does not exist."]);

        // The file is keyed by the long switch names, lowercase and without the dashes' leading
        // pair ("max-zoom", "pois-config"), so it reads like the command line it replaces. It is
        // read on its own and re-keyed onto the Render section the binder expects.
        var file = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
        var entries = new List<KeyValuePair<string, string?>>();
        var unknown = new List<string>();

        foreach (var (key, value) in file.AsEnumerable().Where(kv => kv.Value != null))
        {
            string name = "--" + key.ToLowerInvariant();
            if (name == "--config" || !CommandLine.SwitchMappings.TryGetValue(name, out string? target))
                unknown.Add($"Unknown option '{key}' in {path}. Keys are the long switch names without the leading dashes, e.g. \"max-zoom\".");
            else
                entries.Add(new(target, value));
        }

        if (unknown.Count > 0)
            throw new OptionsException(unknown);

        builder.AddInMemoryCollection(entries);
    }

    var configuration = builder
        .AddEnvironmentVariables("SWMAP_")
        .AddCommandLine(normalized, CommandLine.SwitchMappings)
        .Build();

    try
    {
        return configuration.GetSection("Render").Get<RenderOptions>() ?? new RenderOptions();
    }
    catch (InvalidOperationException e)
    {
        // The binder reports an unparseable value by throwing, and its message names the
        // configuration path rather than the switch the user actually typed. Numbers are
        // parsed invariantly, so "0,5" is the common way to land here.
        throw new OptionsException([CommandLine.DescribeBindingFailure(e, configuration)]);
    }
}

static void Save(IRasterizer rasterizer, RenderOptions options)
{
    var directory = Path.GetDirectoryName(Path.GetFullPath(options.Output));
    if (!string.IsNullOrEmpty(directory))
        Directory.CreateDirectory(directory);

    var pixels = new byte[rasterizer.Width * rasterizer.Height * 4];
    rasterizer.CopyTo(pixels);

    ImageOutput.Save(pixels, rasterizer.Width, rasterizer.Height, options.Output,
        options.ResolvedFormat, options.Quality, options.BackgroundColor);
}

static void Warn(string message) => Console.Error.WriteLine($"warning: {message}");
