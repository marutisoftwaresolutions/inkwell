namespace Blog.Core.Services;

/// <summary>
/// Turns a requested page and page size into safe SQL paging values. A page of 0 or less, a size of 0 or
/// less, or a page so large that page × size overflowed an int, each reached the database as a negative
/// OFFSET or a FETCH NEXT 0 and came back as a 500 (the public posts API took both from the query string).
/// Pure.
/// </summary>
public static class Paging
{
    public static (int Page, int PageSize, long Offset) Normalize(int page, int pageSize)
    {
        var p = Math.Max(1, page);
        var size = Math.Max(1, pageSize);
        return (p, size, (p - 1L) * size);
    }
}
