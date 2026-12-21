using System.Text.Json;
using System.Text.Json.Serialization;
using SwMapRenderer.Map;

namespace SwMapRenderer.Tiling;

/// <summary>
/// Writes the browsable page for a generated pyramid.
///
/// The page uses a custom CRS whose units are canvas pixels at the deepest level, so that
/// Leaflet's tile grid lines up with the slices exactly as generated and no coordinate fudging
/// is needed anywhere. Because the same projection is available in reverse, the page can also
/// translate the cursor back into the tile coordinates a player would recognise.
///
/// Points of interest ride on top of that as a DOM overlay rather than as pixels in the slices.
/// That is what makes them searchable, and it is why a shard can move a marker without a single
/// tile being re-rendered.
/// </summary>
public static class LeafletViewer
{
    public const string FileName = "index.html";

    /// <summary>The folder, inside the map folder, that a north-up pyramid is written to.</summary>
    public const string NorthUpFolder = "north";

    /// <summary>
    /// <c>index.php</c> in the repository root: answers a link with a position in it with
    /// preview tags and an image of that position, which a static page cannot do.
    /// </summary>
    public const string PreviewScriptName = "index.php";

    /// <summary>
    /// What a template has to contain for the page to know anything about the pyramid. The
    /// markers placeholder is optional: a template that never shows markers can leave it out.
    /// </summary>
    public const string ConfigPlaceholder = "/*__CONFIG__*/null";
    public const string PoisPlaceholder = "/*__POIS__*/null";

    /// <summary>
    /// Replaced with the Open Graph tags that let Discord and friends preview the link. Optional,
    /// like the markers: a template without it simply has no preview.
    /// </summary>
    public const string SocialPlaceholder = "<!--__OG__-->";

    private static readonly JsonSerializerOptions ConfigOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Markers are written on one line each. They are data rather than configuration, there can
    /// be thousands of them, and indenting them buries the page's own code in the middle of the
    /// file.
    /// </summary>
    private static readonly JsonSerializerOptions PoiOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <param name="embedded">Markers read at generation time, to embed in the page. Null when
    /// no source was a file.</param>
    /// <param name="fetched">Sources the page fetches itself, each on its own interval.</param>
    /// <param name="start">Where the page opens when its URL says nothing. Null fits the facet.</param>
    /// <param name="templatePath">A page to use in place of the built-in one, with the same
    /// placeholders. Null for the built-in.</param>
    public static string Write(SliceGrid grid, PyramidPlan plan, int mapIndex, string outputDirectory,
        ImageFormat format, PointsOfInterest? embedded = null, IReadOnlyList<PoiSource>? fetched = null,
        string? templatePath = null, (int X, int Y, double? Zoom)? start = null,
        string? baseUrl = null, string? submitUrl = null,
        IReadOnlyDictionary<string, object>? preselected = null, string? tileFolder = null,
        SliceGrid? otherGrid = null, IReadOnlyList<(int X0, int Y0, int X1, int Y1)>? regions = null)
    {
        // The folder as it appears in a URL, with its trailing slash; null when tiles sit beside the page.
        string? tileUrlFolder = string.IsNullOrEmpty(tileFolder) ? null : tileFolder + "/";

        // Every pyramid the page can show, the one it opens on first. A north-up run also has the
        // isometric pyramid, which is the default, with the north-up one beside it in its folder.
        // The fields at the top of the config describe that default, as they always have.
        var primary = otherGrid ?? grid;
        string? primaryFolder = otherGrid != null ? null : tileUrlFolder;
        var views = new List<object> { ViewFor(primary, primaryFolder) };
        if (otherGrid != null)
            views.Add(ViewFor(grid, tileUrlFolder));

        var config = new
        {
            mapIndex,
            tileFolder = primaryFolder,
            views,
            sliceSize = grid.SliceSize,
            canvasWidth = primary.CanvasWidth,
            canvasHeight = primary.CanvasHeight,
            originX = primary.OriginX,
            originY = primary.OriginY,
            nativeZoom = grid.NativeZoom,
            halfTile = Rendering.IsoProjection.HalfTileWidth * grid.NativeZoom,

            // Whether the origin and canvas are the north-up ones, and the spacing between tile
            // centres in canvas pixels: the page needs both to convert between the two.
            northUp = primary.NorthUp,
            tileStep = primary.TileStep,

            // The level at which one canvas unit is one image pixel. This is a property of the
            // grid, not of how deep the run went, and it is what the CRS scales against -- a
            // pyramid capped with --max-zoom still has its slices laid out on the full grid.
            gridMaxZoom = grid.MaxZoom,

            minZoom = plan.MinZoom,
            maxZoom = plan.MaxZoom,
            tilePixels = grid.TilePixelsAtLevel(plan.MaxZoom),
            mapWidth = grid.Map.Width,
            mapHeight = grid.Map.Height,
            regions = RegionsOf(regions, grid.Map),
            tilesPerSlice = grid.TilesPerSlice,
            start = start is { } s ? new { x = s.X, y = s.Y, zoom = s.Zoom } : null,
            submitUrl = string.IsNullOrWhiteSpace(submitUrl) ? null : submitUrl,
            extension = format.Extension,
            format = format.Name,
            preselected,
            poiSources = (fetched ?? []).Select(s => new
            {
                name = s.Name, order = s.Order, url = s.Location, refreshSeconds = s.RefreshSeconds,
                key = s.Key, category = s.Category, mapId = s.MapId, types = s.Types, fields = s.Fields, subtype = s.Subtype,
            }),
        };

        string template = templatePath is null ? DefaultTemplate() : File.ReadAllText(templatePath);
        string html = template
            .Replace(ConfigPlaceholder, JsonSerializer.Serialize(config, ConfigOptions))
            .Replace(PoisPlaceholder, Markers(embedded))
            .Replace(SocialPlaceholder, SocialTags(grid, plan, baseUrl, format.Extension, start, primaryFolder));

        string path = Path.Combine(outputDirectory, FileName);
        File.WriteAllText(path, html);

        // Beside the page, where it has to be to find the tiles. Always rewritten: it is part
        // of the program, not something to edit in the output.
        File.WriteAllText(Path.Combine(outputDirectory, PreviewScriptName), Embedded(PreviewScriptName));
        return path;
    }

