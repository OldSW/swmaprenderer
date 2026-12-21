using System.Globalization;
using System.Numerics;
using SwMapRenderer.Assets;

namespace SwMapRenderer;

/// <summary>
/// Everything the renderer needs to produce one image. Bound from appsettings.json's "Render"
/// section and overridable per run on the command line.
/// </summary>
public sealed class RenderOptions
{
    /// <summary>Folder holding the client's .mul files.</summary>
    public string DataPath { get; set; } = "vanilla_client";

    /// <summary>Facet index; selects map{N}.mul / staidx{N}.mul / statics{N}.mul.</summary>
    public int Map { get; set; }

    /// <summary>Tile the camera is centred on.</summary>
    public int X { get; set; } = 1420;
    public int Y { get; set; } = 1690;

    /// <summary>Output image size in pixels.</summary>
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 768;

    /// <summary>Larger zooms in. Clamped to the same 0.2-4.0 range CentrED allows.</summary>
    public float Zoom { get; set; } = 1.0f;

    public string Output { get; set; } = "map.png";

    /// <summary>
    /// Image format: png, jpg, webp or webp-lossless.
    ///
    /// Left unset a single image follows its output extension, and a pyramid uses PNG. Setting
    /// it explicitly overrides both.
    /// </summary>
    public string? Format { get; set; }

    /// <summary>Encoder quality for the lossy formats, 1-100. Ignored by the others.</summary>
    public int Quality { get; set; } = 85;

    /// <summary>
    /// Canvas colour before anything is drawn: "transparent", "black", or #RGB / #RRGGBB /
    /// #RRGGBBAA.
    ///
    /// Left unset it follows the mode. A single image clears to black, matching the reference's
    /// Clear(Color.Black). Pyramid slices clear to transparent instead, so that a slice off the
    /// edge of the facet is indistinguishable from one that was never written, and so that
    /// averaging a slice into the level above does not drag black into its neighbours.
    /// </summary>
    public string? Background { get; set; }

    /// <summary>Colour used when <see cref="Background"/> is unset.</summary>
    public string DefaultBackground => IsTiling ? "transparent" : "black";

    public bool ShowLand { get; set; } = true;
    public bool ShowStatics { get; set; } = true;

    /// <summary>Draw the "nodraw" placeholder tiles that are normally suppressed.</summary>
    public bool ShowNoDraw { get; set; }

    /// <summary>Flatten every tile to z=0, as CentrED's flat view does.</summary>
    public bool FlatView { get; set; }

    /// <summary>
    /// Cut the pyramid from a north-up canvas instead of the client's isometric one. Sprites are
    /// resampled with the tiles, so they stand at 45 degrees. Only meaningful with --tiles.
    /// </summary>
    public bool NorthUp { get; set; }

    /// <summary>Use terrain textures even where unstretched land art would do.</summary>
    public bool PreferTexmaps { get; set; }

    /// <summary>Z range to include; tiles outside are skipped.</summary>
    public int MinZ { get; set; } = -128;
    public int MaxZ { get; set; } = 127;

    /// <summary>Override facet dimensions in tiles. 0 means detect from the file size.</summary>
    public int MapWidth { get; set; }
    public int MapHeight { get; set; }

    public TileDataFormat TileDataFormat { get; set; } = TileDataFormat.Auto;

    /// <summary>
    /// JSON export of a shard's items, drawn on top of the statics in the client files.
    ///
    /// An array of objects with an itemId, a hue, a multi flag and a position of x, y and z;
    /// anything else in them is ignored. The file names no facet, so it is placed on whichever
    /// map is being rendered.
    /// </summary>
    public string? Items { get; set; }

    /// <summary>
    /// JSON export of a shard's mobiles, drawn over the statics from the animation files.
    ///
    /// An array of objects with a body, a hue, a direction and a position of x, y and z, plus
    /// an equipment list for the ones that wear anything. As with <see cref="Items"/> the file
    /// names no facet.
    /// </summary>
    public string? Mobiles { get; set; }

