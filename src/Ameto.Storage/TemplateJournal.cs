using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Storage;

/// <summary>
/// When this server first saw each message template: what tells a message that is NEW from one that
/// has been coming for weeks, without a read of everything stored.
///
/// <para>A template is kept as 128 bits of its text's hash, with the time of the earliest event of it
/// the journal was told of and the day it was last told of one. The journal is told at the door, once
/// a day for each template in the intern pool (<see cref="Note(int, string, long)"/>): a bit a pool
/// index says that today's note was made, so an event of a known template costs one read of a word.</para>
///
/// <para>A TEMPLATE THE POOL DOES NOT HOLD is told of too (<see cref="NoteUnpooled"/>): the pool
/// turns a text away at its first sight once its service holds many, and that first sight is the
/// one a message that is new and comes once has. Such a template is kept as a WEAK one until the
/// pool holds it: a day takes at most <see cref="WeakADay"/> new ones, and a full journal gives the
/// weak up before any other — so texts that are no templates, each one new, cost a day's share of
/// lookups and the places of their own kind, and nothing of what the pool holds.</para>
///
/// <para>IT ANSWERS FOR WHAT IT WAS TOLD, SINCE <see cref="TrackedSince"/>. A template first seen
/// before that reads as first seen at its next event, and so may one the journal had to forget: it
/// holds at most <see cref="MaxEntries"/> templates, and past that gives up the weak first, then the
/// ones longest not seen — of those, the latest come first. What it keeps is saved by
/// <see cref="Tick"/> and <see cref="Save"/>; a stop that saves nothing loses the notes since the
/// last save, and the replay of the write-ahead log tells of those events again.</para>
///
/// <para>Thread-safe.</para>
/// </summary>
public sealed class TemplateJournal
{
    /// <summary>The journal's file, in the data directory.</summary>
    public const string FileName = "templates.seen";

    /// <summary>The templates a journal holds at the most, by default: as many as the intern pool has texts.</summary>
    public const int DefaultMaxEntries = StringInternPool.DefaultMaxPoolSize;

    internal const uint Magic   = 0x4A544D41;   // "AMTJ"
    internal const int  Version = 1;

    private const int HeaderBytes = 24;   // magic, version, tracked since, count, reserved
    private const int EntryBytes  = 32;   // the key's two halves, first seen, last told (day), flags
    private const int CrcBytes    = 4;
    private const int WeakFlag    = 1;

    /// <summary>
    /// The largest file that is read: one of sixteen journals of the default size. A larger one is
    /// no journal a server wrote, and is set aside unread — its bytes are not this process's to hold.
    /// </summary>
    internal const long MaxFileBytes = HeaderBytes + (long)EntryBytes * DefaultMaxEntries * 16 + CrcBytes;

    /// <summary>The texts whose note of today is remembered without their key: see <see cref="NoteUnpooled"/>.</summary>
    private const int RecentSlots = 1024;

    /// <param name="Weak">Told of by events the pool did not hold, and by no other yet.</param>
    private readonly record struct Entry(long FirstSeenTicks, int LastToldDay, bool Weak);

    private readonly Lock                       _lock    = new();
    private readonly Dictionary<UInt128, Entry> _entries = new();
    private readonly ulong[]                    _noted;
    private readonly ulong[]                    _recent  = new ulong[RecentSlots];
    private readonly string?                    _path;
    private readonly int                        _maxEntries;
    private readonly TimeProvider               _clock;
    private readonly ILogger?                   _logger;
    private long _trackedSinceTicks;
    private int  _notedDay;
    private int  _weakLeft;      // the new weak templates today may still take
    private bool _dirty;
    private bool _saveFailed;
    private bool _unread;        // the file is there and was not read: it is not written over before it is

    private TemplateJournal(string? path, int maxEntries, int poolSize, TimeProvider clock, ILogger? logger)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(poolSize, 1);
        _path       = path;
        _maxEntries = maxEntries;
        _clock      = clock;
        _logger     = logger;
        _noted      = new ulong[(poolSize + 63) >> 6];

