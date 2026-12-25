using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── Segment-id allocator ──────────────────────────────────────────────────
    //
    // The three entry points below are the ONLY code allowed to read or write
    // _nextSegmentId. They exist because the field had four writers on three thread models —
    // startup recovery, the flush swap, the merge planner and the replication import — and
    // only the middle two were synchronised with each other. See ImportSegment.
    //
    // internal, not private, so SegmentIdAllocatorTests can put them under contention directly.
    // Driving the race through ImportSegment does not reproduce it: that path opens and reads a
    // segment file before it touches the counter, which is thousands of times longer than the
    // read-modify-write it has to land inside, so an end-to-end test passes with or without the
    // lock. The property is real regardless of whether a test can hit it by luck, so it is
    // asserted where it can be hit on purpose.

    /// <summary>Reserves ONE id — the merge path's unit.</summary>
    internal ulong AllocateSegmentId()
    {
        lock (_segIdLock) return _nextSegmentId++;
    }

    /// <summary>
    /// Reserves a whole level block and returns its first id — the flush path's unit, since a
    /// tier writes one segment per level at <c>first + (byte)level</c>.
    /// </summary>
    internal ulong AllocateSegmentIdBlock()
    {
        lock (_segIdLock)
        {
            ulong first = _nextSegmentId;
            _nextSegmentId += LevelSegmentSlots;
            return first;
        }
    }

    /// <summary>
    /// Raises the allocator to at least <paramref name="floor"/>, for the callers that learn an id
    /// is spent from somewhere other than the allocator — a file name on disk, a WAL's reserved
    /// block, a segment received from a peer. Monotonic: it can only ever move forward, so a
    /// caller arriving with stale information cannot hand out an id twice.
    ///
    /// <para>Never past <see cref="MaxAllocatorFloor"/> (round-4 L12): such a floor is refused, and
    /// the first refusal logged. Every caller checked the id it came from against the last usable
    /// block id, but not what the raise did next: a WAL at <c>long.MaxValue − 2</c> raised the floor
    /// past that bound, the live WAL was named after a block past it, and the next start left that
    /// log alone — after a crash, its events were in no segment (the review's probe: 1 of 101 served).
    /// Below the ceiling the allocator would need 2^32 more ids to reach the bound: one a flush, no
    /// store gets there. An id that high was not handed out by this allocator — a copied or edited
    /// file, or another system's segment — and nothing it names can be handed out again before then.</para>
    /// </summary>
    internal void AdvanceSegmentIdFloor(ulong floor)
    {
        if (floor > MaxAllocatorFloor)
        {
            RefuseSegmentIdFloor(floor);
            return;
        }
        lock (_segIdLock)
        {
            if (floor > _nextSegmentId) _nextSegmentId = floor;
        }
    }

    /// <summary>
    /// The highest floor <see cref="AdvanceSegmentIdFloor"/> takes: <see cref="MaxUsableBlockId"/>
    /// less 2^32 ids, so that every block the allocator hands out after it is one a replay reads back.
    /// </summary>
    internal const ulong MaxAllocatorFloor = MaxUsableBlockId - (1UL << 32);

    private int _segmentIdFloorRefused;

    /// <summary>Says, once per engine, that a floor past <see cref="MaxAllocatorFloor"/> was refused.</summary>
    private void RefuseSegmentIdFloor(ulong floor)
    {
        if (Interlocked.Exchange(ref _segmentIdFloorRefused, 1) != 0) return;
        try
        {
            _logger.LogError(
                "A segment id floor of {Floor} — from a segment file's name, a log's header or a replicated segment — is past " +
                "the highest the id allocator is raised to ({Ceiling}): the allocator stays where it is. Raised there, the blocks " +
                "it handed out next would pass the last block id a log is replayed from, and their events would be lost to the " +
                "first crash. Ids grow by one block per flush, so no store reaches this; the id was not handed out here — a " +
                "copied or edited file, or another system's segment. Logged once",
                floor, MaxAllocatorFloor);
        }
        catch (Exception) { /* the line is lost; the allocator is unchanged either way */ }
    }

    /// <summary>Test seam: the id the allocator hands out next.</summary>
    internal ulong NextSegmentIdForTest { get { lock (_segIdLock) return _nextSegmentId; } }

    /// <summary>
    /// Claims <paramref name="id"/> for a segment that arrived carrying THIS node's own NodeId,
    /// i.e. from a peer misconfigured with our identity — the one case
    /// <see cref="SegmentKey"/> cannot separate. Answers false when the allocator has already
    /// handed that id out or passed it, and raises the floor past it when it has not.
    ///
    /// <para>The test and the raise are one critical section because separating them is the
    /// window itself: probe, and a flush swap takes a block containing the id before the raise
    /// lands. Together they give the property the import path claimed from the floor alone and
    /// never had — that the ids this node publishes under and the ids it accepts under its own
    /// NodeId are DISJOINT, forever. The raise closes the future (nothing is handed out at or
    /// below the imported id afterwards); the test closes the past (nothing already handed out
    /// can be imported over).</para>
    ///
    /// <para>"Already handed out" is deliberately coarser than "still outstanding". An id below
    /// the counter may be published, reserved by the live WAL's block, reserved by a frozen tier
    /// mid-flush, reserved by a merge that is still streaming, or merely burnt — a level that
    /// produced no file. Only the first of those is visible in the catalog, and tracking the
    /// other four would mean a release site on every flush, merge and recovery exit, each miss
    /// leaving a permanent phantom. The counter already separates them from what has never been
    /// handed out, and refusing the whole span costs nothing a correct deployment can notice: a
    /// peer with its OWN NodeId never reaches this method, and one wearing ours is the
    /// deployment error the 409 exists to report.</para>
    ///
    /// <para>At or past <see cref="MaxAllocatorFloor"/> the raise that claims an id, <c>id + 1</c>, cannot be
    /// made: it wrapped the floor past zero for an id at the end of the id space (the blocks handed out next
    /// were ids already used), as a log's name did (see <see cref="ReserveWalBlock"/>), and below the end it
    /// left the allocator handing out blocks no replay reads back (see <see cref="AdvanceSegmentIdFloor"/>).
    /// So an id there that the allocator can still reach — up to <see cref="MaxUsableBlockId"/> — is refused,
    /// whether it has been handed out or not (round-5 review L-2; round-6, its rest): the floor itself may sit
    /// at the ceiling and the allocator hand out blocks past it, and an id claimed there without a raise
    /// stayed the allocator's to hand out — an import wearing this node's id was registered, answered 204,
    /// and displaced by the local flush of the block handed out next (or at once, when that block was the
    /// live WAL's). No store reaches the ceiling by flushing: such an id under this node's NodeId is the
    /// deployment error the refusal reports, or a copied file. Past the last usable block id the allocator
    /// never reaches it: taken with no raise, as before (round-3 R2-2).</para>
    /// </summary>
    private bool TryClaimLocalSegmentId(ulong id)
    {
        lock (_segIdLock)
        {
            if (id < _nextSegmentId) return false;
            if (id < MaxAllocatorFloor)
            {
                _nextSegmentId = id + 1;
                return true;
            }
        }
        if (id <= MaxUsableBlockId) return false;
        RefuseSegmentIdFloor(id < ulong.MaxValue ? id + 1 : id);
        return true;
    }

    /// <summary>Pushes the id allocator past a WAL's reserved level block so it is never reused.</summary>
    private void ReserveWalBlock(ulong walSegId)
    {
        // A block near the end of the id space cannot be one this store wrote: reserving one at
        // ulong.MaxValue - 2 wrapped the floor to 3, and the next blocks were handed out again; one
        // a little lower left the allocator to wrap at its next block instead.
        if (!IsUsableBlockId(walSegId)) return;
        AdvanceSegmentIdFloor(walSegId + LevelSegmentSlots);
    }

    /// <summary>
    /// The highest block id this store takes from a name or a header: <see cref="long.MaxValue"/>.
    /// Ids grow by one block a flush, so a store reaches it in no lifetime; past it, a block's levels
    /// — or the blocks the allocator hands out after it — would wrap past zero onto other blocks.
    /// </summary>
    private const ulong MaxUsableBlockId = long.MaxValue;

    /// <summary>
    /// Whether a block id, from a log's name or header, is one this store can have written: one past
    /// <see cref="MaxUsableBlockId"/> is not, and its log is left alone, with an Error, by the replay
    /// and the despill.
    /// </summary>
    private static bool IsUsableBlockId(ulong segId) => segId <= MaxUsableBlockId;
}
