using System.Collections.Concurrent;
using System.Diagnostics;
using SwMapRenderer.Map;
using SwMapRenderer.Rendering;

namespace SwMapRenderer.Tiling;

public readonly record struct PyramidPlan(
    SliceGrid Grid,
    int MinZoom,
    int MaxZoom,
    int NativeSliceCount,
    int TotalSliceCount,
    (int X0, int Y0, int X1, int Y1) NativeSlices,
    (int X0, int Y0, int X1, int Y1) Region,
    bool MaxZoomWasCapped)
{
    /// <summary>The slice size the cost constants below were measured at (16x16 tiles, 704x704).</summary>
    private const double ReferencePixels = 704.0 * 704.0;

    /// <summary>
    /// CPU-seconds one rendered slice takes, summed over every thread. Two terms matter and they
    /// move independently:
    ///
    ///   fill     -- the slice's pixels, which --zoom and --slice-tiles scale
    ///   geometry -- the tiles it covers, which --max-zoom scales
    ///
    /// A slice above the deepest level is the same number of pixels over four times the ground
    /// per step, so counting only pixels understates it badly: at level 5 of a level-9 grid a
    /// slice covers 65,536 tiles rather than 256, and takes over three times as long as a native
    /// one. Both constants were measured on 600x500 tiles of Britain (map 1), rendering only
    /// (--min-zoom equal to --max-zoom, so no averaging) at 2 threads, where the CPU time does
    /// not yet inflate with contention. The fill term is assumed to scale with the slice's pixel
    /// count; only 704x704 slices were measured.
    /// </summary>
    public double CpuSecondsPerRenderedSlice =>
        (0.085 * Grid.SliceSize * Grid.SliceSize / ReferencePixels
         + 3.0e-6 * Grid.TilesCoveredPerSlice(MaxZoom))
        * Grid.RenderCostFactor;

    /// <summary>
    /// CPU-seconds one averaged slice takes: the 2x2 average plus encoding the result. The
    /// children are averaged from memory, so nothing is decoded.
    /// </summary>
    public double CpuSecondsPerAveragedSlice => 0.041 * Grid.SliceSize * Grid.SliceSize / ReferencePixels;

    /// <summary>Slices built by averaging rather than rendering.</summary>
    public int AveragedSliceCount => TotalSliceCount - NativeSliceCount;

    /// <summary>
    /// Megabytes one PNG slice takes on disk. Measured on land-dense terrain, so it overstates a
    /// facet that is mostly ocean; the other formats scale from it by <see cref="ImageFormat.SizeFactor"/>.
    /// </summary>
    public double MegabytesPerSlice => 1.5e-6 * (double)Grid.SliceSize * Grid.SliceSize;

    /// <summary>
    /// Wall-clock estimate, fitted to 30 runs at 2, 4 and 12 threads plus 9 more at 6, 8 and 10
    /// (levels 7 to 9, PNG) on an M2 Max, which has 8 performance cores and 4
    /// efficiency cores. The speedup has two regimes, and the knee is at the performance cores:
    ///
    ///   up to 8 threads  -- nearly linear, losing about 2% per extra thread (7.0x on eight)
    ///   past 8 threads   -- each thread lands on an efficiency core and adds about a fifth of
    ///                       a performance core (7.8x on twelve, 10% faster than eight for 17%
    ///                       more CPU and a third more memory)
    ///
    /// The knee is taken as two thirds of the logical cores, which is exactly right for the
    /// M-series Max and a guess anywhere else. The fixed second and a half is start-up: the
    /// client files, the shard overlays and the first slices before every thread is busy. Run
    /// back against the measurements it lands within -18% and +13% (mean -1%), with no trend in
    /// the thread count.
    /// </summary>
    public TimeSpan Estimate(int threads)
    {
        int fastCores = Math.Max(1, Environment.ProcessorCount * 2 / 3);
        double cpuSeconds = NativeSliceCount * CpuSecondsPerRenderedSlice
                            + AveragedSliceCount * CpuSecondsPerAveragedSlice;

        return TimeSpan.FromSeconds(1.5 + cpuSeconds / Speedup(Math.Max(1, threads), fastCores));
    }

    private static double Speedup(int threads, int fastCores)
    {
        static double Fast(int t) => t * Math.Max(0.5, 1 - 0.0217 * (t - 2));

        return threads <= fastCores
            ? (threads < 2 ? threads : Fast(threads))
            : Fast(fastCores) + 0.2 * (threads - fastCores);
    }
}

public readonly record struct PyramidResult(
    int Rendered,
    int Downsampled,
    int SkippedEmpty,
    int SkippedExisting,
    TimeSpan Elapsed);