        long now = clock.GetUtcNow().UtcTicks;
        _trackedSinceTicks = now;
        _notedDay          = DayOf(now);
        _weakLeft          = WeakADay;
    }

    /// <summary>
    /// The journal of <paramref name="dataDirectory"/>: what its file holds, or an empty one that
    /// tracks from now when there is no file, or none that reads (that one is set aside as
    /// <c>.corrupt</c>). A file that is there and cannot be opened — held by another program, say —
    /// may be a good journal: it is left as it is and read again before anything is saved over it
    /// (<see cref="Save"/>), and what this journal was told meanwhile is added to what it holds.
    /// Never throws: a journal that cannot be read or saved only knows less.
    /// </summary>
    /// <param name="poolSize">The most indexes the intern pool hands out (<see cref="StringInternPool.MaxPoolSize"/>).</param>
    public static TemplateJournal Open(
        string dataDirectory, ILogger? logger = null,
        int maxEntries = DefaultMaxEntries, int poolSize = StringInternPool.DefaultMaxPoolSize, TimeProvider? clock = null)
    {
        string path    = Path.Combine(dataDirectory, FileName);
        var    journal = new TemplateJournal(path, maxEntries, poolSize, clock ?? TimeProvider.System, logger);
        // A file another program holds for a moment is usually free again at once.
        for (int attempt = 1; !journal.TakeFile(merge: false, say: attempt == OpenAttempts); attempt++)
        {
            if (attempt == OpenAttempts) { journal._unread = true; break; }
            Thread.Sleep(OpenRetryDelay);
        }
        return journal;
    }

    private const int OpenAttempts = 3;
    private static readonly TimeSpan OpenRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Takes what the journal's file holds. False when the file is there and could not be opened, or
    /// is no journal and could not be set aside: it stays as it is, for another try.
    /// </summary>
    /// <param name="merge">Add the file to what this journal holds (<see cref="TryLoad"/>).</param>
    /// <param name="say">Log the failure.</param>
    private bool TakeFile(bool merge, bool say)
    {
        string path = _path!;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                lock (_lock) _dirty = true;   // the first save writes since when it tracks, with nothing noted yet
                return true;
            }
            if (file.Length <= MaxFileBytes && TryLoad(File.ReadAllBytes(path), merge)) return true;

            File.Move(path, path + ".corrupt", overwrite: true);
            _logger?.LogWarning(
                "The message template journal {Path} does not read; it is set aside, and templates are tracked from now", path);
            lock (_lock) _dirty = true;       // so that the next save writes the one that replaces it
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (say)
                _logger?.LogWarning(ex,
                    "The message template journal {Path} could not be read; it is left as it is and read again before the next save", path);
            return false;
        }
    }

    /// <summary>A journal that is kept in memory alone, for a store that has no directory of its own to give it.</summary>
    public static TemplateJournal InMemory(
        int maxEntries = DefaultMaxEntries, int poolSize = StringInternPool.DefaultMaxPoolSize, TimeProvider? clock = null) =>
        new(path: null, maxEntries, poolSize, clock ?? TimeProvider.System, logger: null);

    /// <summary>The most templates this journal holds.</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>The new templates a day takes from events the pool did not hold: a sixteenth of the journal, at least one.</summary>
    public int WeakADay => Math.Max(1, _maxEntries / 16);

    /// <summary>The templates it holds now.</summary>
    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>
    /// Since when the journal has been told of templates: the first start of a server with one, or
    /// the start that found its file missing or unreadable. Nothing it answers is earlier than what
    /// it was told since.
    /// </summary>
    public DateTimeOffset TrackedSince => new(Volatile.Read(ref _trackedSinceTicks), TimeSpan.Zero);

    // ── The key ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A template's key: 128 bits of the SHA-256 of its text as UTF-8. Bytes that are no UTF-8 are
    /// keyed as the text they decode to, so that a template has one key whether it is read off a
    /// stored page or off an event that was built.
    /// </summary>
    public static UInt128 KeyOf(ReadOnlySpan<byte> utf8)
    {
        if (!Utf8.IsValid(utf8)) return KeyOf(Encoding.UTF8.GetString(utf8).AsSpan());

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, hash);
        return new UInt128(BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]));
    }

    /// <summary><see cref="KeyOf(ReadOnlySpan{byte})"/> of a text that is held as characters.</summary>
    public static UInt128 KeyOf(ReadOnlySpan<char> text)
    {
        int        most   = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]?    rented = null;
        Span<byte> utf8   = most <= 1024 ? stackalloc byte[1024] : rented = LargeArrayPool<byte>.Shared.Rent(most);
        try
        {
            // An unpaired surrogate is written as U+FFFD, which is what bytes that are no UTF-8 decode to.
            int        written = Encoding.UTF8.GetBytes(text, utf8);
            Span<byte> hash    = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(utf8[..written], hash);
            return new UInt128(BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]));
        }
        finally
        {
            if (rented is not null) LargeArrayPool<byte>.Shared.Return(rented);
        }
    }

    // ── Told at the door ──────────────────────────────────────────────────────────────

    /// <summary>
    /// An event of <paramref name="template"/> arrived, with the pool index the template was
    /// interned at. All but the first such call of a day for an index is one read of a word. An
    /// index of no pooled text (-1) is not noted: that event is <see cref="NoteUnpooled"/>'s.
    /// </summary>
    /// <param name="eventUtcTicks">
    /// The event's own time; one later than now is noted as now. The first event of a day decides:
    /// one that is dated earlier and comes later that day does not move the time back.
    /// </param>
    public void Note(int poolIndex, string template, long eventUtcTicks)
    {
        if ((uint)poolIndex >= (uint)(_noted.Length << 6)) return;

        ulong bit = 1UL << (poolIndex & 63);
        if ((Volatile.Read(ref _noted[poolIndex >> 6]) & bit) != 0) return;

        Note(KeyOf(template.AsSpan()), eventUtcTicks);
        Interlocked.Or(ref _noted[poolIndex >> 6], bit);
    }

    /// <summary>An event of the template <paramref name="key"/> is of: see <see cref="Note(int, string, long)"/>.</summary>
    public void Note(UInt128 key, long eventUtcTicks) => Note(key, eventUtcTicks, weak: false);

    /// <summary>
    /// An event of <paramref name="template"/> arrived, and the pool does not hold the text. It is
    /// told of as the pool's are, at a cost the events of texts that are no templates cannot run up:
    /// <list type="bullet">
    /// <item>a text told of today is known by a word of its hash and length, with no key made —
    /// two texts that share the word are one to it, which costs the second its note of the day;</item>
    /// <item>a day takes <see cref="WeakADay"/> templates the journal did not hold, and after that
    /// this method does nothing until <see cref="Tick"/> sees the next day.</item>
    /// </list>
    /// </summary>
    public void NoteUnpooled(string template, long eventUtcTicks)
    {
        if (template.Length == 0 || Volatile.Read(ref _weakLeft) <= 0) return;

        ulong     word = ((ulong)(uint)template.Length << 32) | (uint)template.GetHashCode();   // never 0: the length is not
        ref ulong slot = ref _recent[(int)(word & (RecentSlots - 1))];
        if (Volatile.Read(ref slot) == word) return;

        Note(KeyOf(template.AsSpan()), eventUtcTicks, weak: true);
        Volatile.Write(ref slot, word);
    }

    private void Note(UInt128 key, long eventUtcTicks, bool weak)
    {
        long now  = _clock.GetUtcNow().UtcTicks;
        long seen = Math.Min(eventUtcTicks, now);
        int  day  = DayOf(now);
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                bool stays = entry.Weak && weak;   // told of by the pool once, a template is no longer weak
                if (seen >= entry.FirstSeenTicks && day == entry.LastToldDay && stays == entry.Weak) return;
                _entries[key] = new Entry(Math.Min(seen, entry.FirstSeenTicks), day, stays);
            }
            else
            {
                if (weak)
                {
                    if (_weakLeft <= 0) return;
                    _weakLeft--;
                }
                if (_entries.Count >= _maxEntries) ForgetLocked();
                _entries[key] = new Entry(seen, day, weak);
            }
            _dirty = true;
        }
    }

    /// <summary>
    /// Gives up an eighth of the templates, at least one: the weak before any other, then the ones
    /// longest not told of, and of those told of on the same day the ones first seen latest.
    /// </summary>
    private void ForgetLocked()
    {
        int forget = Math.Max(1, _entries.Count / 8);
        var order  = new (bool Kept, int Day, long FirstSeen, UInt128 Key)[_entries.Count];
        int n      = 0;
        foreach (var (key, entry) in _entries) order[n++] = (!entry.Weak, entry.LastToldDay, entry.FirstSeenTicks, key);

        Array.Sort(order, static (a, b) =>
        {
            int byKind = a.Kept.CompareTo(b.Kept);
            if (byKind != 0) return byKind;
            int byDay = a.Day.CompareTo(b.Day);
            if (byDay != 0) return byDay;
            int byFirst = b.FirstSeen.CompareTo(a.FirstSeen);
            return byFirst != 0 ? byFirst : a.Key.CompareTo(b.Key);   // the same choice on every run
        });
        for (int i = 0; i < forget; i++) _entries.Remove(order[i].Key);
    }

    // ── Asked by a read ───────────────────────────────────────────────────────────────

    /// <summary>When the template was first seen, as far as the journal was told; false for one it does not hold.</summary>
    public bool TryGetFirstSeen(UInt128 key, out long utcTicks)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                utcTicks = entry.FirstSeenTicks;
                return true;
            }
        }
        utcTicks = 0;
        return false;
    }

    // ── Kept ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The journal's periodic step: a new day lets every template be noted again (so that the day
    /// it was last told of stays true of one that never leaves the pool) and gives the day its share
    /// of weak ones, and what changed is saved.
    /// </summary>
    public void Tick()
    {
        int today = DayOf(_clock.GetUtcNow().UtcTicks);
        if (Volatile.Read(ref _notedDay) != today)
        {
            Volatile.Write(ref _notedDay, today);
            Array.Clear(_noted);
            Array.Clear(_recent);
            lock (_lock) _weakLeft = WeakADay;
        }
        Save();
    }

    /// <summary>
    /// Writes the journal to its file when it has changed since the last write: a new file beside
    /// the old one, moved over it once whole. A file <see cref="Open"/> could not read is read
    /// first, and nothing is written while it still cannot be. A write that fails is said once, and
    /// is tried again by the next call; no failure to read or write is thrown.
    /// </summary>
    public void Save()
    {
        if (_path is null) return;
        if (_unread)
        {
            if (!TakeFile(merge: true, say: false)) return;
            _unread = false;
        }

        byte[] image;
        lock (_lock)
        {
            if (!_dirty) return;
            image  = ImageLocked();
            _dirty = false;
        }

        string temp = _path + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.None))
            {
                file.Write(image);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            _saveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _dirty = true;
            if (!_saveFailed) _logger?.LogWarning(ex, "The message template journal {Path} could not be written; it is tried again", _path);
            _saveFailed = true;
        }
    }

    private byte[] ImageLocked()
    {
        var image = new byte[HeaderBytes + _entries.Count * EntryBytes + CrcBytes];
        var span  = image.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], Version);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], _trackedSinceTicks);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], _entries.Count);

        int at = HeaderBytes;
        foreach (var (key, entry) in _entries)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span[at..], (ulong)(key >> 64));
            BinaryPrimitives.WriteUInt64LittleEndian(span[(at + 8)..], (ulong)key);
            BinaryPrimitives.WriteInt64LittleEndian(span[(at + 16)..], entry.FirstSeenTicks);
            BinaryPrimitives.WriteInt32LittleEndian(span[(at + 24)..], entry.LastToldDay);
            BinaryPrimitives.WriteInt32LittleEndian(span[(at + 28)..], entry.Weak ? WeakFlag : 0);
            at += EntryBytes;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(span[at..], Crc32c.Append(0, span[..at]));
        return image;
    }

    /// <summary>Takes a file's bytes; false, and nothing taken, when they are no journal of this version that is whole.</summary>
    /// <param name="merge">
    /// This journal was told of events while the file could not be read: each template keeps the
    /// earlier of its two times and the later of its two days, and the journal tracks since the
    /// earlier of the two starts.
    /// </param>
    private bool TryLoad(ReadOnlySpan<byte> image, bool merge)
    {
        if (image.Length < HeaderBytes + CrcBytes) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(image) != Magic) return false;
        if (BinaryPrimitives.ReadInt32LittleEndian(image[4..]) != Version) return false;

        long since = BinaryPrimitives.ReadInt64LittleEndian(image[8..]);
        int  count = BinaryPrimitives.ReadInt32LittleEndian(image[16..]);
        if (count < 0 || image.Length != HeaderBytes + (long)count * EntryBytes + CrcBytes) return false;
        if ((ulong)since > (ulong)DateTime.MaxValue.Ticks) return false;

        int body = image.Length - CrcBytes;
        if (BinaryPrimitives.ReadUInt32LittleEndian(image[body..]) != Crc32c.Append(0, image[..body])) return false;

        lock (_lock)
        {
            Volatile.Write(ref _trackedSinceTicks, merge ? Math.Min(_trackedSinceTicks, since) : since);
            for (int at = HeaderBytes; at < body; at += EntryBytes)
            {
                var key = new UInt128(
                    BinaryPrimitives.ReadUInt64LittleEndian(image[at..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(image[(at + 8)..]));
                var read = new Entry(
                    BinaryPrimitives.ReadInt64LittleEndian(image[(at + 16)..]),
                    BinaryPrimitives.ReadInt32LittleEndian(image[(at + 24)..]),
                    (BinaryPrimitives.ReadInt32LittleEndian(image[(at + 28)..]) & WeakFlag) != 0);
                _entries[key] = merge && _entries.TryGetValue(key, out var told)
                    ? new Entry(Math.Min(read.FirstSeenTicks, told.FirstSeenTicks), Math.Max(read.LastToldDay, told.LastToldDay), read.Weak && told.Weak)
                    : read;
            }
            if (merge) _dirty = true;   // the file and what was told since are one journal now, and not yet on disk
            // A file of a journal that held more than this one may: the same giving up as at the door.
            while (_entries.Count > _maxEntries) ForgetLocked();
        }
        return true;
    }

    private static int DayOf(long utcTicks) => (int)(utcTicks / TimeSpan.TicksPerDay);
}