    /// <summary>
    /// Named places to mark on the browsable pyramid, as a file path or an <c>http(s)</c> URL.
    ///
    /// A path is read at generation time and embedded in the page, so the result works from a
    /// file:// URL with nothing to serve it. A URL is left to the page, which fetches it on
    /// load -- markers then follow the API without the pyramid being touched.
    ///
    /// Only the viewer uses these; a single image ignores them.
    /// </summary>
    public string? Pois { get; set; }

    /// <summary>
    /// Seconds between the page re-fetching <see cref="Pois"/>, or 0 to fetch once on load.
    ///
    /// Only a URL has anything to refresh: a file is embedded when the pyramid is written, and
    /// the page has no way to see it change. Asking for a refresh of one is an error rather
    /// than a silent no-op, because the likely cause is a forgotten URL.
    /// </summary>
    public int PoisRefresh { get; set; }

    /// <summary>
    /// A JSON file listing several marker sources, each stating whether it is a file to embed
    /// or a URL for the page to fetch -- and, for a URL, how often. When set it replaces
    /// <see cref="Pois"/> and <see cref="PoisRefresh"/> altogether, which describe the one
    /// source this generalises. See <see cref="Tiling.PoiSources"/>.
    /// </summary>
    public string? PoisConfig { get; set; }

    /// <summary>
    /// A page to write as <c>index.html</c> instead of the built-in viewer. It is the built-in
    /// page's own contract: <c>/*__CONFIG__*/null</c> is replaced with the pyramid's settings
    /// and <c>/*__POIS__*/null</c> with the embedded markers, so a template can restyle or
    /// extend the viewer and keep everything else. Resolved against the working directory.
    ///
    /// Only the viewer uses it; a single image ignores it.
    /// </summary>
    public string? Template { get; set; }

    /// <summary>Every marker source this run has, from whichever of the two ways they were given.</summary>
    /// <exception cref="InvalidDataException">The configuration file is unreadable or wrong.</exception>
    public IReadOnlyList<Tiling.PoiSource> ResolvePoiSources()
    {
        if (!string.IsNullOrWhiteSpace(PoisConfig))
            return Tiling.PoiSources.Read(PoisConfig);

        return string.IsNullOrWhiteSpace(Pois) ? [] : [Tiling.PoiSources.Single(Pois, PoisRefresh)];
    }

    /// <summary>The legend's preselection from the configuration file, null when it has none.</summary>
    public IReadOnlyDictionary<string, object>? ResolvePreselected() =>
        string.IsNullOrWhiteSpace(PoisConfig) ? null : Tiling.PoiSources.ReadPreselected(PoisConfig);

    /// <summary>Log per-stage timings and tile counts.</summary>
    public bool Verbose { get; set; }

    // ---- Server ----

    /// <summary>
    /// Stay running instead of exiting after one render: a render at start, then another for each
    /// POST to <c>/render</c>. Each one is a full run of this configuration, so files that the
    /// configuration names (--items, --mobiles, --pois) are read afresh every time. See
    /// <see cref="RenderServer"/>.
    /// </summary>
    public bool Serve { get; set; }

    /// <summary>
    /// The URL prefix <see cref="Serve"/> listens on. Must end with a slash. The default only
    /// accepts connections from this machine; a container needs <c>http://0.0.0.0:8080/</c>.
    /// </summary>
    public string Listen { get; set; } = "http://localhost:8080/";

    // ---- Tile pyramid ----

    /// <summary>
    /// Output directory for a browsable tile pyramid. Setting it switches from writing a single
    /// image to slicing the facet.
    /// </summary>
    public string? Tiles { get; set; }

    /// <summary>
    /// Tiles along the edge of one slice. A 16x16-tile region bounds a 704x704 pixel square at
    /// full zoom, which is the slice size.
    /// </summary>
    public int SliceTiles { get; set; } = 16;

