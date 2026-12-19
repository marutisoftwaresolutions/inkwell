namespace Blog.Core.Services;

/// <summary>
/// Whether a category, or any category nested beneath it, is in a given set. Used to decide which
/// category archives are worth advertising: a parent whose posts all sit in its children is not empty.
/// A loop in the parent links (which the Desk does not allow, but a hand-edited row might hold) ends
/// the walk instead of running for ever. Pure.
/// </summary>
public static class CategoryBranch
{
    public static bool HasAny(Guid categoryId, IEnumerable<(Guid Id, Guid? ParentId)> all, IReadOnlySet<Guid> wanted)
    {
        var children = all.Where(c => c.ParentId.HasValue).ToLookup(c => c.ParentId!.Value, c => c.Id);
        var seen = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(categoryId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id)) continue;
            if (wanted.Contains(id)) return true;
            foreach (var child in children[id]) queue.Enqueue(child);
        }
        return false;
    }
}
