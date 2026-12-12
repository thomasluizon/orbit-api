using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a test that replaces <c>MediatR.IMediator</c> with an NSubstitute substitute: <c>Substitute.For</c> or
/// <c>Substitute.ForPartsOf</c> with it as a type argument, or <c>Substitute.For</c> with its <c>typeof</c>.
/// It has no attribute or comment opt-out. An <c>.editorconfig</c> section is the only exception.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestSubstitutesMediatorAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0008";

    private const string MediatorType = "MediatR.IMediator";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Test substitutes IMediator",
        "This test substitutes IMediator, so it never runs the validators, the behaviors or the handler (CODING_STANDARDS.md LIE-3). Build a ServiceCollection with AddMediatR and substitute only the ports that Infrastructure implements.",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A substitute of IMediator replaces the code under test, so the test passes when the real behaviour is wrong.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (TestAssemblyName.Matches(start.Compilation.AssemblyName))
                start.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.Name is not ("For" or "ForPartsOf")
            || method.ContainingType.ToDisplayString() != "NSubstitute.Substitute"
            || !(method.TypeArguments.Any(IsMediator) || ProxiesMediatorByType(invocation)))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.Syntax.GetLocation()));
    }

    /// <summary>True for the <c>For(Type[], object[])</c> overload with <c>typeof(IMediator)</c> in its first parameter.</summary>
    private static bool ProxiesMediatorByType(IInvocationOperation invocation) =>
        !invocation.TargetMethod.IsGenericMethod
        && invocation.Arguments.Any(argument => argument.Parameter?.Ordinal == 0
            && argument.Value.DescendantsAndSelf().OfType<ITypeOfOperation>().Any(typeOf => IsMediator(typeOf.TypeOperand)));

    private static bool IsMediator(ITypeSymbol type) => type.ToDisplayString() == MediatorType;
}
