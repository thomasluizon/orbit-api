namespace Orbit.Application.Chat;

/// <summary>
/// The declaration shape of the typed change list on the <c>ai_change_plan</c> path, from the setting
/// <c>AI:ChangePlanShape</c>. For the compiler, the shape is a declaration change only.
/// </summary>
public enum ChangeDeclarationShape
{
    /// <summary>One tool for each change kind. The calls of one response form its change list.</summary>
    Kinds,

    /// <summary>One <c>propose_changes</c> tool that holds the change list.</summary>
    Wrapper
}