    /// <summary>Shallowest pyramid level to write. 0 is the whole facet in a single slice.</summary>
    public int MinZoom { get; set; }

    /// <summary>
    /// Deepest level to write; -1 means the level at which one tile is 44 pixels. Capping this
    /// is the practical way to cover a whole facet: each level down is four times the slices.
    /// </summary>
    public int MaxZoom { get; set; } = -1;

    /// <summary>Tile rectangle to cover, as "x1,y1,x2,y2". Empty means the whole facet.</summary>
    public string? Region { get; set; }

    /// <summary>
    /// Where the viewer opens, as "x,y" or "x,y,zoom": a tile, and optionally the viewer's zoom
    /// level (the figure its readout shows; fractional is fine). Left out, the page fits the
    /// whole facet. A position in the URL hash still wins, or a shared link would stop working.
    ///
    /// Only the viewer uses it; a single image ignores it.
    /// </summary>
    public string? Start { get; set; }

    /// <summary>
    /// The public URL the pyramid is served from, e.g. <c>https://maps.example.com/felucca/</c>.
    /// It only feeds the page's Open Graph tags: Discord needs an absolute URL for the preview
    /// image. Left out, the page still gets a title and description but no image.
    ///
    /// Only the viewer uses it; a single image ignores it.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Where the viewer's "add markers" panel POSTs what a visitor drew, as JSON
    /// (<c>{ mapId, elements: [...] }</c>). Left out, the panel still draws and can copy the JSON
    /// but has no submit button. The browser makes the request, so a cross-origin endpoint has
    /// to allow it with CORS.
    ///
    /// Only the viewer uses it; a single image ignores it.
    /// </summary>
    public string? SubmitUrl { get; set; }

    /// <summary>
    /// Rasterize on the GPU, through Vulkan or OpenCL, instead of on the CPU. Geometry is still built on the
    /// CPU, so the gain is in the pixel work: large canvases and deep, dense views. If no OpenCL
    /// device can be set up the run says so and carries on in software.
    /// </summary>
    public bool Gpu { get; set; }

    /// <summary>
    /// Which API --gpu uses: <c>vulkan</c>, <c>opencl</c>, or <c>auto</c> (Vulkan, then OpenCL).
    /// </summary>
    public string GpuApi { get; set; } = "auto";

    /// <summary>Slices to render at once. 0 uses every core.</summary>
    public int Threads { get; set; }

    /// <summary>
    /// Folder for the scratch files a north-up pyramid holds while it is built: the isometric
    /// slices and averaged children that wait for their siblings. Put it on a fast disk with room
    /// for a few gigabytes. Left unset, they go in a <c>.spill</c> folder inside the output.
    /// </summary>
    public string? Cache { get; set; }

    /// <summary>Re-render slices that already exist instead of resuming past them.</summary>
    public bool Overwrite { get; set; }

    /// <summary>Report what would be written and stop.</summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Decoded sprite budget, in MB, per art and texmap file. A single image needs only what is
    /// in view, but a whole-facet tile run walks the entire art file, and decoded RGBA is
    /// several times the size of the packed original.
    /// </summary>
    public int SpriteCacheMegabytes { get; set; } = 512;

    /// <summary>
    /// Map blocks kept decoded, per terrain and statics layer. A block is 8x8 tiles, so the
    /// default is a working set of roughly 130k tiles -- far more than any one slice touches,
    /// and small enough that a whole-facet run does not accumulate all 458k blocks of a facet.
    /// </summary>
    public int CachedBlocks { get; set; } = 2048;

    /// <summary>
    /// Each rectangle of <see cref="Region"/>, or none when the whole facet is wanted. A malformed
    /// region is reported by <see cref="Validate"/>, so there is nothing here to throw about.
    /// </summary>
    public IReadOnlyList<(int X0, int Y0, int X1, int Y1)> ParsedRegions => ParseRegions(Region) ?? [];

