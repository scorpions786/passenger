using Passenger.Core;

namespace Passenger.Tfvc;

/// <summary>The workspace's folders as one plan sees them, each asked of the disk once. One with nothing of its own in it may
/// be the bare place of a disk that isn't mounted: whether it had items tells. An item says so of each folder it lies in, up
/// to the deepest that stands with something in it: the folders around that one may have been mapped since.</summary>
internal sealed class FolderSights(Mappings mappings)
{
    private readonly LandingTops tops = mappings.Mapped;
    private readonly Dictionary<string, (FileNumber? Number, bool IsThere, bool IsHolding)> seen = new(DiskNames.Comparer);

    /// <summary>Those that something is landed in, as they are now: whether one may be bare and is to have something, and
    /// whether an item landed is from it. Asked before anything in them is looked at, so that one that is another folder by
    /// the time of the landing is known for it.</summary>
    public (LandingFolder Folder, bool IsBare, bool IsHad)[] Of(IReadOnlyList<Landing> landings)
    {
        Dictionary<string, (bool IsFile, bool IsAsked, bool IsHad)> landed = new(DiskNames.Comparer);
        foreach (Landing landing in landings)
        {
            foreach (LandingPlace place in ((IEnumerable<LandingPlace?>)[landing.From, landing.To]).OfType<LandingPlace>())
            {
                bool isAsked = true;
                foreach (string top in tops.Around(place.Local))
                {
                    (bool isFile, bool wasAsked, bool isHad) = landed.GetValueOrDefault(top);
                    landed[top] = (isFile || (landing.Type != ItemType.Folder && DiskNames.Same(place.Local, top)), wasAsked || isAsked,
                        isHad || (isAsked && place == landing.From && IsIn(place.Local, landing.Type, top)));
                    isAsked &= !Seen(top).IsHolding;
                }
            }
        }
        return [.. landed.Select(one =>
        {
            // A file may be mapped by itself: the folder it is in says it then.
            string folder = one.Value.IsFile ? Path.GetDirectoryName(one.Key)! : one.Key;
            (FileNumber? number, bool isThere, bool isHolding) = Seen(folder);
            return (new LandingFolder(one.Key, folder, number, !isThere), one.Value.IsAsked && !isHolding, one.Value.IsHad);
        })];
    }

    /// <summary>Whether an item the server says the workspace has says that one of the folders had something.</summary>
    public bool IsHad(string top, VersionedItem item)
    {
        if (item.Local is not { Length: > 0 } told || mappings.PlaceOf(item.ServerItem, told) is not { } at || !IsIn(at, item.Type, top))
        {
            return false;
        }
        string outermost = tops.Around(at).First(one => DiskNames.Same(one, top) || Seen(one).IsHolding);
        return DiskNames.Same(outermost, top);
    }

    /// <summary>Whether an item in one of the folders is something of its own there, or is the file mapped there.</summary>
    private bool IsIn(string item, ItemType type, string top) => type == ItemType.Folder ? DiskNames.IsUnder(item, top) && !tops.Leads(item) : (DiskNames.Same(item, top) || DiskNames.IsUnder(item, top));

    private (FileNumber? Number, bool IsThere, bool IsHolding) Seen(string folder)
    {
        if (!seen.TryGetValue(folder, out (FileNumber?, bool, bool) one))
        {
            bool isThere = Directory.Exists(folder);
            one = (isThere ? tops.NumberOf(folder) : null, isThere, isThere ? tops.HoldsAny(folder) : File.Exists(folder));
            seen.Add(folder, one);
        }
        return one;
    }
}