/// <summary>
/// Writes a slippy-map tile pyramid for a facet: the deepest level is rendered slice by slice,
/// and each shallower level is built by averaging the four slices below it.
///
/// Shallower levels are downsampled rather than re-rendered at a smaller zoom. It is far
/// cheaper -- the whole pyramid above the deepest level costs a third as many pixels again --
/// and it looks better, because averaging four pixels antialiases the point-sampled art that
/// rendering at a small zoom would simply alias.
/// </summary>
public sealed class PyramidGenerator
{
    /// <summary>The scratch folder a north-up run makes inside its cache folder, or the output.</summary>
    private const string SpillFolder = ".spill";

    private readonly MapScene _scene;
    private readonly SliceGrid _grid;
    private readonly RenderOptions _options;
    private readonly string _outputDirectory;

    /// <summary>
    /// For a north-up run: the isometric grid whose pyramid is written to
    /// <see cref="_isoDirectory"/> from the same renders. Null otherwise.
    /// </summary>
    private readonly SliceGrid? _isoGrid;
    private readonly string? _isoDirectory;
    private readonly ImageFormat _format;

    public PyramidGenerator(MapScene scene, SliceGrid grid, string outputDirectory,
        SliceGrid? isoGrid = null, string? isoDirectory = null)
    {
        if ((isoGrid == null) != (isoDirectory == null))
            throw new ArgumentException("An isometric grid and its directory must be given together.");
        if (grid.NorthUp && isoGrid == null)
            throw new ArgumentException("A north-up pyramid needs the isometric grid it is cut from.");

        // The north-up pyramid has the same levels as the isometric one. Its slices are drawn at
        // the deepest level, and each isometric slice is taken at that same level, so the two grids
        // must agree on it.
        if (grid.NorthUp && grid.MaxZoom != isoGrid!.MaxZoom)
            throw new ArgumentException($"The north-up pyramid has levels up to {grid.MaxZoom} but the " +
                                        $"isometric one has {isoGrid.MaxZoom}; they must match.");

        _isoGrid = isoGrid;
        _isoDirectory = isoDirectory;

        _scene = scene;
        _grid = grid;
        _options = scene.Options;
        _outputDirectory = outputDirectory;
        _format = _options.ResolvedFormat;
    }

    /// <summary>
    /// Slices already present in the output directory under a different extension, which a
    /// resume would silently ignore -- it only looks for the format it is writing now, so the
    /// run would render everything again and leave two pyramids interleaved on disk.
    /// </summary>
    public ImageFormat? DetectForeignFormat(PyramidPlan plan)
    {
        foreach (var candidate in ImageFormat.All)
        {
            if (candidate.Extension == _format.Extension)
                continue;

            for (int y = plan.NativeSlices.Y0; y <= Math.Min(plan.NativeSlices.Y1, plan.NativeSlices.Y0 + 24); y++)
            {
                for (int x = plan.NativeSlices.X0; x <= Math.Min(plan.NativeSlices.X1, plan.NativeSlices.X0 + 24); x++)
                {
                    if (File.Exists(SlicePath(plan.MaxZoom, x, y, candidate)))
                        return candidate;
                }
            }
        }

        return null;
    }

    public PyramidPlan Plan() => PlanFor(_grid);

    /// <summary>The plan for any grid over this facet: the north-up and the isometric one differ.</summary>
    public PyramidPlan PlanFor(SliceGrid grid)
    {
        var region = ResolveRegion();
        var art = _scene.Files.Art;

        int maxZoom = _options.MaxZoom < 0 ? grid.MaxZoom : Math.Min(_options.MaxZoom, grid.MaxZoom);
        int minZoom = Math.Clamp(_options.MinZoom, 0, maxZoom);

        var native = grid.SlicesForRegion(
            maxZoom, region.X0, region.Y0, region.X1, region.Y1, art.MaxStaticWidth, art.MaxStaticHeight);

        // Count the slices that can actually hold something rather than the whole bounding box.
        var art2 = _scene.Files.Art;
        int nativeCount = 0;
        for (int y = native.Y0; y <= native.Y1; y++)
        {
            for (int x = native.X0; x <= native.X1; x++)
            {
                if (grid.SliceTouchesFacet(maxZoom, x, y, _options.MinZ, _options.MaxZ,
                        art2.MaxStaticWidth, art2.MaxStaticHeight))
                {
                    nativeCount++;
                }
            }
        }

        // Each shallower level covers the same ground with a quarter as many slices.
        int total = nativeCount;
        int levelCount = nativeCount;
        for (int z = maxZoom - 1; z >= minZoom; z--)
        {
            levelCount = (int)Math.Ceiling(levelCount / 4.0);
            total += levelCount;
        }

        return new PyramidPlan(grid, minZoom, maxZoom, nativeCount, total, native, region,
            _options.MaxZoom > grid.MaxZoom);
    }

