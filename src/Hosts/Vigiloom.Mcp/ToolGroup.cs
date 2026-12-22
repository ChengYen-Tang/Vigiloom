using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Vigiloom.Mcp;

/// <summary>Expose one typed operation per call, keeping the SDK's original argument binding and result.</summary>
internal sealed class ToolGroup : McpServerTool
{
    private readonly Dictionary<string, McpServerTool> actions;

    public override Tool ProtocolTool { get; }
    public override IReadOnlyList<object> Metadata { get; }

    public ToolGroup(string name, McpServerTool[] members)
    {
        actions = members.ToDictionary(tool => tool.ProtocolTool.Name);
        McpServerTool first = members[0];
        Metadata = first.Metadata.OfType<IAuthorizeData>().ToArray();
        JsonObject properties = new();
        foreach (McpServerTool member in members)
        {
            Tool tool = member.ProtocolTool;
            // Authorization filters run on the group before dispatch, so every action must share its policy.
            if (Access(member) != Access(first))
                throw new InvalidOperationException($"Mismatched permissions or safety hints for {name}.{tool.Name}");
            JsonObject schema = JsonObject.Create(tool.InputSchema)!;
            schema["description"] = tool.Description;
            properties.Add(tool.Name, schema);
        }
        ProtocolTool = new Tool
        {
            Name = name,
            Description = $"Choose one of {string.Join(", ", actions.Keys)}. Pass its arguments under that key, or {{}} for no arguments."
                + (first.ProtocolTool.Annotations?.DestructiveHint == true ? " Confirm with the user first." : ""),
            Annotations = first.ProtocolTool.Annotations,
            InputSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object", properties, minProperties = 1, maxProperties = 1, additionalProperties = false
            })
        };
    }

    private static (bool Protected, string? Roles, string? Policy, string? Schemes, bool? ReadOnly, bool? Destructive) Access(McpServerTool tool)
    {
        IAuthorizeData? auth = tool.Metadata.OfType<IAuthorizeData>().SingleOrDefault();
        ToolAnnotations? hints = tool.ProtocolTool.Annotations;
        return (auth is not null, auth?.Roles, auth?.Policy, auth?.AuthenticationSchemes, hints?.ReadOnlyHint, hints?.DestructiveHint);
    }

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        CallToolRequestParams original = request.Params!;
        if (original.Arguments is not { Count: 1 })
            return InvalidOperation();
        (string operation, JsonElement input) = original.Arguments.Single();
        if (!actions.TryGetValue(operation, out McpServerTool? action) || input.ValueKind != JsonValueKind.Object)
            return InvalidOperation();

        request.Params = new CallToolRequestParams
        {
            Name = operation, Arguments = input.Deserialize<Dictionary<string, JsonElement>>(), Meta = original.Meta
        };
        try
        {
            return await action.InvokeAsync(request, cancellationToken);
        }
        finally
        {
            request.Params = original;
        }
    }

    private static CallToolResult InvalidOperation() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = "Choose exactly one listed operation and pass its arguments as an object." }]
    };
}
