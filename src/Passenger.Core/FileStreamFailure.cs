namespace Passenger.Core;

/// <summary>A named stream of a file that the disk can't give, for another reason than that a program holds it: that file's
/// own trouble, which says nothing of the others beside it, as a full disk would.</summary>
public sealed class FileStreamFailure : IOException
{
    public FileStreamFailure(IOException refused)
        : base(refused.Message, refused) => HResult = refused.HResult;
}