    private (int X0, int Y0, int X1, int Y1) ResolveRegion()
    {
        var map = _grid.Map;
        if (_options.ParsedRegion is { } r)
        {
            return (Math.Clamp(r.X0, 0, map.Width - 1), Math.Clamp(r.Y0, 0, map.Height - 1),
                    Math.Clamp(r.X1, 0, map.Width - 1), Math.Clamp(r.Y1, 0, map.Height - 1));
        }

        return (0, 0, map.Width - 1, map.Height - 1);
    }

    public PyramidResult Generate(Action<string>? log = null, ProgressBar? progress = null)
    {
        if (_grid.NorthUp)
            return GenerateNorthUp(log, progress);

        var stopwatch = Stopwatch.StartNew();
        var plan = Plan();

        int rendered = 0, skippedEmpty = 0, skippedExisting = 0, downsampled = 0;

        // The deepest level is the only one that touches the client files.
        int threads = _options.Threads > 0 ? _options.Threads : Environment.ProcessorCount;
        var renderers = new ConcurrentBag<SceneRenderer>();

        // Z-order, so that the four slices under one parent are neighbours in the work list and
        // finish close together. Row order would leave a whole row of slices waiting in memory
        // for the row beneath it.
        var slices = new List<(int X, int Y)>();
        for (int y = plan.NativeSlices.Y0; y <= plan.NativeSlices.Y1; y++)
            for (int x = plan.NativeSlices.X0; x <= plan.NativeSlices.X1; x++)
                slices.Add((x, y));
        slices.Sort((a, b) => Morton(a.X, a.Y).CompareTo(Morton(b.X, b.Y)));

        int done = 0;

        // Every slice at every level is one tick, so the bar covers the averaged levels too
        // rather than sitting at 100% while they run.
        if (progress != null)
        {
            progress.SetTotal(slices.Count + Enumerable.Range(plan.MinZoom, Math.Max(plan.MaxZoom - plan.MinZoom, 0))
                .Sum(z => _grid.SlicesAcross(z) * _grid.SlicesDown(z)));
            progress.SetPhase($"levels {plan.MaxZoom}-{plan.MinZoom}");
        }

        using var spill = OpenSpill();
        var cascade = new Cascade(plan, progress, _outputDirectory, _grid.SliceSize, spill);
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = threads };

        Parallel.ForEach(slices, parallelOptions, slice =>
        {
            string path = SlicePath(plan.MaxZoom, slice.X, slice.Y);
            var result = Child.Absent;

            if (!_options.Overwrite && File.Exists(path))
            {
                Interlocked.Increment(ref skippedExisting);
                result = Child.OnDisk;
            }
            else if (!_grid.SliceTouchesFacet(plan.MaxZoom, slice.X, slice.Y, _options.MinZ, _options.MaxZ,
                         _scene.Files.Art.MaxStaticWidth, _scene.Files.Art.MaxStaticHeight))
            {
                // Cheap geometric rejection, before a canvas is cleared for nothing.
                Interlocked.Increment(ref skippedEmpty);
            }
            else
            {
                if (!renderers.TryTake(out var renderer))
                    renderer = new SceneRenderer(_scene, _grid.SliceSize, _grid.SliceSize);

                try
                {
                    var projection = _grid.ProjectionFor(plan.MaxZoom, slice.X, slice.Y);
                    var stats = renderer.Render(projection);

                    if (!Drew(stats))
                    {
                        // Off the edge of the facet. Leaving the file absent is what makes the
                        // viewer show nothing there rather than a black square.
                        Interlocked.Increment(ref skippedEmpty);
                    }
                    else
                    {
                        result = Keep(cascade, Save(renderer.Output, path));
                        Interlocked.Increment(ref rendered);
                    }
                }
                finally
                {
                    renderers.Add(renderer);
                }
            }

            // Reported on every path, empty or not: a parent waits for all four children.
            ReportProgress(ref done, slices.Count, log, progress);
            Report(cascade, plan.MaxZoom, slice.X, slice.Y, result);
        });

        log?.Invoke($"level {plan.MaxZoom}: {rendered} rendered, {skippedEmpty} empty, {skippedExisting} already present");

