using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class TestSubstitutesMediatorAnalyzerTests
{
    private const string TestAssembly = "Orbit.Application.Tests";

    private const string Stubs = """
        namespace MediatR
        {
            public interface ISender { }
            public interface IMediator : ISender { }
        }
        namespace NSubstitute
        {
            public static class Substitute
            {
                public static T For<T>(params object[] arguments) where T : class => null!;
                public static T1 For<T1, T2>(params object[] arguments) where T1 : class where T2 : class => null!;
                public static object For(System.Type[] types, object[] arguments) => null!;
                public static T ForPartsOf<T>(params object[] arguments) where T : class => null!;
            }
        }
        public interface IUnitOfWork { }
        public sealed class CreateHabitTool(MediatR.IMediator mediator)
        {
            public MediatR.IMediator Mediator => mediator;
        }
        """;

    private const string Instance = """
        using MediatR;
        using NSubstitute;

        public sealed class CreateHabitToolStartDateTests
        {
            public CreateHabitTool Tool() => new CreateHabitTool(Substitute.For<IMediator>());
        }
        """;

    [Fact]
    public Task Flags_Each_Spelling_Of_A_Mediator_Substitute() => VerifyAnalyzerAsync("""
        using System;
        using MediatR;
        using NSubstitute;
        using Sub = NSubstitute.Substitute;
        using Bus = MediatR.IMediator;
        using static NSubstitute.Substitute;

        public sealed class CreateHabitToolStartDateTests
        {
            public void Build()
            {
                new CreateHabitTool({|ORBIT0008:Substitute.For<IMediator>()|});
                {|ORBIT0008:NSubstitute.Substitute.For<MediatR.IMediator>()|};
                {|ORBIT0008:Substitute.ForPartsOf<IMediator>()|};
                {|ORBIT0008:Sub.For<Bus>()|};
                {|ORBIT0008:For<IMediator>()|};
                {|ORBIT0008:Substitute.For<IDisposable, IMediator>()|};
                {|ORBIT0008:Substitute.For(new[] { typeof(IMediator) }, new object[0])|};
                {|ORBIT0008:Substitute.For(arguments: [], types: [typeof(IDisposable), typeof(IMediator)])|};
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_The_Real_Mediator_And_A_Substitute_Of_Another_Type() => VerifyAnalyzerAsync("""
        using System;
        using MediatR;
        using NSubstitute;

        public sealed class PipelineTests
        {
            public void Build(IServiceProvider provider, IMediator mediator)
            {
                new CreateHabitTool((IMediator)provider.GetService(typeof(IMediator))!);
                new CreateHabitTool(GetRequiredService<IMediator>());
                new CreateHabitTool(mediator);
                Substitute.For<ISender>();
                Substitute.For<IUnitOfWork>();
                Substitute.For(new[] { typeof(ISender) }, new object[] { typeof(IMediator) });
            }

            private static T GetRequiredService<T>() => default!;
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_An_Assembly_That_Is_Not_A_Test_Project() =>
        VerifyAnalyzerAsync(Instance, "Orbit.Domain");

    private static Task VerifyAnalyzerAsync(string source, string assemblyName)
    {
        var test = new CSharpAnalyzerTest<TestSubstitutesMediatorAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.TestState.Sources.Add(Stubs);
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }
}
