namespace Ameto.Storage;

/// <summary>
/// How hard a <see cref="SegmentWriter"/> packs its pages: which zstd level. A write-side choice
/// only — a page reads the same whichever level wrote it, so the reader has no branch and a
/// directory of both is normal. The levels and what they were measured to give are on
/// <see cref="SegmentWriter.FlushQuality"/>.
/// </summary>
public enum SegmentCompression
{
    /// <summary>
    /// The flush path's level (<see cref="SegmentWriter.FlushQuality"/>): a flush holds up
    /// ingest when it falls behind, and its output is short-lived — the first merge rewrites it.
    /// </summary>
    Fast = 0,

    /// <summary>
    /// The merge path's level (<see cref="SegmentWriter.MergeQuality"/>): a merged file is written
    /// once, read many times and kept until retention deletes it, so the encode cost is paid once against a
    /// smaller file for the whole of its life.
    /// </summary>
    High = 1,
}
