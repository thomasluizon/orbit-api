using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Orbit.Api.Mcp;

/// <summary>
/// Answers a tool call that omits a required argument with an <c>isError</c> result that names it, before the SDK
/// binds the arguments and throws. The tool-call error section of the spec requires input validation errors in the
/// result so the model can correct the call: https://modelcontextprotocol.io/specification/2025-11-25/server/tools#error-handling
/// </summary>
internal static class McpRequiredArguments
{
    private static readonly ConcurrentDictionary<string, string[]> RequiredByTool = new(StringComparer.Ordinal);

    internal static IMcpServerBuilder WithRequiredArgumentCheck(this IMcpServerBuilder builder) =>
        builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is McpServerTool tool)
            {
                var arguments = context.Params?.Arguments;
                var missing = RequiredByTool
                    .GetOrAdd(tool.ProtocolTool.Name, _ => ReadRequiredNames(tool.ProtocolTool.InputSchema))
                    .Where(name => arguments is null || !arguments.ContainsKey(name))
                    .ToArray();
                if (missing.Length > 0)
                    return MissingResult(tool.ProtocolTool, missing);
            }
            return await next(context, cancellationToken);
        }));

    internal static string[] ReadRequiredNames(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("required", out var required)
        && required.ValueKind == JsonValueKind.Array
            ? [.. required.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)]
            : [];

    private static CallToolResult MissingResult(Tool tool, string[] missing)
    {
        var lines = missing.Select(name => Describe(tool, name));
        var text = string.Join(' ', lines) + (missing.Length == 1 ? " Call the tool again with it." : " Call the tool again with them.");
        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = text }] };
    }

    private static string Describe(Tool tool, string name)
    {
        var description = tool.InputSchema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object
            && properties.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Object
            && property.TryGetProperty("description", out var text)
            && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : null;
        var detail = string.IsNullOrWhiteSpace(description) ? "." : $": {description.TrimEnd('.', ' ')}.";
        return $"Missing required argument '{name}' for '{tool.Name}'{detail}";
    }
}
