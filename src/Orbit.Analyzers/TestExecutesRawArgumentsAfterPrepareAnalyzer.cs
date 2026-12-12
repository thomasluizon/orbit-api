using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a test method body that passes a variable to <c>IPreparedIntentTool.PrepareIntentAsync</c> and later passes the
/// same variable to <c>IAiTool.ExecuteAsync</c>. Production runs <c>PreparedToolIntent.ExecutionArguments</c>, so the test
/// skips the prepared arguments. Symbols decide, never text. An assignment of the variable between the two calls is a
/// known false positive. It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestExecutesRawArgumentsAfterPrepareAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0009";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Test executes raw arguments after PrepareIntentAsync",
        "This test passes the raw arguments to ExecuteAsync after PrepareIntentAsync, so it skips the prepared arguments that production executes (CODING_STANDARDS.md LIE-6). Pass prepared.ExecutionArguments.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "AgentOperationExecutor runs PreparedToolIntent.ExecutionArguments. A test that executes the raw arguments can pass while the prepared behaviour is wrong.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (TestAssemblyName.Matches(start.Compilation.AssemblyName))
                start.RegisterOperationBlockAction(AnalyzeBlocks);
        });
    }

    private static void AnalyzeBlocks(OperationBlockAnalysisContext context)
    {
        var calls = context.OperationBlocks
            .SelectMany(block => block.DescendantsAndSelf().OfType<IInvocationOperation>())
            .Select(invocation => (Invocation: invocation, Argument: FirstArgument(invocation)))
            .Where(call => call.Argument.HasValue)
            .ToList();
        var prepares = calls.Where(call => call.Invocation.TargetMethod.Name == "PrepareIntentAsync"
            && Implements(call.Invocation.TargetMethod, "Orbit.Application.Chat.Tools.IPreparedIntentTool")).ToList();

        foreach (var call in calls.Where(call => call.Invocation.TargetMethod.Name == "ExecuteAsync"
            && Implements(call.Invocation.TargetMethod, "Orbit.Application.Chat.Tools.IAiTool")
            && call.Invocation.TargetMethod.Parameters[0].Type.ToDisplayString() == "System.Text.Json.JsonElement"))
        {
            if (prepares.Any(prepare => prepare.Invocation.Syntax.SpanStart < call.Invocation.Syntax.SpanStart
                && SymbolEqualityComparer.Default.Equals(prepare.Argument!.Value.Symbol, call.Argument!.Value.Symbol)))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, call.Argument!.Value.Syntax.GetLocation()));
            }
        }
    }

    private static (ISymbol Symbol, SyntaxNode Syntax)? FirstArgument(IInvocationOperation invocation)
    {
        var value = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0)?.Value;
        while (value is IConversionOperation conversion)
            value = conversion.Operand;

        ISymbol? symbol = value switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null,
        };
        return symbol is null ? null : (symbol, value!.Syntax);
    }

    private static bool Implements(IMethodSymbol method, string interfaceName)
    {
        var type = method.ContainingType;
        return type.ToDisplayString() == interfaceName
            || type.AllInterfaces.Where(contract => contract.ToDisplayString() == interfaceName)
                .SelectMany(contract => contract.GetMembers(method.Name))
                .Any(member => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), method));
    }
}
