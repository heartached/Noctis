using System.Buffers.Binary;

namespace Noctis.Services;

/// <summary>
/// The cover art of an MP4 / M4A (moov/udta/meta/ilst/covr, each picture a 'data' atom) found by
/// walking the atom headers (<see cref="DirectPictures"/>). TagLib# loads every covr picture and
/// copies it on the way (12-14: 31 MB allocated to read one M4A carrying a 7.7 MB picture).
/// <see cref="Hide"/> gives TagLib# the file without the covr atoms, its parents' sizes made smaller
/// to match. TagLib# 2.3 makes each picture's type from its bytes, not from the atom's data type
/// (<c>TagLib.Picture(ByteVector)</c>: a front cover when <c>Picture.GetExtensionFromData</c> knows
/// the format, which it tells from the first 4 and last 2 bytes, else "not a picture"); the same
/// call decides here. A covr holding anything but data atoms, or any atom that does not add up,
/// gives null, and the file is read the usual way.
/// </summary>
internal sealed class Mp4CoverAtoms : DirectPictures
{
    private readonly List<(long Start, long Length)> _removed;
    private readonly List<(long Offset, byte[] Bytes)> _patches;

    private Mp4CoverAtoms(IReadOnlyList<Block> blocks, List<(long, long)> removed, List<(long, byte[])> patches)
        : base(blocks)
    {
        _removed = removed;
        _patches = patches;
    }

    public override Stream Hide(Stream inner) => _removed.Count == 0 ? inner : new SplicedStream(inner, _removed, _patches);

    /// <summary>An atom: where it starts, its type, where its contents start and where it ends;
    /// <see cref="SizeAt"/>/<see cref="SizeBytes"/> locate its size field (0 bytes: "to the end").</summary>
    private readonly record struct Atom(long Start, string Type, long Contents, long End, long SizeAt, int SizeBytes);

    public static Mp4CoverAtoms? Find(Stream stream)
    {
        try
        {
            var length = stream.Length;
            if (Children(stream, 0, length) is not { } top) return null;
            if (Single(top, "moov") is not { } moov) return null;
            if (Children(stream, moov.Contents, moov.End) is not { } inMoov) return null;
            if (inMoov.Any(a => a.Type == "meta")) return null;      // QuickTime-style meta: not this reader's
            var udtas = inMoov.Where(a => a.Type == "udta").ToList();
            if (udtas.Count == 0) return Empty();
            if (udtas.Count > 1) return null;
            var udta = udtas[0];
            if (Children(stream, udta.Contents, udta.End) is not { } inUdta) return null;
            var metas = inUdta.Where(a => a.Type == "meta").ToList();
            if (metas.Count == 0) return Empty();
            if (metas.Count > 1) return null;
            var meta = metas[0];
            // A full atom: version and flags (0) before its children.
            if (ReadAt(stream, meta.Contents, 4) is not { } versionFlags || versionFlags.Any(b => b != 0)) return null;
            if (Children(stream, meta.Contents + 4, meta.End) is not { } inMeta) return null;
            var ilsts = inMeta.Where(a => a.Type == "ilst").ToList();
            if (ilsts.Count == 0) return Empty();
            if (ilsts.Count > 1) return null;
            var ilst = ilsts[0];
            if (Children(stream, ilst.Contents, ilst.End) is not { } items) return null;

            var blocks = new List<Block>();
            var removed = new List<(long, long)>();
            foreach (var covr in items.Where(a => a.Type == "covr"))
            {
                if (covr.SizeBytes == 0) return null;
                if (Children(stream, covr.Contents, covr.End) is not { } datas) return null;
                foreach (var data in datas)
                {
                    if (data.Type != "data" || data.SizeBytes == 0) return null;
                    // Version (1 byte) and data type (3 bytes), then 4 reserved bytes, then the picture.
                    if (data.Contents + 8 > data.End) return null;
                    var pictureStart = data.Contents + 8;
                    var pictureLength = data.End - pictureStart;
                    if (pictureLength > int.MaxValue) return null;
                    blocks.Add(new Block(TypeTagLibGives(stream, pictureStart, (int)pictureLength), pictureStart, (int)pictureLength));
                }
                removed.Add((covr.Start, covr.End - covr.Start));
            }
            if (removed.Count == 0) return Empty();

            var cut = removed.Sum(r => r.Item2);
            var patches = new List<(long, byte[])>();
            foreach (var parent in new[] { ilst, meta, udta, moov })
            {
                if (parent.SizeBytes == 0) continue;   // runs to the end of the file: still true
                var size = parent.End - parent.Start - cut;
                var field = new byte[parent.SizeBytes];
                if (parent.SizeBytes == 4)
                {
                    if (size > uint.MaxValue) return null;
                    BinaryPrimitives.WriteUInt32BigEndian(field, (uint)size);
                }
                else
                {
                    BinaryPrimitives.WriteUInt64BigEndian(field, (ulong)size);
                }
                patches.Add((parent.SizeAt, field));
            }
            return new Mp4CoverAtoms(blocks, removed, patches);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }

        static Mp4CoverAtoms Empty() => new(Array.Empty<Block>(), new List<(long, long)>(), new List<(long, byte[])>());
    }

    /// <summary>The picture type TagLib# 2.3 gives a covr picture: FrontCover when
    /// <c>GetExtensionFromData</c> knows its format (it looks at the first 4 and the last 2 bytes, so
    /// those are all it is shown), else NotAPicture.</summary>
    private static uint TypeTagLibGives(Stream stream, long start, int length)
    {
        if (length < 4) return (uint)TagLib.PictureType.NotAPicture;
        var head = ReadAt(stream, start, 4);
        var tail = ReadAt(stream, start + length - 2, 2);
        if (head is null || tail is null) return (uint)TagLib.PictureType.NotAPicture;
        var known = TagLib.Picture.GetExtensionFromData(new TagLib.ByteVector([.. head, .. tail])) != null;
        return (uint)(known ? TagLib.PictureType.FrontCover : TagLib.PictureType.NotAPicture);
    }

    private static Atom? Single(List<Atom> atoms, string type)
    {
        Atom? found = null;
        foreach (var a in atoms)
        {
            if (a.Type != type) continue;
            if (found != null) return null;
            found = a;
        }
        return found;
    }

    /// <summary>The atoms from <paramref name="start"/> to <paramref name="end"/>; null when one does not fit.</summary>
    private static List<Atom>? Children(Stream stream, long start, long end)
    {
        var atoms = new List<Atom>();
        var pos = start;
        while (pos < end)
        {
            if (end - pos < 8 || ReadAt(stream, pos, 8) is not { } head) return null;
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = System.Text.Encoding.Latin1.GetString(head, 4, 4);
            long contents = pos + 8;
            int sizeBytes = 4;
            long sizeAt = pos;
            if (size == 1)
            {
                if (ReadAt(stream, pos + 8, 8) is not { } large) return null;
                var largeSize = BinaryPrimitives.ReadUInt64BigEndian(large);
                if (largeSize > long.MaxValue) return null;
                size = (long)largeSize;
                contents = pos + 16;
                sizeBytes = 8;
                sizeAt = pos + 8;
            }
            else if (size == 0)
            {
                size = end - pos;
                sizeBytes = 0;
            }
            if (size < contents - pos || pos + size > end) return null;
            atoms.Add(new Atom(pos, type, contents, pos + size, sizeAt, sizeBytes));
            pos += size;
        }
        return atoms;
    }
}
