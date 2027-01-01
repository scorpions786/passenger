using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>What keeps a workspace's journal from being read or written, so that none of its files may be changed.</summary>
public enum TfvcJournalFailureKind
{
    /// <summary>A line in it is broken, and may have been somebody's claim.</summary>
    Damaged,

    /// <summary>A newer Passenger wrote it.</summary>
    Newer,

    /// <summary>Another process has held it for longer than is waited.</summary>
    Busy,

    /// <summary>It lies where no lock keeps another process out.</summary>
    Unlocked,

    /// <summary>It is another than an operation began with.</summary>
    Replaced,

    /// <summary>The disk isn't there on which files were being replaced.</summary>
    Away,
}

/// <summary>Why a workspace's files are left alone, said in each reader's language.</summary>
public sealed class TfvcJournalFailure(TfvcJournalFailureKind kind, Words why, Exception? inner = null) : Exception(null, inner), IWordedFailure
{
    public TfvcJournalFailureKind Kind { get; } = kind;

    public Words Why { get; } = why;

    public override string Message => Why.English;
}
