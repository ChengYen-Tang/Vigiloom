using ModelContextProtocol;

namespace Vigiloom.Mcp.Tools;

internal sealed record Change<T>(T Status);
internal sealed record Rows<T>(IReadOnlyList<T> Items);
internal sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, int Total)
{
    private const int Size = 50;

    public static void Validate(int page)
    {
        if (page is < 1 or > int.MaxValue / Size) throw new McpException("Invalid page.");
    }

    public static Page<T> From(IReadOnlyList<T> items, int page)
    {
        Validate(page);
        return new(items.Skip((page - 1) * Size).Take(Size).ToArray(), page, Size, items.Count);
    }
}
