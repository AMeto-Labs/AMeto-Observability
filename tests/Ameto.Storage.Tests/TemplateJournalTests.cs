using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// <see cref="TemplateJournal"/> keeps when a message template was first seen: what it is told, what
/// it answers, what it gives up when it is full, and what of it is on disk after a save.
/// </summary>
public sealed class TemplateJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-tmpljournal-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();

    public TemplateJournalTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private string FilePath => Path.Combine(_dir, TemplateJournal.FileName);

    private TemplateJournal Open(int maxEntries = TemplateJournal.DefaultMaxEntries, int poolSize = 256) =>
        TemplateJournal.Open(_dir, logger: null, maxEntries, poolSize, _clock);

    private long Now => _clock.GetUtcNow().UtcTicks;

    private static UInt128 Key(string template) => TemplateJournal.KeyOf(template.AsSpan());

    private static long? FirstSeen(TemplateJournal journal, string template) =>
        journal.TryGetFirstSeen(Key(template), out long ticks) ? ticks : null;

    // ── Told and asked ────────────────────────────────────────────────────────────────

    [Fact]
    public void A_template_is_first_seen_at_the_earliest_event_the_journal_was_told_of()
    {
        var journal = Open();
        long first = Now - TimeSpan.TicksPerHour;

        Assert.Null(FirstSeen(journal, "order {Id} placed"));
        journal.Note(Key("order {Id} placed"), first);
        Assert.Equal(first, FirstSeen(journal, "order {Id} placed"));
        Assert.Equal(1, journal.Count);

        // A later event moves nothing; an earlier one is the earliest now.
        journal.Note(Key("order {Id} placed"), first + 1);
        Assert.Equal(first, FirstSeen(journal, "order {Id} placed"));
        journal.Note(Key("order {Id} placed"), first - 1);
        Assert.Equal(first - 1, FirstSeen(journal, "order {Id} placed"));

        // Another template is another entry, and a text that differs in one letter is another template.
        Assert.Null(FirstSeen(journal, "order {id} placed"));
        journal.Note(Key("order {id} placed"), first + 5);
        Assert.Equal(first + 5, FirstSeen(journal, "order {id} placed"));
        Assert.Equal(first - 1, FirstSeen(journal, "order {Id} placed"));
        Assert.Equal(2, journal.Count);
    }

    [Fact]
    public void An_event_dated_after_now_is_seen_now()
    {
        var journal = Open();
        journal.Note(Key("clock ahead"), Now + TimeSpan.TicksPerDay);
        Assert.Equal(Now, FirstSeen(journal, "clock ahead"));

        // Exactly now is now, and a tick before it is itself.
        journal.Note(Key("on time"), Now);
        Assert.Equal(Now, FirstSeen(journal, "on time"));
        journal.Note(Key("a tick ago"), Now - 1);
        Assert.Equal(Now - 1, FirstSeen(journal, "a tick ago"));
    }

    [Fact]
    public void A_pooled_template_is_noted_once_a_day()
    {
        var journal = Open();
        long first = Now - 100;

        journal.Note(7, "payment {Id} taken", first);
        Assert.Equal(first, FirstSeen(journal, "payment {Id} taken"));

        // The same index again today is not a note: not even an earlier event is looked at.
        journal.Note(7, "payment {Id} taken", first - 50);
        Assert.Equal(first, FirstSeen(journal, "payment {Id} taken"));
        // Another index is another template's bit.
        journal.Note(8, "payment {Id} refused", first - 50);
        Assert.Equal(first - 50, FirstSeen(journal, "payment {Id} refused"));

        // A step on the same day changes nothing of that…
        journal.Tick();
        journal.Note(7, "payment {Id} taken", first - 50);
        Assert.Equal(first, FirstSeen(journal, "payment {Id} taken"));

        // …and the first step of the next day lets every template be noted again.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        journal.Note(7, "payment {Id} taken", first - 50);
        Assert.Equal(first - 50, FirstSeen(journal, "payment {Id} taken"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(256)]
    [InlineData(int.MaxValue)]
    public void An_index_of_no_pooled_text_is_not_noted(int index)
    {
        var journal = Open(poolSize: 256);
        journal.Note(index, "a text of its event alone", Now);

        Assert.Equal(0, journal.Count);
        Assert.Null(FirstSeen(journal, "a text of its event alone"));
    }

    [Fact]
    public void Every_index_of_the_pool_has_a_bit_of_its_own()
    {
        var journal = Open(poolSize: 256);
        for (int i = 0; i < 256; i++) journal.Note(i, "template " + i, Now - i);

        Assert.Equal(256, journal.Count);
        for (int i = 0; i < 256; i++) Assert.Equal(Now - i, FirstSeen(journal, "template " + i));
    }

    // ── The key ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("order {Id} placed")]
    [InlineData("оплата {Id} принята")]
    [InlineData("payment 🙂 {Id}")]
    public void A_template_has_one_key_as_bytes_and_as_characters(string template)
    {
        Assert.Equal(Key(template), TemplateJournal.KeyOf(Encoding.UTF8.GetBytes(template)));
    }

    [Fact]
    public void A_text_longer_than_the_stack_takes_has_the_key_of_its_bytes()
    {
        string template = new string('ж', 5000) + " {Id}";
        Assert.Equal(TemplateJournal.KeyOf(Encoding.UTF8.GetBytes(template)), Key(template));
        Assert.NotEqual(Key(new string('ж', 5000) + " {id}"), Key(template));
    }

    [Fact]
    public void Bytes_that_are_no_UTF8_have_the_key_of_the_text_they_read_as()
    {
        byte[] bytes = [(byte)'a', 0xff, (byte)'b'];
        Assert.Equal(Key("a\uFFFDb"), TemplateJournal.KeyOf(bytes));
        // And half a character, held as characters, is written as the same mark.
        Assert.Equal(Key("a\uFFFDb"), Key("a\uD83Db"));
        Assert.NotEqual(Key("ab"), TemplateJournal.KeyOf(bytes));
    }

    [Fact]
    public void Two_templates_have_two_keys()
    {
        var keys = new HashSet<UInt128>();
        for (int i = 0; i < 10_000; i++) Assert.True(keys.Add(Key("template " + i)));
        Assert.NotEqual(Key("a"), Key("A"));
        Assert.NotEqual(Key(""), Key(" "));
        // The key is of the text alone: the same on any run, on any machine.
        Assert.Equal(UInt128.Parse("6984907259538890987360774205236409276"), Key("order {Id} placed"));
    }

    // ── On disk ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_new_journal_tracks_from_now_and_its_first_save_says_so()
    {
        var journal = Open();
        Assert.Equal(_clock.GetUtcNow(), journal.TrackedSince);
        Assert.False(File.Exists(FilePath));

        journal.Save();
        Assert.True(File.Exists(FilePath));
        Assert.False(File.Exists(FilePath + ".tmp"));

        // Opened a week later, it has tracked since the day it was made.
        var since = journal.TrackedSince;
        _clock.Advance(TimeSpan.FromDays(7));
        var again = Open();
        Assert.Equal(since, again.TrackedSince);
        Assert.Equal(0, again.Count);
    }

    [Fact]
    public void What_was_told_is_there_after_a_save_and_an_open()
    {
        var journal = Open();
        for (int i = 0; i < 300; i++) journal.Note(Key("template " + i), Now - i * 1000L);
        journal.Save();

        _clock.Advance(TimeSpan.FromDays(3));
        var again = Open();
        Assert.Equal(300, again.Count);
        Assert.Equal(journal.TrackedSince, again.TrackedSince);
        for (int i = 0; i < 300; i++)
            Assert.Equal(FirstSeen(journal, "template " + i), FirstSeen(again, "template " + i));
        Assert.Null(FirstSeen(again, "template 300"));
    }

    [Fact]
    public void A_save_writes_only_what_changed()
    {
        var journal = Open();
        journal.Note(Key("a"), Now);
        journal.Save();
        byte[] saved = File.ReadAllBytes(FilePath);

        // Nothing new: the file is not written — one that is gone stays gone.
        File.Delete(FilePath);
        journal.Save();
        journal.Tick();
        Assert.False(File.Exists(FilePath));

        // A note of the same day that moves nothing is nothing new either.
        journal.Note(Key("a"), Now);
        journal.Save();
        Assert.False(File.Exists(FilePath));

        // An earlier event is, a new template is, and so is the first note of another day.
        journal.Note(Key("a"), Now - 1);
        journal.Save();
        Assert.NotEqual(saved, File.ReadAllBytes(FilePath));

        File.Delete(FilePath);
        journal.Note(Key("b"), Now);
        journal.Save();
        Assert.True(File.Exists(FilePath));

        File.Delete(FilePath);
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Note(Key("b"), Now);
        journal.Save();
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void The_periodic_step_saves()
    {
        var journal = Open();
        journal.Note(Key("a"), Now);
        journal.Tick();

        Assert.Equal(Now, FirstSeen(Open(), "a"));
    }

    public static TheoryData<string> Damage => new()
    {
        "empty", "short", "magic", "version", "count", "length", "a bit of an entry", "the check", "since",
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public void A_file_that_does_not_read_is_set_aside_and_the_journal_starts_over(string damage)
    {
        var journal = Open();
        for (int i = 0; i < 5; i++) journal.Note(Key("template " + i), Now - i);
        journal.Save();
        byte[] image = File.ReadAllBytes(FilePath);
        Assert.Equal(24 + 5 * 32 + 4, image.Length);

        byte[] broken = damage switch
        {
            "empty"   => [],
            "short"   => image[..27],
            "magic"   => With(image, 0, b => (byte)(b ^ 1)),
            "version" => WithCheck(With(image, 4, static _ => 2)),
            "count"   => WithCheck(With(image, 16, static _ => 4)),
            "length"  => [.. image, 0],
            "a bit of an entry" => With(image, 24 + 40, static b => (byte)(b ^ 0x10)),
            "the check" => With(image, image.Length - 1, static b => (byte)(b ^ 0x80)),
            "since"   => WithCheck(With(image, 15, static _ => 0x80)),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        File.WriteAllBytes(FilePath, broken);

        _clock.Advance(TimeSpan.FromDays(2));
        var again = Open();
        Assert.Equal(0, again.Count);
        Assert.Equal(_clock.GetUtcNow(), again.TrackedSince);
        Assert.Equal(broken, File.ReadAllBytes(FilePath + ".corrupt"));
        Assert.False(File.Exists(FilePath));

        // The next save puts a journal that reads in its place.
        again.Save();
        Assert.Equal(_clock.GetUtcNow(), Open().TrackedSince);
    }

    private static byte[] With(byte[] image, int at, Func<byte, byte> change)
    {
        byte[] copy = [.. image];
        copy[at] = change(copy[at]);
        return copy;
    }

    /// <summary>The image with its check made right again: what is wrong with it is what the test changed, and nothing else.</summary>
    private static byte[] WithCheck(byte[] image)
    {
        byte[] copy = [.. image];
        int body = copy.Length - 4;
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(body), Crc32c.Append(0, copy.AsSpan(0, body)));
        return copy;
    }

    [Fact]
    public void An_image_with_its_check_made_right_and_nothing_changed_reads()
    {
        // The helper the damage cases lean on changes nothing by itself.
        var journal = Open();
        journal.Note(Key("a"), Now - 9);
        journal.Save();
        File.WriteAllBytes(FilePath, WithCheck(File.ReadAllBytes(FilePath)));

        Assert.Equal(Now - 9, FirstSeen(Open(), "a"));
    }

    [Fact]
    public void A_save_that_cannot_write_is_tried_again_and_throws_nothing()
    {
        var journal = Open();
        journal.Note(Key("a"), Now - 3);

        // The place of the new file is taken by a directory: the write fails.
        Directory.CreateDirectory(FilePath + ".tmp");
        journal.Save();
        journal.Tick();
        Assert.False(File.Exists(FilePath));

        Directory.Delete(FilePath + ".tmp");
        journal.Save();
        Assert.Equal(Now - 3, FirstSeen(Open(), "a"));
    }

    [Fact]
    public void A_journal_kept_in_memory_writes_no_file()
    {
        var journal = TemplateJournal.InMemory(clock: _clock);
        journal.Note(Key("a"), Now);
        journal.Save();
        journal.Tick();

        Assert.Equal(Now, FirstSeen(journal, "a"));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    // ── Full ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_full_journal_gives_up_the_templates_longest_not_seen()
    {
        var journal = Open(maxEntries: 16);
        Assert.Equal(16, journal.MaxEntries);

        // Day one: eight templates. Day two: four of them again, and eight more.
        long dayOne = Now;
        for (int i = 0; i < 8; i++) journal.Note(Key("old " + i), dayOne - i);
        _clock.Advance(TimeSpan.FromDays(1));
        for (int i = 0; i < 4; i++) journal.Note(Key("old " + i), Now);
        for (int i = 0; i < 8; i++) journal.Note(Key("new " + i), Now - i);
        Assert.Equal(16, journal.Count);

        // The seventeenth makes room: an eighth of sixteen, the two of day one first seen latest.
        journal.Note(Key("one more"), Now);
        Assert.Equal(15, journal.Count);
        Assert.Null(FirstSeen(journal, "old 4"));
        Assert.Null(FirstSeen(journal, "old 5"));
        Assert.NotNull(FirstSeen(journal, "old 6"));
        Assert.NotNull(FirstSeen(journal, "old 7"));
        Assert.Equal(Now, FirstSeen(journal, "one more"));

        // What stayed kept the day it was first seen, a day before.
        for (int i = 0; i < 4; i++) Assert.Equal(dayOne - i, FirstSeen(journal, "old " + i));
        for (int i = 0; i < 8; i++) Assert.Equal(Now - i, FirstSeen(journal, "new " + i));
    }

    [Fact]
    public void Of_templates_last_seen_on_one_day_the_latest_first_seen_go_first()
    {
        var journal = Open(maxEntries: 8);
        for (int i = 0; i < 8; i++) journal.Note(Key("template " + i), Now - i);

        // One is given up for the ninth — an eighth of eight: the one first seen last.
        journal.Note(Key("ninth"), Now - 100);
        Assert.Equal(8, journal.Count);
        Assert.Null(FirstSeen(journal, "template 0"));
        for (int i = 1; i < 8; i++) Assert.Equal(Now - i, FirstSeen(journal, "template " + i));
        Assert.Equal(Now - 100, FirstSeen(journal, "ninth"));
    }

    [Fact]
    public void A_journal_of_one_keeps_the_last_it_was_told_of()
    {
        var journal = Open(maxEntries: 1);
        journal.Note(Key("a"), Now - 2);
        journal.Note(Key("b"), Now - 1);

        Assert.Equal(1, journal.Count);
        Assert.Null(FirstSeen(journal, "a"));
        Assert.Equal(Now - 1, FirstSeen(journal, "b"));
    }

    [Fact]
    public void A_file_of_more_templates_than_a_journal_holds_is_read_down_to_what_it_holds()
    {
        var large = Open(maxEntries: 64);
        for (int i = 0; i < 40; i++) large.Note(Key("template " + i), Now - i);
        large.Save();

        // An eighth at a time: 40, 35, 31, 28, 25, 22, 20, 18, 16.
        var small = Open(maxEntries: 16);
        Assert.Equal(16, small.Count);
        // The ones kept are the ones first seen earliest: all were last told of on one day.
        for (int i = 40 - small.Count; i < 40; i++) Assert.Equal(Now - i, FirstSeen(small, "template " + i));
    }

    [Fact]
    public void A_journal_must_hold_one_template_and_have_one_index()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Open(maxEntries: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Open(poolSize: 0));
    }

    // ── Templates the pool does not hold ──────────────────────────────────────────

    [Fact]
    public void A_template_the_pool_does_not_hold_is_told_of_by_its_text()
    {
        var  journal = Open();
        long first   = Now - 10;
        journal.NoteUnpooled("ledger {Id} corrupt", first);
        journal.NoteUnpooled("", Now);

        Assert.Equal(1, journal.Count);
        Assert.Equal(first, FirstSeen(journal, "ledger {Id} corrupt"));

        // Told of today, it is known by a word of its text: no key is made and nothing moves, an
        // earlier time included — as with a pooled template's bit.
        journal.NoteUnpooled("ledger {Id} corrupt", first - 99);
        Assert.Equal(first, FirstSeen(journal, "ledger {Id} corrupt"));

        // The next day it is told of again, and the earlier of its times is kept.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        journal.NoteUnpooled("ledger {Id} corrupt", first - 99);
        Assert.Equal(first - 99, FirstSeen(journal, "ledger {Id} corrupt"));
    }

    [Fact]
    public void A_day_takes_a_share_of_new_templates_the_pool_does_not_hold_and_no_more()
    {
        var journal = Open(maxEntries: 64);
        Assert.Equal(4, journal.WeakADay);
        Assert.Equal(1, Open(maxEntries: 8).WeakADay);
        Assert.Equal(TemplateJournal.DefaultMaxEntries / 16, Open().WeakADay);

        long dayOne = Now;
        for (int i = 0; i < 6; i++) journal.NoteUnpooled("text " + i, dayOne - i);
        Assert.Equal(4, journal.Count);
        for (int i = 0; i < 4; i++) Assert.Equal(dayOne - i, FirstSeen(journal, "text " + i));
        Assert.Null(FirstSeen(journal, "text 4"));
        Assert.Null(FirstSeen(journal, "text 5"));

        // The share is of this road alone: what the pool holds is told of as ever.
        journal.Note(Key("pooled"), dayOne);
        journal.Note(7, "pooled by its index", dayOne);
        Assert.Equal(6, journal.Count);

        // The next day has a share of its own.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        for (int i = 4; i < 10; i++) journal.NoteUnpooled("text " + i, Now - i);
        Assert.Equal(10, journal.Count);
        for (int i = 4; i < 8; i++) Assert.Equal(Now - i, FirstSeen(journal, "text " + i));
        Assert.Null(FirstSeen(journal, "text 8"));
    }

    [Fact]
    public void Once_the_days_share_is_taken_no_text_the_pool_does_not_hold_is_looked_at()
    {
        var  journal = Open(maxEntries: 16);   // a share of one
        long first   = Now - 5;
        journal.NoteUnpooled("held", first);
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();

        // Today's one goes to a new text; the one the journal holds is then not told of again today.
        journal.NoteUnpooled("takes the share", Now);
        journal.NoteUnpooled("held", first - 50);
        Assert.Equal(first, FirstSeen(journal, "held"));

        // A day with its share left tells of it: the earlier time is taken.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        journal.NoteUnpooled("held", first - 50);
        Assert.Equal(first - 50, FirstSeen(journal, "held"));
    }

    [Fact]
    public void A_template_the_journal_holds_takes_nothing_of_the_days_share()
    {
        var journal = Open(maxEntries: 32);   // a share of two
        journal.Note(Key("held"), Now - 9);

        journal.NoteUnpooled("held", Now - 20);
        journal.NoteUnpooled("first new", Now);
        journal.NoteUnpooled("second new", Now);
        Assert.Equal(3, journal.Count);
        Assert.Equal(Now - 20, FirstSeen(journal, "held"));
    }

    [Fact]
    public void A_full_journal_gives_up_the_templates_the_pool_never_held_before_any_other()
    {
        var journal = Open(maxEntries: 32);   // a share of two a day; a full one gives up four

        // Day one: twenty-eight the pool holds. Days two and three: two each that it does not.
        for (int i = 0; i < 28; i++) journal.Note(Key("pooled " + i), Now - i);
        for (int day = 0; day < 2; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            journal.Tick();
            journal.NoteUnpooled($"unpooled {day} a", Now);
            journal.NoteUnpooled($"unpooled {day} b", Now);
        }
        Assert.Equal(32, journal.Count);

        // The four go, though each was told of after every one of the twenty-eight.
        journal.Note(Key("one more"), Now);
        Assert.Equal(29, journal.Count);
        for (int day = 0; day < 2; day++)
        {
            Assert.Null(FirstSeen(journal, $"unpooled {day} a"));
            Assert.Null(FirstSeen(journal, $"unpooled {day} b"));
        }
        for (int i = 0; i < 28; i++) Assert.NotNull(FirstSeen(journal, "pooled " + i));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_template_the_pool_came_to_hold_is_kept_as_any_other(bool reopened)
    {
        var journal = Open(maxEntries: 8);   // a share of one a day; a full one gives up one

        // Day one: a first sight the pool turned away, and a second it took.
        long first = Now - 5;
        journal.NoteUnpooled("came again", first);
        journal.Note(3, "came again", Now - 1);
        Assert.Equal(first, FirstSeen(journal, "came again"));

        // Day two: one the pool never held, and six it holds.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        journal.NoteUnpooled("came once", Now);
        for (int i = 0; i < 6; i++) journal.Note(Key("pooled " + i), Now - i);
        Assert.Equal(8, journal.Count);

        if (reopened)
        {
            // Which of them the pool never held is in the file.
            journal.Save();
            journal = Open(maxEntries: 8);
            Assert.Equal(8, journal.Count);
        }

        // The ninth takes the place of the one that came once, not of the one told of a day earlier.
        journal.Note(Key("ninth"), Now);
        Assert.Null(FirstSeen(journal, "came once"));
        Assert.Equal(first, FirstSeen(journal, "came again"));

        // With none left that the pool never held, the one longest not told of goes.
        journal.Note(Key("tenth"), Now);
        Assert.Null(FirstSeen(journal, "came again"));
        Assert.Equal(8, journal.Count);
    }

    [Fact]
    public void A_template_the_pool_holds_is_kept_as_any_other_when_it_is_also_told_of_by_its_text()
    {
        var journal = Open(maxEntries: 8);   // a share of one a day; a full one gives up one

        // Day one: seven the pool holds.
        for (int i = 0; i < 7; i++) journal.Note(Key("pooled " + i), Now - i);

        // Day two: one the pool holds for one service and turned away for another, whose event is the earlier.
        _clock.Advance(TimeSpan.FromDays(1));
        journal.Tick();
        journal.Note(3, "held for one service", Now - 1);
        journal.NoteUnpooled("held for one service", Now - 40);
        Assert.Equal(8, journal.Count);
        Assert.Equal(Now - 40, FirstSeen(journal, "held for one service"));

        // The ninth takes the place of one of day one's: the template told of last is not the first to go.
        journal.Note(Key("ninth"), Now);
        Assert.Equal(8, journal.Count);
        Assert.Equal(Now - 40, FirstSeen(journal, "held for one service"));
        Assert.Null(FirstSeen(journal, "pooled 0"));   // of day one's, the one first seen latest
    }

    [Fact]
    public void The_days_share_is_not_passed_when_many_tell_at_once()
    {
        // The share is looked at before the lock, for the cost of it, and again under the lock: of
        // the threads that all saw it free, as many are let in as it has left.
        const int Threads = 8;
        for (int round = 0; round < 300; round++)
        {
            var journal = TemplateJournal.InMemory(maxEntries: 32, clock: _clock);   // a share of two
            using var start = new Barrier(Threads);
            var threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                string text = $"round {round}, text {t}";
                threads[t] = new Thread(() =>
                {
                    start.SignalAndWait();
                    journal.NoteUnpooled(text, 0);
                });
                threads[t].Start();
            }
            foreach (var thread in threads) thread.Join();

            Assert.Equal(2, journal.Count);
        }
    }

    // ── A file that could not be opened ───────────────────────────────────────────

    /// <summary>Whether a file held with no sharing is refused to a reader here; where it is not, nothing can be staged.</summary>
    private bool Refused()
    {
        try { File.ReadAllBytes(FilePath); return false; }
        catch (IOException) { return true; }
    }

    [Fact]
    public void A_file_another_program_holds_is_left_as_it_is_and_read_before_anything_is_saved_over_it()
    {
        var  first = Open();
        long t0    = Now;
        first.Note(Key("kept for weeks"), t0 - 500);
        first.Note(Key("seen by both"), t0 - 300);
        first.Save();
        var    since = first.TrackedSince;
        byte[] image = File.ReadAllBytes(FilePath);

        _clock.Advance(TimeSpan.FromDays(3));
        long t1 = Now;
        TemplateJournal journal;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!Refused()) return;

            journal = Open();
            Assert.Equal(0, journal.Count);
            Assert.Equal(_clock.GetUtcNow(), journal.TrackedSince);

            journal.Note(Key("seen by both"), t1 - 100);
            journal.Note(Key("new while held"), t1 - 50);
            journal.Save();
            journal.Tick();
        }

        // Nothing was written over it or beside it, and it was not set aside.
        Assert.Equal(image, File.ReadAllBytes(FilePath));
        Assert.False(File.Exists(FilePath + ".corrupt"));
        Assert.False(File.Exists(FilePath + ".tmp"));

        // Free again, it is read, and what was told meanwhile is added to it.
        journal.Save();
        foreach (var read in new[] { journal, Open() })
        {
            Assert.Equal(since, read.TrackedSince);
            Assert.Equal(3, read.Count);
            Assert.Equal(t0 - 500, FirstSeen(read, "kept for weeks"));
            Assert.Equal(t0 - 300, FirstSeen(read, "seen by both"));
            Assert.Equal(t1 - 50, FirstSeen(read, "new while held"));
        }
        Assert.False(File.Exists(FilePath + ".corrupt"));
    }

    [Fact]
    public void What_was_told_while_the_file_was_held_keeps_its_earlier_time_and_its_later_day()
    {
        var  first = Open(maxEntries: 8);
        long t0    = Now;
        first.Note(Key("of the file, told of again"), t0 - 10);
        for (int i = 0; i < 6; i++) first.Note(Key("of the file " + i), t0 - 100 - i);
        first.Save();

        _clock.Advance(TimeSpan.FromDays(3));
        TemplateJournal journal;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!Refused()) return;
            journal = Open(maxEntries: 8);
            journal.Note(Key("of the file, told of again"), t0 - 90);   // an event dated before the file's
        }
        journal.Save();
        Assert.Equal(7, journal.Count);
        Assert.Equal(t0 - 90, FirstSeen(journal, "of the file, told of again"));

        // Two more fill the journal and make it give one up: the one told of today is not among
        // the ones longest not seen, as the file alone would have it.
        journal.Note(Key("eighth"), Now);
        journal.Note(Key("ninth"), Now);
        Assert.Equal(8, journal.Count);
        Assert.Equal(t0 - 90, FirstSeen(journal, "of the file, told of again"));
        Assert.Null(FirstSeen(journal, "of the file 0"));   // of the six of three days ago, the one first seen latest
    }

    [Fact]
    public void A_file_that_could_not_be_opened_and_is_no_journal_is_set_aside_at_the_next_save()
    {
        byte[] noJournal = [1, 2, 3];
        File.WriteAllBytes(FilePath, noJournal);

        TemplateJournal journal;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!Refused()) return;
            journal = Open();
            journal.Note(Key("a"), Now - 4);
            journal.Save();
        }
        Assert.False(File.Exists(FilePath + ".corrupt"));
        Assert.Equal(noJournal, File.ReadAllBytes(FilePath));

        journal.Save();
        Assert.Equal(noJournal, File.ReadAllBytes(FilePath + ".corrupt"));
        var read = Open();
        Assert.Equal(Now - 4, FirstSeen(read, "a"));
        Assert.Equal(journal.TrackedSince, read.TrackedSince);
    }

    [Fact]
    public void A_file_that_is_gone_by_the_next_save_is_no_longer_waited_for()
    {
        File.WriteAllBytes(FilePath, [1, 2, 3]);
        TemplateJournal journal;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!Refused()) return;
            journal = Open();
        }
        File.Delete(FilePath);

        journal.Note(Key("a"), Now - 4);
        journal.Save();
        Assert.Equal(Now - 4, FirstSeen(Open(), "a"));
        Assert.False(File.Exists(FilePath + ".corrupt"));
    }

    [Fact]
    public void A_file_larger_than_any_journal_is_set_aside_unread()
    {
        using (var large = new FileStream(FilePath, FileMode.Create, FileAccess.Write))
            large.SetLength(TemplateJournal.MaxFileBytes + 1);

        var journal = Open();
        Assert.Equal(0, journal.Count);
        Assert.Equal(_clock.GetUtcNow(), journal.TrackedSince);
        Assert.False(File.Exists(FilePath));
        Assert.Equal(TemplateJournal.MaxFileBytes + 1, new FileInfo(FilePath + ".corrupt").Length);

        journal.Note(Key("a"), Now);
        journal.Save();
        Assert.Equal(Now, FirstSeen(Open(), "a"));
    }

    /// <summary>A journal's file of <paramref name="count"/> entries, every one of the template with the key 0, with its check right.</summary>
    private byte[] ImageOf(int count)
    {
        byte[] image = new byte[24 + (long)count * 32 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(image, TemplateJournal.Magic);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(4), TemplateJournal.Version);
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(8), Now - 1);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(16), count);
        int body = image.Length - 4;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(body), Crc32c.Append(0, image.AsSpan(0, body)));
        return image;
    }

    [Fact]
    public void A_journal_larger_than_any_is_set_aside_unread_though_every_byte_of_it_is_in_order()
    {
        // The largest file that is read, and that it reads: what turns the next one away is its size alone.
        int most = TemplateJournal.DefaultMaxEntries * 16;
        byte[] largest = ImageOf(most);
        Assert.Equal(TemplateJournal.MaxFileBytes, largest.Length);
        File.WriteAllBytes(FilePath, largest);
        var read = Open();
        Assert.Equal(1, read.Count);
        Assert.Equal(new DateTimeOffset(Now - 1, TimeSpan.Zero), read.TrackedSince);
        Assert.False(File.Exists(FilePath + ".corrupt"));

        // One entry more.
        byte[] larger = ImageOf(most + 1);
        File.WriteAllBytes(FilePath, larger);
        var journal = Open();
        Assert.Equal(0, journal.Count);
        Assert.Equal(_clock.GetUtcNow(), journal.TrackedSince);
        Assert.False(File.Exists(FilePath));
        Assert.Equal(larger.Length, new FileInfo(FilePath + ".corrupt").Length);
    }

    [Fact]
    public void What_reading_the_held_file_changed_is_saved_though_nothing_was_told_since()
    {
        // A file whose journal began later than this one does: its clock was ahead, and has been set back since.
        var first = Open();
        first.Note(Key("of the file"), Now - 7);
        first.Save();
        byte[] image = File.ReadAllBytes(FilePath);
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(8), Now + TimeSpan.TicksPerHour);
        File.WriteAllBytes(FilePath, WithCheck(image));

        TemplateJournal journal;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!Refused()) return;
            journal = Open();
        }

        // Told of nothing, it is still another journal than the file: it tracks since the earlier of the two starts.
        journal.Save();
        foreach (var read in new[] { journal, Open() })
        {
            Assert.Equal(_clock.GetUtcNow(), read.TrackedSince);
            Assert.Equal(Now - 7, FirstSeen(read, "of the file"));
        }
    }

    // ── In the engine ─────────────────────────────────────────────────────────────────

    private StorageEngine NewEngine(TimeSpan? maxAge = null)
    {
        var opts = new ServerOptions
        {
            DataDirectory = _dir,
            NodeId        = new NodeId(0),
            HotTier       = new HotTierOptions { MaxAge = maxAge ?? TimeSpan.FromMinutes(5) },
        };
        return new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
    }

    [Fact]
    public async Task The_engine_opens_the_journal_of_its_directory_and_saves_it_as_it_closes()
    {
        var key = Key("seen by the first run");
        DateTimeOffset since;
        long seen = DateTimeOffset.UtcNow.UtcTicks - TimeSpan.TicksPerMinute;

        await using (var first = NewEngine())
        {
            await first.CatalogLoaded;
            since = first.Templates.TrackedSince;
            Assert.InRange(since, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
            // One index for each text the pool holds: none it gives out is past the bits.
            first.Templates.Note(first.TemplatePool.MaxPoolSize - 1, "seen by the first run", seen);
            Assert.False(File.Exists(FilePath));
        }
        Assert.True(File.Exists(FilePath));

        await using var second = NewEngine();
        await second.CatalogLoaded;
        Assert.Equal(since, second.Templates.TrackedSince);
        Assert.True(second.Templates.TryGetFirstSeen(key, out long again));
        Assert.Equal(seen, again);
    }

    [Fact]
    public async Task The_engine_saves_the_journal_as_often_as_it_looks_at_the_age_of_its_hot_tier()
    {
        await using var engine = NewEngine(maxAge: TimeSpan.FromMilliseconds(50));
        await engine.CatalogLoaded;
        engine.Templates.Note(Key("seen while running"), DateTimeOffset.UtcNow.UtcTicks);

        // A tick before the note saves a journal of nothing, so the file alone says little: the one
        // that holds the note is the one waited for.
        var  patience = DateTime.UtcNow.AddSeconds(60);
        bool saved    = false;
        while (!saved && DateTime.UtcNow < patience)
        {
            await Task.Delay(20);
            // The file is put in place whole: what is there reads, while the engine goes on.
            saved = File.Exists(FilePath) && TemplateJournal.Open(_dir).TryGetFirstSeen(Key("seen while running"), out _);
        }
        Assert.True(saved, "the note was not saved by the age loop");
        Assert.False(File.Exists(FilePath + ".corrupt"));
    }

    private static readonly byte[] NoProperties = [0x80];   // an empty map

    [Fact]
    public async Task A_replay_tells_the_journal_of_the_events_its_log_holds()
    {
        // A log a stop left behind, and no journal: what the journal was told of these events went with the stop.
        var    node   = new NodeId(0);
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string log = Path.Combine(walDir, $"{node.Value}-9000.wal");
        long   t   = DateTimeOffset.UtcNow.UtcTicks - TimeSpan.TicksPerHour;
        using (var wal = WriteAheadLog.Open(log, node, new SegmentId(9000), 16 << 20))
        {
            Assert.True(wal.Append(t + 30, LogLevel.Information, 0, "of a row {n}", NoProperties));
            Assert.True(wal.Append(t + 10, LogLevel.Information, 0, "of a row {n}", NoProperties));
            Assert.True(wal.Append(t + 20, LogLevel.Information, 0, "of a row {n}", NoProperties));
            Assert.True(wal.Append(t + 40, LogLevel.Warning, 1, "of another row", NoProperties));
            Assert.True(wal.Append(t + 7, LogLevel.Information, -1, "with its own text {n}", NoProperties));
            Assert.True(wal.Append(t + 5, LogLevel.Information, -1, "with its own text {n}", NoProperties));
        }

        await using var engine = NewEngine();
        await engine.CatalogLoaded;
        Assert.True(SpinWait.SpinUntil(() => engine.SpillFilesPending == 0 && !File.Exists(log), TimeSpan.FromSeconds(120)),
                    "timed out waiting for the log to be written to segments");

        // A row's earliest event, wherever in the log it is; an entry's own text as the door told of it.
        Assert.True(engine.Templates.TryGetFirstSeen(Key("of a row {n}"), out long row));
        Assert.Equal(t + 10, row);
        Assert.True(engine.Templates.TryGetFirstSeen(Key("of another row"), out long other));
        Assert.Equal(t + 40, other);
        Assert.True(engine.Templates.TryGetFirstSeen(Key("with its own text {n}"), out long own));
        Assert.Equal(t + 7, own);
        Assert.Equal(3, engine.Templates.Count);
    }

    // ── Told by many at once ──────────────────────────────────────────────────────────

    [Fact]
    public void Notes_from_many_threads_are_all_kept()
    {
        var journal = Open(poolSize: 4096);
        long now = Now;

        Parallel.For(0, 8, thread =>
        {
            for (int i = 0; i < 4096; i++) journal.Note(i, "template " + i, now - (thread + 1) * 10 - i);
        });

        Assert.Equal(4096, journal.Count);
        // Each index was noted by whichever thread came first, and is one of the eight it could be.
        for (int i = 0; i < 4096; i++)
        {
            long seen = FirstSeen(journal, "template " + i)!.Value;
            Assert.InRange(seen, now - 80 - i, now - 10 - i);
        }
    }

    [Fact]
    public async Task Notes_made_while_the_journal_is_saved_are_all_in_its_file_after_the_last_save()
    {
        var  journal = Open(maxEntries: 8192, poolSize: 4096);
        long now     = Now;

        using var stop = new CancellationTokenSource();
        var saver = Task.Run(() => { while (!stop.IsCancellationRequested) journal.Tick(); });
        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 4096; i++)
            {
                journal.Note(i, "template " + i, now - i);
                journal.NoteUnpooled("text " + (i & 255), now - i);
            }
        });
        stop.Cancel();
        await saver;
        journal.Save();

        var read = Open(maxEntries: 8192, poolSize: 4096);
        Assert.Equal(4096 + 256, journal.Count);
        Assert.Equal(journal.Count, read.Count);
        for (int i = 0; i < 4096; i++) Assert.Equal(now - i, FirstSeen(read, "template " + i));
        // A text's first note is one of the sixteen events of it a thread had.
        for (int i = 0; i < 256; i++) Assert.InRange(FirstSeen(read, "text " + i)!.Value, now - i - 3840, now - i);
        Assert.False(File.Exists(FilePath + ".corrupt"));
    }
}
