namespace SwMapRenderer.Tiling;

/// <summary>
/// Raw RGBA slices kept on disk while the pyramid is being built, so the in-memory working set
/// does not grow with the number of slices waiting for their siblings.
///
/// Each entry is written once and read back by its consumers. An entry is deleted when the last
/// consumer has taken it, so the scratch directory holds only what is still waiting. The bytes
/// are the exact pixels that were encoded, not the encoded file: decoding a lossy slice would
/// average something other than what was drawn.
/// </summary>
internal sealed class PixelSpill : IDisposable
{
    private sealed class Entry(string path, int refs)
    {
        public string Path { get; } = path;
        public int Refs = refs;
    }

    private readonly string _directory;
    private readonly Dictionary<long, Entry> _entries = new();
    private readonly object _gate = new();
    private long _next;

    public PixelSpill(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    /// <summary>Writes the pixels for <paramref name="refs"/> consumers to take, and returns their id.</summary>
    public long Put(byte[] pixels, int refs)
    {
        long id = Interlocked.Increment(ref _next);
        string path = Path.Combine(_directory, id.ToString("x") + ".raw");
        File.WriteAllBytes(path, pixels);

        lock (_gate)
            _entries[id] = new Entry(path, refs);

        return id;
    }

    /// <summary>The pixels of an entry that is still held. Does not give up the caller's reference.</summary>
    public byte[] Get(long id)
    {
        string path;
        lock (_gate)
            path = _entries[id].Path;

        return File.ReadAllBytes(path);
    }

    /// <summary>Reads the pixels and gives up one reference to them.</summary>
    public byte[] Take(long id)
    {
        byte[] pixels = Get(id);
        Release(id);
        return pixels;
    }

    /// <summary>Gives up one reference, deleting the entry when none are left.</summary>
    public void Release(long id)
    {
        string? toDelete = null;

        lock (_gate)
        {
            var entry = _entries[id];
            if (--entry.Refs == 0)
            {
                _entries.Remove(id);
                toDelete = entry.Path;
            }
        }

        if (toDelete != null)
            File.Delete(toDelete);
    }

    /// <summary>
    /// Removes the scratch folder. The cache folder around it stays, empty if it was made for this
    /// run. Runs whether the render succeeded or not: a failed run's scratch is no use, and the next
    /// run clears it anyway.
    /// </summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
