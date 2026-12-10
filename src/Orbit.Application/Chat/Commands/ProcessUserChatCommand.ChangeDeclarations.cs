using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// The declarations of the <c>ai_change_plan</c> path: each read tool, <c>ask</c> and <c>revise_pending_changes</c> as
    /// before on this path, and one declaration for each change kind with its <c>plan_title</c> argument. A single form
    /// that its bulk kind holds and <c>present_plan</c> are not declared.
    /// </summary>
    private static List<object> ChangeListDeclarations(IReadOnlyList<IAiTool> tools, ProcessUserChatCommand request,
        ChatContext context)
    {
        var composition = UsesComposition(request, context);
        return [.. tools.Where(tool => tool.IsReadOnly || ChangeKinds.IsKind(tool))
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)
            .Select(tool => (object)new
            {
                name = tool.Name,
                description = context.Policy.ToolDescription(tool),
                parameters = tool.IsReadOnly
                    ? context.Policy.ToolSchema(tool, request.ClientContext, composition)
                    : DecorateChatToolSchema(tool, ChangeDeclarations.WithPlanTitle(tool.GetParameterSchema()),
                        request.ClientContext, composition)
            })];
    }
}
