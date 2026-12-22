using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// The genres of an ID3v2.2/2.3 genre frame (TCON) as the file writes them. TagLib# splits that
/// frame's text at every "/" and ";", so Apple's own genre "Hip-Hop/Rap" in an MP3 reached the
/// library as two genres, "Hip-Hop" and "Rap", while the same name in a FLAC stayed one (lead
/// 12-16). A genre splits only at the user's genre separators (<see cref="GenreSeparators"/>,
/// ';' always), whatever the file's format. The frame's own text is kept through a frame
/// creator registered with TagLib# (<see cref="EnsureRegistered"/>) and read here: "(17)"
/// references still name their genre, a value TagLib# wrote itself ("Hip-Hop/Rap;Trap;17" for
/// three genres) still gives three, and a "/" stays part of the name. ID3v2.4 frames hold
/// several values apart (a null between them) and are left to TagLib#.
/// A save that does not set the genres writes the frame back as it was: TagLib# rendered it
/// from its split, so any tag save (lyrics, a rating) turned "Hip-Hop/Rap" into "Hip-Hop;Rap",
/// two genres in every reader.
/// </summary>
internal static class Id3v23Genres
{
    private static readonly TagLib.ByteVector Tcon = "TCON";
    private static readonly TagLib.ByteVector Tco = "TCO";
    private static int _registered;

    /// <summary>Registers the frame creator once per process (TagLibFileTypes, when Noctis.Core
    /// loads, before any ID3v2 tag is read).</summary>
    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        TagLib.Id3v2.FrameFactory.AddFrameCreator(Create);
    }

    private static TagLib.Id3v2.Frame? Create(TagLib.ByteVector data, int offset, TagLib.Id3v2.FrameHeader header, byte version)
        => version < 4 && (header.FrameId == Tcon || header.FrameId == Tco) && header.FrameSize > 0
           && (header.Flags & (TagLib.Id3v2.FrameFlags.Compression | TagLib.Id3v2.FrameFlags.Encryption)) == 0
            && data.Count >= offset + TagLib.Id3v2.FrameHeader.Size(version) + header.FrameSize
            ? new GenreFrame(data, offset, header, version)
            : null; // empty, compressed, encrypted, or read lazily (no body yet): TagLib#'s own frame

    /// <summary>
    /// The file's genres: those of its ID3v2.2/2.3 genre frame as written when it has one, else
    /// what TagLib# reads (every other format and ID3v2.4).
    /// </summary>
    public static string[] Read(TagLib.File file)
    {
        var id3 = file.GetTag(TagLib.TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
        if (FromId3(id3) is { } written) return written;
        if (id3 is { Version: < 4 } && SplitByTagLib(id3) && ReadWhole(file) is { } whole) return whole;
        return file.Tag.Genres;
    }

    /// <summary>A genre frame TagLib# read without its text (a big tag read with
    /// ReadStyle.PictureLazy hands the frame creators its header alone) and split in two or more.</summary>
    private static bool SplitByTagLib(TagLib.Id3v2.Tag id3)
    {
        foreach (var frame in id3.GetFrames(Tcon))
            if (frame is TagLib.Id3v2.TextInformationFrame { Text.Length: > 1 } and not GenreFrame) return true;
        return false;
    }

    /// <summary>The genres from the tag read whole (pictures too), or null when it can't be read.</summary>
    private static string[]? ReadWhole(TagLib.File file)
    {
        try
        {
            using var whole = TagLib.File.Create(file.FileAbstraction, file.MimeType, TagLib.ReadStyle.None);
            return FromId3(whole.GetTag(TagLib.TagTypes.Id3v2, false) as TagLib.Id3v2.Tag);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The genres of <paramref name="tag"/>'s ID3v2.2/2.3 genre frame as written, or null
    /// (no such frame, or ID3v2.4).</summary>
    public static string[]? FromId3(TagLib.Id3v2.Tag? tag)
    {
        if (tag == null || tag.Version >= 4) return null;
        foreach (var frame in tag.GetFrames(Tcon))
            if (frame is GenreFrame { Written: { Length: > 0 } written } genre && genre.Unchanged) return written;
        return null;
    }

    /// <summary>
    /// The values of an ID3v2.2/2.3 genre text: leading "(n)" references by their genre name
    /// (an unknown one as written, as TagLib# does), "((" for a text starting with "(", a text
    /// that only repeats the reference's name dropped, then the text split at ';' and at nulls
    /// (TagLib#'s own and some taggers' joins), a number alone named like a reference.
    /// </summary>
    internal static string[] Parse(string text)
    {
        var values = new List<string>();
        foreach (var raw in text.Split('\0'))
        {
            var rest = raw;
            string? last = null;
            while (rest.Length > 1 && rest[0] == '(' && rest[1] != '(')
            {
                var close = rest.IndexOf(')');
                if (close < 0) break;
                last = Name(rest[1..close]);
                if (last.Length > 0) values.Add(last);
                rest = rest[(close + 1)..];
            }
            if (rest.StartsWith("((", StringComparison.Ordinal)) rest = rest[1..];
            rest = rest.Trim();
            if (rest.Length == 0 || (last != null && rest.Equals(last, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var piece in rest.Split(GenreSeparators.Stored))
            {
                var p = piece.Trim();
                if (p.Length > 0) values.Add(Name(p));
            }
        }
        return values.ToArray();
    }

    private static string Name(string token)
    {
        var t = token.Trim();
        return byte.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
               && TagLib.Genres.IndexToAudio(t) is { Length: > 0 } name
            ? name
            : t;
    }

    /// <summary>TagLib#'s own text frame, which also keeps the genre text as the file writes it.</summary>
    private sealed class GenreFrame : TagLib.Id3v2.TextInformationFrame
    {
        public GenreFrame(TagLib.ByteVector data, int offset, TagLib.Id3v2.FrameHeader header, byte version)
            : base(data, offset, header, version)
        {
        }

        /// <summary>The genres as written (see <see cref="Parse"/>); null when unreadable.</summary>
        public string[]? Written { get; private set; }

        private string[]? _read;
        private TagLib.ByteVector? _fields;
        private byte _fieldsVersion;

        /// <summary>False once the frame's values were set (a tag write): Written is the file's old text.</summary>
        public bool Unchanged => _read != null && Text.SequenceEqual(_read, StringComparer.Ordinal);

        protected override void ParseFields(TagLib.ByteVector data, byte version)
        {
            base.ParseFields(data, version);
            try
            {
                _read = Text.ToArray();
                _fields = new TagLib.ByteVector(data);
                _fieldsVersion = version;
                if (data.Count < 2) return;
                var encoding = (TagLib.StringType)data[0];
                Written = Parse(data.ToString(encoding, 1, data.Count - 1));
            }
            catch
            {
                Written = null;
            }
        }

        /// <summary>The frame as the file wrote it while its values were not set (ID3v2.2 and 2.3
        /// write a text frame alike), else TagLib#'s rendering of the values.</summary>
        protected override TagLib.ByteVector RenderFields(byte version)
            => _fields != null && version < 4 && _fieldsVersion < 4 && Unchanged
                ? new TagLib.ByteVector(_fields)
                : base.RenderFields(version);
    }
}