    /// <summary>
    /// The tile rectangle the page is limited to, or null for the whole facet. The page keeps its
    /// view inside the rectangle: outside it nothing was rendered this run, and anything there is
    /// left over from an earlier run that the page would otherwise show as if it were current.
    /// Whole-facet runs keep the canvas as the limit, since that also covers sprites hanging over
    /// the facet's edge.
    /// </summary>
    private static object? RegionsOf(IReadOnlyList<(int X0, int Y0, int X1, int Y1)>? regions, MapDimensions map)
    {
        if (regions is not { Count: > 0 })
            return null;

        if (regions is [var only] && only.X0 <= 0 && only.Y0 <= 0 && only.X1 >= map.Width - 1 && only.Y1 >= map.Height - 1)
            return null;

        return regions.Select(r => new { x0 = r.X0, y0 = r.Y0, x1 = r.X1, y1 = r.Y1 }).ToArray();
    }

    /// <summary>
    /// The geometry the page needs to show one pyramid: its canvas, where its origin sits, and the
    /// folder its tiles are in.
    /// </summary>
    private static object ViewFor(SliceGrid grid, string? tileUrlFolder) => new
    {
        id = grid.NorthUp ? "north" : "isometric",
        label = grid.NorthUp ? "North-up" : "Isometric",
        northUp = grid.NorthUp,
        tileFolder = tileUrlFolder,
        canvasWidth = grid.CanvasWidth,
        canvasHeight = grid.CanvasHeight,
        originX = grid.OriginX,
        originY = grid.OriginY,
        tileStep = grid.TileStep,
    };

    /// <summary>
    /// Crawlers do not run scripts, so the preview has to be in the HTML itself, and Discord
    /// ignores an <c>og:image</c> that is not an absolute URL -- hence the base URL. The image is
    /// the slice holding --start at its level, or the single slice at the shallowest level
    /// (the whole facet when --min-zoom is 0) when there is no start; without a base URL the image is left out rather than written as a link that cannot work.
    /// </summary>
    private static string SocialTags(SliceGrid grid, PyramidPlan plan, string? baseUrl, string extension,
        (int X, int Y, double? Zoom)? start, string? tileFolder)
    {
        var tags = new List<string>
        {
            "<meta property=\"og:type\" content=\"website\">",
            "<meta property=\"og:title\" content=\"Ultima Online map\">",
            "<meta property=\"og:description\" content=\"Browse the map: search places, zoom in, and share a position.\">",
            "<meta name=\"twitter:card\" content=\"summary_large_image\">",
        };

        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            string root = baseUrl.TrimEnd('/') + "/";

            // The page's own hash never reaches a server, so a crawler cannot be shown where a
            // particular visitor was looking. What it can be shown is where the page opens: the
            // slice, at the start's level, that holds the start tile.
            int level = plan.MinZoom;
            int sliceX = 0, sliceY = 0;
            if (start is { } s)
            {
                level = Math.Clamp((int)Math.Round(s.Zoom ?? plan.MaxZoom - 1), plan.MinZoom, plan.MaxZoom);
                var (cx, cy) = grid.CanvasAt(s.X, s.Y);
                long per = grid.PixelsPerSlice(level);
                sliceX = (int)Math.Clamp((long)Math.Floor(cx / per), 0, grid.SlicesAcross(level) - 1);
                sliceY = (int)Math.Clamp((long)Math.Floor(cy / per), 0, grid.SlicesDown(level) - 1);
            }

            string image = System.Net.WebUtility.HtmlEncode($"{root}{tileFolder}{level}/{sliceX}/{sliceY}{extension}");
            tags.Add($"<meta property=\"og:url\" content=\"{System.Net.WebUtility.HtmlEncode(root)}\">");
            tags.Add($"<meta property=\"og:image\" content=\"{image}\">");
        }

        return string.Join(Environment.NewLine, tags);
    }

    /// <summary>
    /// The same envelope the file and an API use, <c>{ types, pois }</c>, so that the page has
    /// one reader whether the markers were embedded or fetched.
    /// </summary>
    private static string Markers(PointsOfInterest? embedded)
    {
        if (embedded is not { Items.Count: > 0 })
            return "null";

        var lines = embedded.Items.Select(p => "  " + JsonSerializer.Serialize(p, PoiOptions));
        return "{" + Environment.NewLine +
               "\"types\": " + JsonSerializer.Serialize(embedded.Types, PoiOptions) + "," + Environment.NewLine +
               "\"pois\": [" + Environment.NewLine + string.Join("," + Environment.NewLine, lines) +
               Environment.NewLine + "]" + Environment.NewLine + "}";
    }

    /// <summary>
    /// The built-in page, <c>index.template.html</c> in the repository root, compiled into the
    /// binary so that a run needs nothing beside it. It is one file on purpose: it is both what
    /// gets written and what someone copies to start their own with --template.
    /// </summary>
    private static string DefaultTemplate() => Embedded(DefaultTemplateResource);

    private static string Embedded(string name)
    {
        using var stream = typeof(LeafletViewer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded file '{name}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private const string DefaultTemplateResource = "index.template.html";
        }
