namespace Ameto.Core;

/// <summary>
/// Whether a store can give a TRUE answer to a read right now — as distinct from the answer
/// itself, which a store that cannot answer gives as EMPTY (or partial) so that a request arriving
/// late fails soft instead of throwing out of the middle of a response.
///
/// <para><b>Why the answer cannot carry this by itself.</b> "No spans", "no series" and "the store
/// has closed" are the same empty list. A caller that ACTS on the answer — the alert evaluator,
/// which turns it into a number and compares the number to a threshold — reads the closed store as
/// a real 0, and a real 0 resolves every firing "&gt;" rule (an Ok notification for an incident
/// nobody resolved) and fires every "&lt;" rule. So the store says it separately, and the caller
/// asks. See issue #95.</para>
///
/// <para><b>The states only move forward:</b> <see cref="Loading"/> → <see cref="Available"/> →
/// <see cref="Closed"/>, or <see cref="Loading"/> → <see cref="Degraded"/> → <see cref="Closed"/> —
/// or straight from <see cref="Loading"/> to <see cref="Closed"/>, for a store whose teardown
/// began while it was still loading: the load it cut short is neither a load that finished nor
/// one that ended short. Two stores have one more edge, <see cref="Degraded"/> →
/// <see cref="Available"/>, when what kept them partial is over: the trace store tries the files its
/// load left behind again in the background, and is Available once none is left to try (#183) — read,
/// or settled as something no retry reads, whose window its reads report unreadable from then on, so
/// Available is not "whole" there; the log store, when all it waited for was the output of a merge
/// interrupted before the start that it could not read then, once a background maintenance pass
/// decides that output — commits it whole, sets it aside torn, or finds it gone.
/// A store is Degraded from the instant its load ends, or never — never after it has been
/// Available — so the two PARTIAL states are a prefix of its life, that edge included. That is
/// what makes the question answerable around an asynchronous read with two volatile reads and no
/// lock: an answer taken
/// while the store was partial was preceded by a <see cref="Loading"/> or <see cref="Degraded"/>
/// answer to a question asked BEFORE the read, and an answer taken after the store closed is
/// followed by a <see cref="Closed"/> answer to one asked AFTER it. A caller that asks both times
/// and acts only on <see cref="Available"/> twice cannot act on either.</para>
/// </summary>
public enum QueryAvailability : byte
{
    /// <summary>Every read reflects everything the store holds.</summary>
    Available = 0,

    /// <summary>
    /// The store is still discovering what it holds on disk (its cold tier is scanned in the
    /// background after startup): a read now sees only what arrived since the start — a PART.
    /// Also the state of a store whose teardown stopped that discovery half way, until it is
    /// <see cref="Closed"/>: what it had found by then is as much a part.
    /// </summary>
    Loading = 1,

    /// <summary>The store's teardown has shut the door: a read now answers EMPTY. Final.</summary>
    Closed = 2,

    /// <summary>
    /// The store has finished discovering what it holds and did NOT reach all of it (#94): its
    /// startup scan failed as a whole, or left a file behind that it could not read for a reason
    /// other than the file's own bytes — a file held open by another process, a network share that
    /// dropped (#108). A read answers from what it has, a PART as while <see cref="Loading"/>.
    /// Unlike Loading, a metric store's part will not grow, because nothing scans again before a
    /// restart; nor will a log store's, with one exception: when all it waits for is the output of a
    /// merge interrupted before the start, which it could not read then and which holds the only copy
    /// of some events — a background maintenance pass reads it again and decides it: commits it
    /// whole, sets it aside torn, or finds it gone; either way the store is <see cref="Available"/>.
    /// The trace store tries the files it left behind again in the background, at intervals of ten
    /// seconds doubling to ten minutes, and is <see cref="Available"/> once none is left to try (#183):
    /// read, or settled as something no retry reads — a newer format at the first look; damage or no
    /// file only when two looks at least ten seconds apart agree — or passed by retention. A settled
    /// file is not read: its reads report the window it claims unreadable until a restart or until
    /// retention passes it. A scan that failed as a whole is repaired, in every store, only by a
    /// restart.
    ///
    /// <para>A file whose BYTES are bad is not this: one deleted or set aside as unreadable, with a
    /// log line of its own, is the store's data from then on, not a load left unfinished.</para>
    /// </summary>
    Degraded = 3,
}

/// <summary>
/// A store that can say whether its answers are true right now — see <see cref="QueryAvailability"/>.
///
/// <para>A DEFAULT of <see cref="QueryAvailability.Available"/>, so a store that has no lifecycle
/// (a test fake, an in-memory stand-in) need not write one down. The engines that DO close — the
/// trace and metric storage engines — implement it as a volatile read of the fence their read paths
/// already check, so asking costs nothing on the read path.</para>
/// </summary>
public interface IQueryAvailability
{
    /// <summary>Whether a read issued now gets a true answer. Never blocks, never allocates.</summary>
    QueryAvailability Availability => QueryAvailability.Available;
}
