using ModelContextProtocol;

namespace Vigiloom.Mcp.Tools;

internal sealed record Change<T>(T Status);
internal sealed record Rows<T>(IReadOnlyList<T> Items);
internal sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, int Total)
{
    public static Page<T> From(IReadOnlyList<T> items, int page)
    {
        const int size = 50;
        if (page is < 1 or > int.MaxValue / size) throw new McpException("Invalid page.");
        return new(items.Skip((page - 1) * size).Take(size).ToArray(), page, size, items.Count);
    }
}
