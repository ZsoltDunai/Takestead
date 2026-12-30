using System.Collections.Immutable;

namespace SteadyRec.Core.Editing;

/// <summary>One recording together with the files that belong to it. Editing never changes any of them.</summary>
public sealed record Recording
{
    public required string File { get; init; }
    public required long Bytes { get; init; }
    public required double Seconds { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double Fps { get; init; }
    public bool HasSound { get; init; }
    /// <summary>What the PC played and the microphone, when each was also saved by itself.</summary>
    public string? SpeakerFile { get; init; }
    public string? MicrophoneFile { get; init; }
    public string? CameraFile { get; init; }
    public bool HasSeparateSound => SpeakerFile is not null || MicrophoneFile is not null;
}

/// <summary>A part of one recording, in pictures: from the first to just before the last.</summary>
public sealed record Piece(int Recording, long From, long To)
{
    public long Length => To - From;
    /// <summary>In percent. Of the sound in the video, or of each sound when they were saved separately.</summary>
    public int Volume { get; init; } = 100;
    public int SpeakerVolume { get; init; } = 100;
    public int MicrophoneVolume { get; init; } = 100;
    public double FadeInSeconds { get; init; }
    public double FadeOutSeconds { get; init; }
    public bool ShowCamera { get; init; } = true;
    public CameraPlace CameraPlace { get; init; } = CameraPlace.BottomRight;
    public int CameraPercent { get; init; } = 20;

    /// <summary>With the sound of another piece.</summary>
    public Piece SoundLike(Piece other) => this with { Volume = other.Volume, SpeakerVolume = other.SpeakerVolume, MicrophoneVolume = other.MicrophoneVolume };
    public Piece CameraLike(Piece other) => this with { ShowCamera = other.ShowCamera, CameraPlace = other.CameraPlace, CameraPercent = other.CameraPercent };
}

/// <summary>
/// A whole edit. It is never changed, only replaced by a new one, so undo is simply the one before.
/// All places are counted in pictures at <see cref="Fps"/>, in the result ("position") or in a recording ("picture").
/// </summary>
public sealed record Edit
{
    public const int SampleRate = 48_000;

