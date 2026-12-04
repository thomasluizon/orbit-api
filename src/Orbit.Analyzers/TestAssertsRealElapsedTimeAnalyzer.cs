using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orbit.Analyzers;

/// <summary>
/// Reports a test that asserts an upper bound on real elapsed time: <c>BeLessThan</c>, <c>BeLessThanOrEqualTo</c> or
/// <c>Assert.True(x &lt; y)</c> on a value that comes from <c>Stopwatch</c> or from the difference of two real clock reads.
/// A deliberate performance measurement opts out with <c>[Trait("Category", "Performance")]</c> on its method or its class.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestAssertsRealElapsedTimeAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ORBIT0007";
    public const string PerformanceTraitName = "Category";
    public const string PerformanceTraitValue = "Performance";

    private const int LocalDepth = 3;

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Test asserts an upper bound on real elapsed time",
        "This test asserts an upper bound on real elapsed time, so it fails at random on a loaded runner (CODING_STANDARDS.md LIE-5). Drive the clock with a fake TimeProvider, or assert the behaviour that bounds the time. A deliberate performance measurement takes [Trait(\"Category\", \"Performance\")].",
        "Reliability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A real timer fires late when the thread pool is busy, so a test that bounds real elapsed time from above fails at random.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (TestAssemblyName.Matches(start.Compilation.AssemblyName))
                start.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        });
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        var bounded = BoundedValue(invocation, context.SemanticModel, context.CancellationToken);
        if (bounded is null
            || !IsRealElapsed(bounded, context.SemanticModel, context.CancellationToken)
            || IsPerformanceMeasurement(context.ContainingSymbol))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.GetLocation()));
    }

    private static ExpressionSyntax? BoundedValue(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax member)
            return null;

        var name = member.Name.Identifier.ValueText;
        if (name is "BeLessThan" or "BeLessThanOrEqualTo")
            return member.Expression;

        if (name != "True" || invocation.ArgumentList.Arguments.Count == 0
            || model.GetSymbolInfo(invocation, cancellationToken).Symbol?.ContainingType.ToDisplayString() != "Xunit.Assert")
        {
            return null;
        }

        var condition = invocation.ArgumentList.Arguments[0].Expression;
        while (condition is ParenthesizedExpressionSyntax parenthesized)
            condition = parenthesized.Expression;

        return condition switch
        {
            BinaryExpressionSyntax less when less.IsKind(SyntaxKind.LessThanExpression) || less.IsKind(SyntaxKind.LessThanOrEqualExpression) => less.Left,
            BinaryExpressionSyntax greater when greater.IsKind(SyntaxKind.GreaterThanExpression) || greater.IsKind(SyntaxKind.GreaterThanOrEqualExpression) => greater.Right,
            _ => null,
        };
    }

    private static bool IsRealElapsed(ExpressionSyntax expression, SemanticModel model, CancellationToken cancellationToken) =>
        Reaches(expression, model, LocalDepth, cancellationToken, (node, symbol) =>
            symbol?.ContainingType?.ToDisplayString() == "System.Diagnostics.Stopwatch"
            || (IsDifference(node) && Reaches(node, model, LocalDepth, cancellationToken, (_, read) => IsRealClockRead(read))));

    /// <summary>True when a node of the expression, or of the initializer of a local that it reads, matches.</summary>
    private static bool Reaches(
        ExpressionSyntax expression, SemanticModel model, int depth, CancellationToken cancellationToken, Func<ExpressionSyntax, ISymbol?, bool> match) =>
        expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(node =>
        {
            var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol;
            return match(node, symbol)
                || (depth > 0 && symbol is ILocalSymbol local && local.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax(cancellationToken) is VariableDeclaratorSyntax { Initializer.Value: var value }
                    && Reaches(value, model, depth - 1, cancellationToken, match)));
        });

    private static bool IsDifference(ExpressionSyntax node) =>
        node.IsKind(SyntaxKind.SubtractExpression)
        || node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subtract" or "GetElapsedTime" } };

    private static bool IsRealClockRead(ISymbol? symbol) =>
        symbol is IPropertySymbol property && (property.ContainingType.ToDisplayString(), property.Name) switch
        {
            ("System.DateTime" or "System.DateTimeOffset", "UtcNow" or "Now") => true,
            ("System.Environment", "TickCount" or "TickCount64") => true,
            ("System.TimeProvider", "System") => true,
            _ => false,
        };

    private static bool IsPerformanceMeasurement(ISymbol? symbol)
    {
        for (; symbol is not null; symbol = symbol.ContainingSymbol)
        {
            if (symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "Xunit.TraitAttribute"
                && attribute.ConstructorArguments.Length == 2
                && attribute.ConstructorArguments[0].Value as string == PerformanceTraitName
                && attribute.ConstructorArguments[1].Value as string == PerformanceTraitValue))
            {
                return true;
            }
        }

        return false;
    }
}