        for (int zoom = plan.MaxZoom - 1; zoom >= plan.MinZoom; zoom--)
        {
            int written = cascade.Written[zoom], existing = cascade.Existing[zoom];
            downsampled += written;
            skippedExisting += existing;
            log?.Invoke($"level {zoom}: {written} averaged from the level below, {existing} already present");
        }

        // Parents outside the region were never visited; the bar should still end full.
        progress?.Advance(Math.Max(0, progress.Total - progress.Done));

        stopwatch.Stop();
        return new PyramidResult(rendered, downsampled, skippedEmpty, skippedExisting, stopwatch.Elapsed);
    }

    /// <summary>Whether a render put anything on the canvas at all.</summary>
    private static bool Drew(RenderStats stats) =>
        stats.LandDrawn != 0 || stats.StaticsDrawn != 0 || stats.MobilesDrawn != 0;

    /// <summary>
    /// The north-up run, which writes both pyramids from one set of isometric renders.
    ///
    /// Each north-up slice is cut from a window of isometric slices, and each isometric slice is
    /// used by several north-up slices. The north-up slices are built a row at a time, and each
    /// isometric slice is rendered when the first row needs it and dropped after the last row that
    /// does. So every slice is drawn once, and only the strip of slices a row needs is in memory,
    /// rather than the whole isometric pyramid.
    /// </summary>
    private PyramidResult GenerateNorthUp(Action<string>? log, ProgressBar? progress)
    {
        var stopwatch = Stopwatch.StartNew();
        var iso = _isoGrid!;
        var plan = PlanFor(_grid);
        var isoPlan = PlanFor(iso);
        int threads = _options.Threads > 0 ? _options.Threads : Environment.ProcessorCount;
        int size = _grid.SliceSize;
        int isoZoom = isoPlan.MaxZoom, northZoom = plan.MaxZoom;

        // The north-up slices that can hold something, grouped into rows; the row is the unit a
        // window is used in.
        var rows = new List<List<(int X, int Y)>>();
        for (int y = plan.NativeSlices.Y0; y <= plan.NativeSlices.Y1; y++)
        {
            var row = new List<(int X, int Y)>();
            for (int x = plan.NativeSlices.X0; x <= plan.NativeSlices.X1; x++)
            {
                if (_grid.SliceTouchesFacet(northZoom, x, y, _options.MinZ, _options.MaxZ,
                        _scene.Files.Art.MaxStaticWidth, _scene.Files.Art.MaxStaticHeight))
                {
                    row.Add((x, y));
                }
            }
            if (row.Count > 0)
                rows.Add(row);
        }

        // The isometric slices that belong to the isometric pyramid, which are written and reported.
        var isoNative = new HashSet<(int X, int Y)>();
        for (int y = isoPlan.NativeSlices.Y0; y <= isoPlan.NativeSlices.Y1; y++)
            for (int x = isoPlan.NativeSlices.X0; x <= isoPlan.NativeSlices.X1; x++)
                if (iso.SliceTouchesFacet(isoZoom, x, y, _options.MinZ, _options.MaxZ,
                        _scene.Files.Art.MaxStaticWidth, _scene.Files.Art.MaxStaticHeight))
                    isoNative.Add((x, y));

        // The last row that needs each isometric slice, so it can be dropped after it.
        var lastRow = new Dictionary<(int X, int Y), int>();
        for (int r = 0; r < rows.Count; r++)
            foreach (var (x, y) in rows[r])
            {
                var (x0, y0, x1, y1) = NorthUpSampler.IsoSlicesFor(_grid, iso, northZoom, x, y);
                for (int iy = y0; iy <= y1; iy++)
                    for (int ix = x0; ix <= x1; ix++)
                        lastRow[(ix, iy)] = r;
            }

        if (progress != null)
        {
            progress.SetTotal(rows.Sum(r => r.Count) + isoNative.Count
                + Enumerable.Range(plan.MinZoom, Math.Max(plan.MaxZoom - plan.MinZoom, 0))
                    .Sum(z => _grid.SlicesAcross(z) * _grid.SlicesDown(z))
                + Enumerable.Range(isoPlan.MinZoom, Math.Max(isoPlan.MaxZoom - isoPlan.MinZoom, 0))
                    .Sum(z => iso.SlicesAcross(z) * iso.SlicesDown(z)));
            progress.SetPhase($"levels {northZoom}-{plan.MinZoom}");
        }

        // The isometric slices and the averaged children wait in the spill rather than in memory.
        using var spill = OpenSpill();

        // Only the slices the rows and the isometric pass render report to their cascades, so the
        // others must not be waited for.
        var northCascade = new Cascade(plan, progress, _outputDirectory, size, spill, rows.SelectMany(r => r));
        var isoCascade = new Cascade(isoPlan, progress, _isoDirectory!, iso.SliceSize, spill, isoNative);

        var isoRenderers = new ConcurrentBag<SceneRenderer>();
        var northSamplers = new ConcurrentBag<NorthUpSampler>();
        // Spill id of each isometric slice still needed by a row; 0 where nothing was drawn.
        var cache = new ConcurrentDictionary<(int X, int Y), long>();
        var reported = new HashSet<(int X, int Y)>();
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = threads };

        int rendered = 0, skippedEmpty = 0, skippedExisting = 0;
        int isoWritten = 0, isoExisting = 0;

        // Renders one isometric slice, writes it if it belongs to the isometric pyramid and is not
        // there yet, and reports it to that pyramid's cascade.
        void RenderIso(int ix, int iy)
        {
            var pixels = RenderIsoSlice(iso, isoZoom, ix, iy, isoRenderers);
            bool native = isoNative.Contains((ix, iy));

            // Two consumers when the slice also belongs to the isometric pyramid: the row cache, which
            // gives it up after the last row that needs it, and the cascade, which takes it.
            long id = pixels == null ? 0 : spill.Put(pixels, native ? 2 : 1);
            cache[(ix, iy)] = id;

            if (!native)
                return;

            var child = Child.Absent;
            if (pixels != null)
            {
                string path = SlicePathIn(_isoDirectory!, isoZoom, ix, iy);
                if (!_options.Overwrite && File.Exists(path))
                {
                    Interlocked.Increment(ref isoExisting);
                }
                else
                {
                    ImageOutput.SaveAtomically(pixels, iso.SliceSize, iso.SliceSize, path, _format,
                        _options.Quality, Backdrop);
                    Interlocked.Increment(ref isoWritten);
                }
                child = Child.Spilled(id);
            }

            progress?.Tick();
            Report(isoCascade, isoZoom, ix, iy, child);
        }

        for (int r = 0; r < rows.Count; r++)
        {
            // Every isometric slice this row needs and that is not in hand yet, rendered in parallel.
            var missing = new HashSet<(int X, int Y)>();
            foreach (var (x, y) in rows[r])
            {
                var (x0, y0, x1, y1) = NorthUpSampler.IsoSlicesFor(_grid, iso, northZoom, x, y);
                for (int iy = y0; iy <= y1; iy++)
                    for (int ix = x0; ix <= x1; ix++)
                        if (!cache.ContainsKey((ix, iy)))
                            missing.Add((ix, iy));
            }

            Parallel.ForEach(missing, parallelOptions, k =>
            {
                RenderIso(k.X, k.Y);
                lock (reported) reported.Add(k);
            });

            // The row itself: each north-up slice sampled from the isometric slices now in hand.
            Parallel.ForEach(rows[r], parallelOptions, slice =>
            {
                string path = SlicePathIn(_outputDirectory, northZoom, slice.X, slice.Y);
                var result = Child.Absent;

                if (!_options.Overwrite && File.Exists(path))
                {
                    Interlocked.Increment(ref skippedExisting);
                    result = Child.OnDisk;
                }
                else
                {
                    if (!northSamplers.TryTake(out var worker))
                        worker = new NorthUpSampler(_grid, iso);

                    var pixels = new byte[size * size * 4];
                    try
                    {
                        bool any = worker.Render(northZoom, slice.X, slice.Y, pixels,
                            (ix, iy) => cache.TryGetValue((ix, iy), out long v) && v != 0 ? spill.Get(v) : null);

                        if (!any)
                        {
                            Interlocked.Increment(ref skippedEmpty);
                        }
                        else
                        {
                            ImageOutput.SaveAtomically(pixels, size, size, path, _format, _options.Quality, Backdrop);
                            result = Keep(northCascade, pixels);
                            Interlocked.Increment(ref rendered);
                        }
                    }
                    finally
                    {
                        northSamplers.Add(worker);
                    }
                }

                progress?.Tick();
                Report(northCascade, northZoom, slice.X, slice.Y, result);
            });

            // Drop the isometric slices no later row needs.
            foreach (var key in cache.Keys)
                if (lastRow.TryGetValue(key, out int last) && last <= r
                    && cache.TryRemove(key, out long id) && id != 0)
                    spill.Release(id);
        }

        // Isometric slices the north-up rows never needed still belong to the isometric pyramid.
        Parallel.ForEach(isoNative, parallelOptions, k =>
        {
            bool done;
            lock (reported) done = reported.Contains(k);
            if (!done)
                RenderIso(k.X, k.Y);
        });

        log?.Invoke($"north-up level {northZoom}: {rendered} rendered, {skippedEmpty} empty, {skippedExisting} already present");
        log?.Invoke($"isometric level {isoZoom}: {isoWritten} rendered, {isoExisting} already present");

        int downsampled = 0;
        for (int zoom = northZoom - 1; zoom >= plan.MinZoom; zoom--)
            downsampled += northCascade.Written[zoom];
        for (int zoom = isoZoom - 1; zoom >= isoPlan.MinZoom; zoom--)
            downsampled += isoCascade.Written[zoom];

        progress?.Advance(Math.Max(0, progress.Total - progress.Done));

        stopwatch.Stop();
        return new PyramidResult(rendered + isoWritten, downsampled, skippedEmpty,
            skippedExisting + isoExisting, stopwatch.Elapsed);
    }

    /// <summary>
    /// Draws one isometric slice at the deepest level, as straight-alpha RGBA, or null when nothing
    /// is drawn there or the slice is off the facet.
    /// </summary>
    private byte[]? RenderIsoSlice(SliceGrid iso, int zoom, int ix, int iy, ConcurrentBag<SceneRenderer> pool)
    {
        if (ix < 0 || iy < 0 || ix >= iso.SlicesAcross(zoom) || iy >= iso.SlicesDown(zoom))
            return null;

        var art = _scene.Files.Art;
        if (!iso.SliceTouchesFacet(zoom, ix, iy, _options.MinZ, _options.MaxZ, art.MaxStaticWidth, art.MaxStaticHeight))
            return null;

        if (!pool.TryTake(out var renderer))
            renderer = new SceneRenderer(_scene, iso.SliceSize, iso.SliceSize);

        try
        {
            var stats = renderer.Render(iso.ProjectionFor(zoom, ix, iy));
            if (!Drew(stats))
                return null;

            var pixels = new byte[iso.SliceSize * iso.SliceSize * 4];
            renderer.Output.CopyTo(pixels);
            return pixels;
        }
        finally
        {
            pool.Add(renderer);
        }
    }

    private static long Morton(int x, int y)
    {
        long key = 0;
        for (int bit = 0; bit < 21; bit++)
            key |= ((long)(x >> bit & 1) << (2 * bit)) | ((long)(y >> bit & 1) << (2 * bit + 1));
        return key;
    }

    private static void ReportProgress(ref int done, int total, Action<string>? log, ProgressBar? progress)
    {
        progress?.Tick();
        int n = Interlocked.Increment(ref done);
        if (log != null && (n % 500 == 0 || n == total))
            log($"  {n}/{total} slices");
    }

    /// <summary>Where a slice's pixels are, as its parent will need them.</summary>
    private readonly record struct Child(byte[]? Pixels, bool IsOnDisk, long SpillId = 0)
    {
        /// <summary>Not drawn and not written: nothing to average.</summary>
        public static readonly Child Absent = new(null, false);

        /// <summary>Written by an earlier run, or possibly so: read it back if it is there.</summary>
        public static readonly Child OnDisk = new(null, true);

        /// <summary>Just written; these are the pixels that were encoded, so nothing is decoded again.</summary>
        public static Child InMemory(byte[] pixels) => new(pixels, false);

        /// <summary>Just written, and held in a <see cref="PixelSpill"/> rather than in memory.</summary>
        public static Child Spilled(long id) => new(null, false, id);
    }

    /// <summary>A parent waiting for its four children, one per quadrant.</summary>
    private sealed class Node
    {
        public readonly object Gate = new();
        public readonly Child[] Slots = new Child[4];
        public int Reported;
    }

    /// <summary>
    /// The averaged levels, built bottom-up as the deepest level is rendered. A parent is
    /// averaged by whichever thread reports its fourth child, straight from the pixels that child
    /// was encoded from, and its own pixels go up the same way -- so no slice is decoded unless a
    /// previous run left it on disk, and none is kept longer than its siblings take to finish.
    /// </summary>
    private sealed class Cascade
    {
        public readonly ConcurrentDictionary<(int X, int Y), Node>[] Nodes;
        public readonly int[] Written, Existing;
        public readonly ProgressBar? Progress;
        public readonly (int X0, int Y0, int X1, int Y1)[] Active;
        public readonly int MinZoom;

        /// <summary>The pyramid this cascade writes, and the edge of its slices in pixels.</summary>
        public readonly string Directory;
        public readonly int Size;

        /// <summary>Where finished children wait for their siblings, or null to keep them in memory.</summary>
        public readonly PixelSpill? Spill;

        /// <summary>
        /// The cells that will report at each level, when that is not every cell of the box: the
        /// ancestors of the deepest cells that are rendered. Null when every cell of the box reports.
        /// </summary>
        private readonly HashSet<(int X, int Y)>[]? _reporting;

        /// <param name="leaves">The deepest cells that will report, if they are fewer than the box.
        /// A parent waits for all four of its children, so a child that never reports must be
        /// counted as done up front; otherwise its parent is never written.</param>
        public Cascade(PyramidPlan plan, ProgressBar? progress, string directory, int size, PixelSpill? spill = null,
            IEnumerable<(int X, int Y)>? leaves = null)
        {
            Progress = progress;
            MinZoom = plan.MinZoom;
            Directory = directory;
            Size = size;
            Spill = spill;
            Nodes = new ConcurrentDictionary<(int, int), Node>[plan.MaxZoom + 1];
            Written = new int[plan.MaxZoom + 1];
            Existing = new int[plan.MaxZoom + 1];
            Active = new (int, int, int, int)[plan.MaxZoom + 1];

            // The slices this run covers, at each level. Anything beside them may still be on
            // disk from an earlier run, and a parent at the edge has to average those in.
            for (int z = 0; z <= plan.MaxZoom; z++)
            {
                Nodes[z] = new();
                int d = plan.MaxZoom - z;
                var n = plan.NativeSlices;
                Active[z] = (n.X0 >> d, n.Y0 >> d, n.X1 >> d, n.Y1 >> d);
            }

            if (leaves == null)
                return;

            _reporting = new HashSet<(int, int)>[plan.MaxZoom + 1];
            for (int z = 0; z <= plan.MaxZoom; z++)
                _reporting[z] = new();

            foreach (var (x, y) in leaves)
                for (int z = 0; z <= plan.MaxZoom; z++)
                {
                    int d = plan.MaxZoom - z;
                    _reporting[z].Add((x >> d, y >> d));
                }
        }

        /// <summary>Whether the cell at this level will report to the cascade, so its parent waits for it.</summary>
        public bool Reports(int zoom, int x, int y)
        {
            if (_reporting != null)
                return _reporting[zoom].Contains((x, y));

            var (x0, y0, x1, y1) = Active[zoom];
            return x >= x0 && x <= x1 && y >= y0 && y <= y1;
        }
    }

    private void Report(Cascade c, int zoom, int x, int y, Child child)
    {
        while (zoom > c.MinZoom)
        {
            int parentZoom = zoom - 1, px = x >> 1, py = y >> 1;
            var node = c.Nodes[parentZoom].GetOrAdd((px, py), key => NewNode(c, parentZoom, key.X, key.Y));

            bool complete;
            lock (node.Gate)
            {
                node.Slots[(x & 1) | ((y & 1) << 1)] = child;
                complete = ++node.Reported == 4;
            }

            if (!complete)
                return;

            c.Nodes[parentZoom].TryRemove((px, py), out _);
            child = Average(c, node, parentZoom, px, py);
            (zoom, x, y) = (parentZoom, px, py);
        }
    }

    private static Node NewNode(Cascade c, int zoom, int px, int py)
    {
        var node = new Node();

        for (int i = 0; i < 4; i++)
        {
            int cx = px * 2 + (i & 1), cy = py * 2 + (i >> 1);
            if (!c.Reports(zoom + 1, cx, cy))
            {
                node.Slots[i] = Child.OnDisk;
                node.Reported++;
            }
        }

        return node;
    }

    /// <summary>
    /// Builds one parent from its four children. A parent with no children at all is left absent,
    /// so empty ocean does not grow files as it rises through the pyramid.
    /// </summary>
    private Child Average(Cascade c, Node node, int zoom, int px, int py)
    {
        c.Progress?.Tick();

        int size = c.Size;
        string path = SlicePathIn(c.Directory, zoom, px, py);

        if (!_options.Overwrite && File.Exists(path))
        {
            Interlocked.Increment(ref c.Existing[zoom]);
            return Child.OnDisk;
        }

        var pixels = new byte[size * size * 4];
        bool any = false;

        for (int i = 0; i < 4; i++)
        {
            var slot = node.Slots[i];
            var data = slot.Pixels;
            if (data == null && slot.SpillId != 0)
                data = c.Spill!.Take(slot.SpillId);

            if (data == null && slot.IsOnDisk)
            {
                string childPath = SlicePathIn(c.Directory, zoom + 1, px * 2 + (i & 1), py * 2 + (i >> 1));
                if (File.Exists(childPath))
                {
                    data = LoadChild(childPath, out int w, out int h);
                    if (w != size || h != size)
                        data = null;
                }
            }

            node.Slots[i] = default;
            if (data == null)
                continue;

            any = true;
            AverageInto(data, pixels, size, (i & 1) * (size / 2), (i >> 1) * (size / 2));
        }

        if (!any)
            return Child.Absent;

        ImageOutput.SaveAtomically(pixels, size, size, path, _format, _options.Quality, Backdrop);
        Interlocked.Increment(ref c.Written[zoom]);
        return Keep(c, pixels);
    }

    /// <summary>
    /// The scratch store for one run, under the cache folder when one is given and in the output
    /// otherwise. A folder a run that died left behind is cleared first, so its files are not
    /// mistaken for this run's.
    /// </summary>
    private PixelSpill OpenSpill()
    {
        string root = _options.Cache is { } cacheFolder ? Path.GetFullPath(cacheFolder) : _outputDirectory;
        string directory = Path.Combine(root, SpillFolder);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);

        return new PixelSpill(directory);
    }

    /// <summary>
    /// Holds a just-written slice for its parent: in the spill when the cascade has one, otherwise
    /// in memory. <paramref name="refs"/> is how many consumers will take it.
    /// </summary>
    private static Child Keep(Cascade c, byte[] pixels, int refs = 1) =>
        c.Spill is { } spill ? Child.Spilled(spill.Put(pixels, refs)) : Child.InMemory(pixels);

    /// <summary>
    /// A child slice as straight RGBA bytes. Null, with a zero size, if the file cannot be decoded.
    /// </summary>
    private static byte[]? LoadChild(string path, out int width, out int height) =>
        SkiaOutput.Load(path, out width, out height);

    /// <summary>
    /// Averages each 2x2 block of the child into one pixel of the parent quadrant.
    ///
    /// Premultiplied before averaging: averaging straight alpha would drag the colour of fully
    /// transparent pixels into their neighbours, fringing every sprite edge.
    /// </summary>
    private static void AverageInto(byte[] child, byte[] parent, int size, int offsetX, int offsetY)
    {
        int half = size / 2;
        int stride = size * 4;

        for (int y = 0; y < half; y++)
        {
            int row0 = y * 2 * stride;
            int row1 = row0 + stride;
            int destY = offsetY + y;

            for (int x = 0; x < half; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;

                for (int i = 0; i < 2; i++)
                {
                    int p = (i == 0 ? row0 : row1) + x * 8;
                    int q = p + 4;

                    float pa = child[p + 3] / 255f, qa = child[q + 3] / 255f;
                    r += child[p] / 255f * pa + child[q] / 255f * qa;
                    g += child[p + 1] / 255f * pa + child[q + 1] / 255f * qa;
                    b += child[p + 2] / 255f * pa + child[q + 2] / 255f * qa;
                    a += pa + qa;
                }

                r /= 4f;
                g /= 4f;
                b /= 4f;
                a /= 4f;

                int o = ((destY * size) + offsetX + x) * 4;
                if (a > 0f)
                {
                    float inv = 1f / a;
                    parent[o] = ToByte(r * inv);
                    parent[o + 1] = ToByte(g * inv);
                    parent[o + 2] = ToByte(b * inv);
                }

                parent[o + 3] = ToByte(a);
            }
        }
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);

    /// <summary>Writes the slice and returns the pixels that were encoded.</summary>
    private byte[] Save(IRasterizer rasterizer, string path)
    {
        var pixels = new byte[rasterizer.Width * rasterizer.Height * 4];
        rasterizer.CopyTo(pixels);

        ImageOutput.SaveAtomically(pixels, rasterizer.Width, rasterizer.Height, path, _format,
            _options.Quality, Backdrop);
        return pixels;
    }

    /// <summary>
    /// What a format without alpha flattens onto. The configured background if it is opaque,
    /// black otherwise -- a pyramid's background defaults to transparent, which JPEG cannot
    /// carry, and black is what the viewer's page shows behind absent slices anyway.
    /// </summary>
    private System.Numerics.Vector4 Backdrop =>
        _options.BackgroundColor.W >= 1f ? _options.BackgroundColor : new System.Numerics.Vector4(0, 0, 0, 1);

    private string SlicePath(int zoom, int x, int y) => SlicePath(zoom, x, y, _format);

    private string SlicePathIn(string directory, int zoom, int x, int y) =>
        Path.Combine(directory, zoom.ToString(), x.ToString(), $"{y}{_format.Extension}");

    private string SlicePath(int zoom, int x, int y, ImageFormat format) =>
        Path.Combine(_outputDirectory, zoom.ToString(), x.ToString(), $"{y}{format.Extension}");
}