    public required int Fps { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public ImmutableList<Recording> Recordings { get; init; } = [];
    public ImmutableList<Piece> Pieces { get; init; } = [];
    public ImmutableList<Mark> Marks { get; init; } = [];

    public static Edit Of(Recording recording, Piece? like = null)
    {
        var empty = new Edit { Fps = Math.Clamp((int)Math.Round(recording.Fps), 1, 60), Width = recording.Width, Height = recording.Height };
        return empty.Add(recording, like);
    }

    public long Length => Pieces.Sum(p => p.Length);
    public double Seconds => Length / (double)Fps;
    public long LengthOf(int recording) => Math.Max(1, (long)Math.Round(Recordings[recording].Seconds * Fps));
    public long TimeOf(long picture) => picture * 10_000_000 / Fps;
    public long SampleOf(long position) => position * SampleRate / Fps;

    /// <summary>The piece at a position in the result, and the picture of its recording. The end belongs to the last piece.</summary>
    public (int Piece, long Picture) At(long position)
    {
        position = Math.Clamp(position, 0, Math.Max(0, Length - 1));
        for (int i = 0; i < Pieces.Count; i++)
        {
            if (position < Pieces[i].Length) return (i, Pieces[i].From + position);
            position -= Pieces[i].Length;
        }
        throw new InvalidOperationException("The edit is empty.");
    }

    public long StartOf(int piece) => Pieces.Take(piece).Sum(p => p.Length);

    /// <summary>Whether a piece goes on exactly where the one before it ends, as after splitting.</summary>
    public bool GoesOn(int piece) => piece > 0 && Pieces[piece - 1] is var before && before.Recording == Pieces[piece].Recording && before.To == Pieces[piece].From;

    // Every change below returns the same edit when there is nothing to do.

    public Edit Add(Recording recording, Piece? like = null)
    {
        var added = this with { Recordings = Recordings.Add(recording) };
        int number = Recordings.Count;
        return added with { Pieces = Pieces.Add((like ?? new Piece(0, 0, 0)) with { Recording = number, From = 0, To = added.LengthOf(number) }) };
    }

    public Edit Split(long position)
    {
        if (position <= 0 || position >= Length) return this;
        var (i, picture) = At(position);
        var piece = Pieces[i];
        if (picture == piece.From) return this;
        return this with
        {
            Pieces = Pieces.SetItem(i, piece with { To = picture, FadeOutSeconds = 0 }).Insert(i + 1, piece with { From = picture, FadeInSeconds = 0 }),
        };
    }

    /// <summary>The last piece stays: a video needs at least one.</summary>
    public Edit Delete(int piece) => Pieces.Count < 2 || !Has(piece) ? this : this with { Pieces = Pieces.RemoveAt(piece) };

    /// <summary>Moves the beginning or end of a piece. It can also grow again, up to the whole recording.</summary>
    public Edit Trim(int piece, bool end, long by)
    {
        if (!Has(piece)) return this;
        var p = Pieces[piece];
        var changed = end ? p with { To = Math.Clamp(p.To + by, p.From + 1, LengthOf(p.Recording)) } : p with { From = Math.Clamp(p.From + by, 0, p.To - 1) };
        return changed == p ? this : this with { Pieces = Pieces.SetItem(piece, changed) };
    }

    /// <param name="to">The number the piece has afterwards.</param>
    public Edit Move(int piece, int to)
    {
        to = Math.Clamp(to, 0, Pieces.Count - 1);
        return piece == to || !Has(piece) ? this : this with { Pieces = Pieces.RemoveAt(piece).Insert(to, Pieces[piece]) };
    }

    public Edit With(int piece, Func<Piece, Piece> change) => Has(piece) && change(Pieces[piece]) is var changed && changed != Pieces[piece]
        ? this with { Pieces = Pieces.SetItem(piece, changed) } : this;

    public Edit WithAll(Func<Piece, Piece> change) => this with { Pieces = [.. Pieces.Select(change)] };

    private bool Has(int piece) => piece >= 0 && piece < Pieces.Count;

    // Zooms, captions and covers

    public Edit Add(Mark mark) => this with { Marks = Marks.Add(Checked(mark)) };
    public Edit With(int mark, Mark changed) => mark < 0 || mark >= Marks.Count || Checked(changed) == Marks[mark] ? this : this with { Marks = Marks.SetItem(mark, Checked(changed)) };
    public Edit Remove(int mark) => mark < 0 || mark >= Marks.Count ? this : this with { Marks = Marks.RemoveAt(mark) };

    private Mark Checked(Mark mark)
    {
        long length = LengthOf(mark.Recording), from = Math.Clamp(mark.From, 0, length - 1);
        return mark.Checked() with { From = from, To = Math.Clamp(mark.To, from + 1, length) };
    }

    public IEnumerable<T> MarksAt<T>(int recording, long picture) where T : Mark => Marks.OfType<T>().Where(m => m.Recording == recording && m.From <= picture && picture < m.To);

    /// <summary>The part of a recording's picture that is shown.</summary>
    public Share ViewAt(int recording, long picture)
    {
        if (MarksAt<Zoom>(recording, picture).LastOrDefault() is not { } zoom) return Share.All;
        double soft = Math.Min(Zoom.SoftSeconds * Fps, (zoom.To - zoom.From) / 2.0);
        double x = Math.Clamp(Math.Min(picture - zoom.From, zoom.To - 1 - picture) / Math.Max(1, soft), 0, 1);
        return Share.Between(Share.All, zoom.Part, x * x * (3 - 2 * x));
    }

    /// <summary>Where the marks of one kind are in the result. One that is in several pieces is there several times.</summary>
    public IEnumerable<(int Mark, long From, long To)> Places()
    {
        long start = 0;
        foreach (var piece in Pieces)
        {
            for (int i = 0; i < Marks.Count; i++)
                if (Marks[i] is var m && m.Recording == piece.Recording && Math.Max(m.From, piece.From) is var from && Math.Min(m.To, piece.To) is var to && from < to)
                    yield return (i, start + from - piece.From, start + to - piece.From);
            start += piece.Length;
        }
    }

    // Saving without encoding

    /// <summary>What prevents that, in words for the user, or null.</summary>
    public string? NoQuickSave()
    {
        if (Places().Any()) return "zooms, captions and boxes have to be drawn into the video";
        if (Pieces.Any(p => p.ShowCamera && Recordings[p.Recording].CameraFile is not null)) return "the camera has to be drawn into the video";
        return null;
    }

    /// <summary>
    /// The same edit with every piece beginning at a key picture. Pieces only get shorter, never longer: otherwise something
    /// would come back that was cut out on purpose.
    /// </summary>
    /// <param name="keys">For each recording the numbers of its key pictures, in order.</param>
    /// <returns>Null when nothing is left.</returns>
    public Edit? ForQuickSave(IReadOnlyList<IReadOnlyList<long>> keys)
    {
        var pieces = new List<Piece>();
        Piece? before = null;
        bool kept = false;
        foreach (var piece in Pieces)
        {
            // Goes on where the one before ends: nothing has to be cut here.
            if (kept && before is not null && before.Recording == piece.Recording && before.To == piece.From) pieces.Add(piece);
            else
            {
                long from = keys[piece.Recording].Where(k => k >= piece.From).DefaultIfEmpty(long.MaxValue).First();
                kept = from < piece.To;
                if (kept) pieces.Add(piece with { From = from });
            }
            before = piece;
        }
        return pieces.Count == 0 ? null : this with { Pieces = [.. pieces] };
    }

    /// <summary>Which places of this edit are missing in what <see cref="ForQuickSave"/> made of it.</summary>
    public IEnumerable<(long From, long To)> LostIn(Edit quick)
    {
        long start = 0;
        int next = 0;
        foreach (var piece in Pieces)
        {
            bool kept = next < quick.Pieces.Count && quick.Pieces[next] is var q && q.Recording == piece.Recording && q.To == piece.To && q.From >= piece.From;
            long lost = kept ? quick.Pieces[next++].From - piece.From : piece.Length;
            if (lost > 0) yield return (start, start + lost);
            start += piece.Length;
        }
    }
}
