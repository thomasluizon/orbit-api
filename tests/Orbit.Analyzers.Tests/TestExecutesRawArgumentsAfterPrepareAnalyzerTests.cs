using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class TestExecutesRawArgumentsAfterPrepareAnalyzerTests
{
    private const string TestAssembly = "Orbit.Infrastructure.Tests";

    private const string Stubs = """
        using System;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        namespace Orbit.Application.Chat.Tools
        {
            public sealed class ToolResult { }
            public sealed class PreparedToolIntent { public JsonElement ExecutionArguments { get; } }
            public interface IAiTool { Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct); }
            public interface IPreparedIntentTool : IAiTool
            {
                Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct);
            }
            public sealed class CreateHabitTool : IPreparedIntentTool
            {
                public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => null!;
                public Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct) => null!;
            }
        }
        namespace Orbit.Domain.Interfaces
        {
            public sealed class AgentExecuteOperationRequest { }
            public sealed class JsonRunner
            {
                public Task<object> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct) => null!;
                public Task<object> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => null!;
            }
            public interface IAgentOperationExecutor { Task<object> ExecuteAsync(AgentExecuteOperationRequest request, CancellationToken ct = default); }
        }
        """;

    private const string Header = """
        using System;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Orbit.Application.Chat.Tools;
        using Orbit.Domain.Interfaces;

        """;

    private const string InstanceBody = """
        public sealed class CreateHabitToolStartDateTests
        {
            public async Task Run(CreateHabitTool tool, Guid userId)
            {
                var args = JsonSerializer.Deserialize<JsonElement>("{}");
                var prepared = await ((IPreparedIntentTool)tool).PrepareIntentAsync(args, userId, default);
                var executed = await tool.ExecuteAsync(ARGS, userId, default);
            }
        }
        """;

    [Fact]
    public Task Flags_The_Raw_Arguments_Executed_After_Preparation() =>
        VerifyAnalyzerAsync(InstanceBody.Replace("ARGS", "{|ORBIT0009:args|}"), TestAssembly);

    [Fact]
    public Task Flags_A_Parameter_A_Field_And_A_Renamed_Receiver() => VerifyAnalyzerAsync("""
        public sealed class RawArgumentTests
        {
            private JsonElement _field;

            public async Task Parameter(IPreparedIntentTool prepareTool, IAiTool executeTool, JsonElement args)
            {
                await prepareTool.PrepareIntentAsync(args, Guid.Empty, default);
                await executeTool.ExecuteAsync({|ORBIT0009:args|}, Guid.Empty, default);
            }

            public async Task Field(CreateHabitTool tool)
            {
                await tool.PrepareIntentAsync(_field, Guid.Empty, default);
                await tool.ExecuteAsync({|ORBIT0009:_field|}, Guid.Empty, default);
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_The_Prepared_Execution_Arguments() =>
        VerifyAnalyzerAsync(InstanceBody.Replace("ARGS", "prepared!.ExecutionArguments"), TestAssembly);

    [Fact]
    public Task Ignores_Execution_Before_Preparation() => VerifyAnalyzerAsync("""
        public sealed class BaselineTests
        {
            public async Task Run(CreateHabitTool tool, JsonElement args)
            {
                await tool.ExecuteAsync(args, Guid.Empty, default);
                await ((IPreparedIntentTool)tool).PrepareIntentAsync(args, Guid.Empty, default);
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_A_Wrapper_That_Forwards_Each_Call_In_Its_Own_Method() => VerifyAnalyzerAsync("""
        public sealed class ForwardingTool(CreateHabitTool inner) : IPreparedIntentTool
        {
            public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
                inner.ExecuteAsync(args, userId, ct);

            public Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct) =>
                inner.PrepareIntentAsync(args, userId, ct);
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_The_Operation_Executor_Port() => VerifyAnalyzerAsync("""
        public sealed class ExecutorTests
        {
            public async Task Run(CreateHabitTool tool, IAgentOperationExecutor executor, JsonElement args, AgentExecuteOperationRequest request)
            {
                await tool.PrepareIntentAsync(args, Guid.Empty, default);
                await executor.ExecuteAsync(request);
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_A_Same_Named_Method_Outside_The_Tool_Interfaces() => VerifyAnalyzerAsync("""
        public sealed class NonToolTests
        {
            public async Task ExecuteOutsideIAiTool(CreateHabitTool tool, JsonRunner runner, JsonElement args)
            {
                await tool.PrepareIntentAsync(args, Guid.Empty, default);
                await runner.ExecuteAsync(args, Guid.Empty, default);
            }

            public async Task PrepareOutsideIPreparedIntentTool(CreateHabitTool tool, JsonRunner runner, JsonElement args)
            {
                await runner.PrepareIntentAsync(args, Guid.Empty, default);
                await tool.ExecuteAsync(args, Guid.Empty, default);
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_An_Assembly_That_Is_Not_A_Test_Project() =>
        VerifyAnalyzerAsync(InstanceBody.Replace("ARGS", "args"), "Orbit.Infrastructure");

    private static Task VerifyAnalyzerAsync(string body, string assemblyName)
    {
        var test = new CSharpAnalyzerTest<TestExecutesRawArgumentsAfterPrepareAnalyzer, DefaultVerifier>
        {
            TestCode = Header + body,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.TestState.Sources.Add(Stubs);
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }
}
