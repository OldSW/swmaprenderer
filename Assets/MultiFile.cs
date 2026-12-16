namespace SwMapRenderer.Assets;

/// <summary>One piece of a multi: a static at an offset from the multi's own origin tile.</summary>
public readonly record struct MultiComponent(ushort Id, short X, short Y, short Z);

/// <summary>
/// multi.idx + multi.mul -- the prefabricated groups of statics (houses, boats, moongates) that
/// an item refers to by id instead of carrying art of its own.
///
/// A record is id, x, y, z and a flag. High Seas grew it to sixteen bytes by appending a cliloc
/// count, leaving the first twelve unchanged, so the stride is picked per entry from its length
/// and the fields are read the same way either way.
/// </summary>
public sealed class MultiFile : IDisposable
{
    /// <summary>Item ids at or above this are a multi id in disguise; the rest is the index.</summary>
    public const int IdOffset = 0x4000;

    private readonly IndexedMulFile _file;

    public MultiFile(string indexPath, string dataPath) => _file = new IndexedMulFile(indexPath, dataPath);

    /// <summary>The visible components of one multi. Empty for an unused or unreadable id.</summary>
    public IReadOnlyList<MultiComponent> Get(int multiId)
    {
        var span = _file.GetData(multiId);

        int stride = StrideOf(span);
        if (stride == 0)
            return [];

        var components = new List<MultiComponent>(span.Length / stride);

        for (int offset = 0; offset + stride <= span.Length; offset += stride)
        {
            // A flag of zero is not drawn as a component: the server supplies those parts as
            // items of their own (a boat's tiller man and planks, a house's doors), so drawing
            // the multi's copy as well would double them. The origin entry is the exception --
            // see OriginGraphic.
            if (BitConverter.ToInt32(span[(offset + 8)..]) == 0)
                continue;

            components.Add(ReadComponent(span, offset));
        }

        return components;
    }

    /// <summary>
    /// The graphic a multi item draws as itself, when its origin entry is flagged zero and names
    /// real art. 0 when there is none.
    ///
    /// The client reads the first entry as the item's own graphic whenever it is not visible,
    /// and skips it as a component. A boat's origin is its mast: no server code makes one, so
    /// the mast is only ever here. Houses carry a nodraw marker (id 1) in the same slot, which is
    /// why the result is 0 for ids of two or less. A visible origin is a component and is
    /// already drawn by <see cref="Get"/>, so it is not returned here.
    /// </summary>
    public ushort OriginGraphic(int multiId)
    {
        var span = _file.GetData(multiId);

        int stride = StrideOf(span);
        if (stride == 0 || BitConverter.ToInt32(span[8..]) != 0)
            return 0;

        ushort id = BitConverter.ToUInt16(span);
        return id > 2 ? id : (ushort)0;
    }

    private static int StrideOf(ReadOnlySpan<byte> span) =>
        span.Length == 0 ? 0 : span.Length % 12 == 0 ? 12 : span.Length % 16 == 0 ? 16 : 0;

    private static MultiComponent ReadComponent(ReadOnlySpan<byte> span, int offset) => new(
        BitConverter.ToUInt16(span[offset..]),
        BitConverter.ToInt16(span[(offset + 2)..]),
        BitConverter.ToInt16(span[(offset + 4)..]),
        BitConverter.ToInt16(span[(offset + 6)..]));

    public void Dispose() => _file.Dispose();
}