    /// <summary>
    /// The smallest rectangle holding every rectangle of <see cref="Region"/>, or null when the
    /// whole facet is wanted. The planner schedules the slices of this box, and the renderer then
    /// drops whatever lies outside every rectangle.
    /// </summary>
    public (int X0, int Y0, int X1, int Y1)? ParsedRegion
    {
        get
        {
            var all = ParsedRegions;
            if (all.Count == 0)
                return null;

            return (all.Min(r => r.X0), all.Min(r => r.Y0), all.Max(r => r.X1), all.Max(r => r.Y1));
        }
    }

    /// <summary>
    /// Parses one or more rectangles separated by ';', each as "x1,y1,x2,y2". Null when any part is
    /// malformed; an absent region is an empty list.
    /// </summary>
    public static IReadOnlyList<(int X0, int Y0, int X1, int Y1)>? ParseRegions(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        var rects = new List<(int X0, int Y0, int X1, int Y1)>();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ParseRegion(part) is not { } rect)
                return null;

            rects.Add(rect);
        }

        return rects;
    }

    /// <summary>Returns null for an absent region and throws for a malformed one.</summary>
    public static (int X0, int Y0, int X1, int Y1)? ParseRegion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 || !parts.All(p => int.TryParse(p, out _)))
            return null;

        var n = parts.Select(int.Parse).ToArray();
        return (Math.Min(n[0], n[2]), Math.Min(n[1], n[3]), Math.Max(n[0], n[2]), Math.Max(n[1], n[3]));
    }

    public (int X, int Y, double? Zoom)? ParsedStart => ParseStart(Start);

    /// <summary>Returns null for an absent or malformed start.</summary>
    public static (int X, int Y, double? Zoom)? ParseStart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is not (2 or 3) || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y))
            return null;

        if (parts.Length == 2)
            return (x, y, null);

        return double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom) && zoom >= 0
            ? (x, y, zoom)
            : null;
    }

    /// <summary>True when the run should write a pyramid rather than a single image.</summary>
    public bool IsTiling => !string.IsNullOrWhiteSpace(Tiles);

    /// <summary>True when <see cref="Pois"/> is for the page to fetch rather than for us to read.</summary>
    public bool PoisAreRemote =>
        !string.IsNullOrWhiteSpace(Pois) && Tiling.PointsOfInterest.IsUrl(Pois);

    /// <summary>
    /// The format to encode with. An explicit --format wins; otherwise a single image follows
    /// the extension it was asked to write, and a pyramid defaults to PNG.
    /// </summary>
    public ImageFormat ResolvedFormat =>
        ImageOutput.Resolve(Format)
        ?? (IsTiling ? ImageFormat.Png : ImageOutput.FromPath(Output))
        ?? ImageFormat.Png;

    /// <summary>Parsed form of <see cref="Background"/>, premultiplied to match the blend mode.</summary>
    public Vector4 BackgroundColor =>
        ParseColor(Background ?? DefaultBackground) ?? new Vector4(0f, 0f, 0f, 1f);

    /// <summary>Returns null if the value is not a colour this understands.</summary>
    public static Vector4? ParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        switch (value.Trim().ToLowerInvariant())
        {
            case "transparent" or "none": return Vector4.Zero;
            case "black": return new Vector4(0f, 0f, 0f, 1f);
            case "white": return new Vector4(1f, 1f, 1f, 1f);
        }

        var hex = value.Trim();
        if (hex.StartsWith('#'))
            hex = hex[1..];

        // #RGB is expanded by doubling each digit, as in CSS.
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(c => new string(c, 2)));

        if (hex.Length is not (6 or 8) || !hex.All(Uri.IsHexDigit))
            return null;

        int Component(int i) => int.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber);

        float a = hex.Length == 8 ? Component(3) / 255f : 1f;

        // Premultiplied: the blend is dst = src + dst * (1 - src.a), so a cleared canvas has to
        // already carry its colour scaled by its own alpha.
        return new Vector4(Component(0) / 255f * a, Component(1) / 255f * a, Component(2) / 255f * a, a);
    }

    public void Validate()
    {
        var errors = new List<string>();

        if (Format != null && ImageOutput.Resolve(Format) == null)
            errors.Add($"Format '{Format}' is not one of: {ImageOutput.Names}.");

        if (Quality is < 1 or > 100)
            errors.Add($"Quality must be between 1 and 100 (got {Quality}).");

        if (!IsTiling && Format == null && ImageOutput.FromPath(Output) == null)
        {
            errors.Add($"Cannot tell the format from '{Output}'. Use a known extension " +
                       $"(.png, .jpg, .webp) or pass --format.");
        }

        if (Background != null && ParseColor(Background) == null)
            errors.Add($"Background '{Background}' is not a colour. Use transparent, black, white, or #RRGGBB[AA].");

        if (string.IsNullOrWhiteSpace(DataPath))
            errors.Add("DataPath must be set.");
        else if (!Directory.Exists(DataPath))
            errors.Add($"Data folder '{DataPath}' does not exist.");

        if (!string.IsNullOrWhiteSpace(Items) && !File.Exists(Items))
            errors.Add($"Item file '{Items}' does not exist.");

        if (!string.IsNullOrWhiteSpace(Mobiles) && !File.Exists(Mobiles))
            errors.Add($"Mobile file '{Mobiles}' does not exist.");

        if (!string.IsNullOrWhiteSpace(PoisConfig))
        {
            try
            {
                foreach (var source in Tiling.PoiSources.Read(PoisConfig))
                {
                    if (source.Kind == Tiling.PoiSourceKind.File && !File.Exists(source.Location))
                        errors.Add($"Point-of-interest file '{source.Location}' (from '{PoisConfig}') does not exist.");
                }
            }
            catch (InvalidDataException e)
            {
                errors.AddRange(e.Message.Split(Environment.NewLine));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(Pois) && !PoisAreRemote && !File.Exists(Pois))
            {
                errors.Add($"Point-of-interest file '{Pois}' does not exist. Pass a path, or an " +
                           $"http:// or https:// URL for the page to fetch.");
            }

            if (PoisRefresh != 0 && PoisRefresh < Tiling.PoiSources.MinRefreshSeconds)
                errors.Add($"PoisRefresh is a number of seconds, 0 for never or at least {Tiling.PoiSources.MinRefreshSeconds} (got {PoisRefresh}).");
            else if (PoisRefresh != 0 && !PoisAreRemote)
                errors.Add("PoisRefresh needs --pois to be an http:// or https:// URL; a file is embedded " +
                           "when the pyramid is written and the page cannot see it change.");
        }

        if (!string.IsNullOrWhiteSpace(Template))
        {
            if (!File.Exists(Template))
                errors.Add($"Template file '{Template}' does not exist.");
            else if (!File.ReadAllText(Template).Contains(Tiling.LeafletViewer.ConfigPlaceholder))
                errors.Add($"Template '{Template}' has no {Tiling.LeafletViewer.ConfigPlaceholder} " +
                           "placeholder, so the page would know nothing about the pyramid it is for.");
        }

        if (Map is < 0 or > 5)
            errors.Add($"Map must be between 0 and 5 (got {Map}).");

        if (!IsTiling && Width is < 1 or > 32768)
            errors.Add($"Width must be between 1 and 32768 (got {Width}).");

        if (!IsTiling && Height is < 1 or > 32768)
            errors.Add($"Height must be between 1 and 32768 (got {Height}).");

        if (Zoom is < 0.2f or > 4.0f)
            errors.Add($"Zoom must be between 0.2 and 4.0 (got {Zoom}).");

        if (MinZ < -128 || MinZ > 127)
            errors.Add($"MinZ must be between -128 and 127 (got {MinZ}).");

        if (MaxZ < -128 || MaxZ > 127)
            errors.Add($"MaxZ must be between -128 and 127 (got {MaxZ}).");

        if (MinZ > MaxZ)
            errors.Add($"MinZ ({MinZ}) must not exceed MaxZ ({MaxZ}).");

        if (string.IsNullOrWhiteSpace(Output))
            errors.Add("Output must be set.");

        if ((MapWidth == 0) != (MapHeight == 0))
            errors.Add("MapWidth and MapHeight must be set together, or both left at 0 to autodetect.");

        if (MapWidth % 8 != 0 || MapHeight % 8 != 0)
            errors.Add("MapWidth and MapHeight must be multiples of 8 (maps are stored as 8x8 blocks).");

        if (!ShowLand && !ShowStatics && string.IsNullOrWhiteSpace(Mobiles))
            errors.Add("Nothing to draw: both ShowLand and ShowStatics are disabled, and no --mobiles file was given.");

        if (SpriteCacheMegabytes < 16)
            errors.Add($"SpriteCacheMegabytes must be at least 16 (got {SpriteCacheMegabytes}).");

        if (CachedBlocks < 64)
            errors.Add($"CachedBlocks must be at least 64 (got {CachedBlocks}).");

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri) &&
              baseUri.Scheme is "http" or "https"))
            errors.Add($"BaseUrl '{BaseUrl}' is not an absolute http(s) URL.");

        if (!string.IsNullOrWhiteSpace(SubmitUrl) &&
            !(Uri.TryCreate(SubmitUrl, UriKind.RelativeOrAbsolute, out var submitUri) &&
              (!submitUri.IsAbsoluteUri || submitUri.Scheme is "http" or "https")))
            errors.Add($"SubmitUrl '{SubmitUrl}' is not an http(s) URL or a relative path.");

        if (Start != null && ParseStart(Start) == null)
            errors.Add($"Start '{Start}' is not a tile and an optional zoom level, e.g. 1420,1690 or 1420,1690,4.5.");

        if (Region != null && ParseRegions(Region) == null)
            errors.Add($"Region '{Region}' is not four comma-separated tile coordinates, e.g. 1350,1600,1500,1750, or several of them separated by ';'.");

        if (NorthUp && !IsTiling)
            errors.Add("NorthUp (--north-up) only applies to a pyramid, so it needs --tiles.");


        if (SliceTiles is < 1 or > 256)
            errors.Add($"SliceTiles must be between 1 and 256 (got {SliceTiles}).");

        if (MinZoom < 0)
            errors.Add($"MinZoom must not be negative (got {MinZoom}).");

        if (MaxZoom >= 0 && MaxZoom < MinZoom)
            errors.Add($"MaxZoom ({MaxZoom}) must not be below MinZoom ({MinZoom}).");

        if (!Rendering.Gpu.RasterizerFactory.Apis.Contains(GpuApi, StringComparer.OrdinalIgnoreCase))
            errors.Add($"GpuApi '{GpuApi}' is not one of {string.Join(", ", Rendering.Gpu.RasterizerFactory.Apis)}.");

        if (Threads < 0)
            errors.Add($"Threads must not be negative (got {Threads}).");

        if (!string.IsNullOrWhiteSpace(Cache) && File.Exists(Cache))
            errors.Add($"Cache '{Cache}' is a file. It has to be a folder.");

        if (Serve && !(Uri.TryCreate(Listen, UriKind.Absolute, out var listenUri) &&
                       listenUri.Scheme is "http" or "https" && Listen.EndsWith('/')))
            errors.Add($"Listen '{Listen}' is not an http:// or https:// address ending in '/', e.g. http://localhost:8080/.");

        if (errors.Count > 0)
            throw new OptionsException(errors);
    }
}

public sealed class OptionsException(IReadOnlyList<string> errors)
    : Exception("Invalid options:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  - " + e)))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
