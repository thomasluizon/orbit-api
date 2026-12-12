using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Orbit.Application.FeatureFlags;
using ServiceCollectionExtensions = Orbit.Api.Extensions.ServiceCollectionExtensions;

namespace Orbit.Infrastructure.Tests.Mcp;

public class McpRequiredArgumentTests
{
    private const string ThrowingTool = "probe_throws";

    [Fact]
    public async Task EveryToolWithRequiredArguments_AnswersAMissingArgumentWithoutAnErrorLog()
    {
        await using var host = await McpProductionHost.StartAsync();
        var failures = new List<string>();
        var covered = 0;

        foreach (var tool in host.Tools.Where(tool => tool.Name != FeatureFlagActions.ToolName))
        {
            var required = McpProductionHost.RequiredNames(tool);
            foreach (var omitted in required)
            {
                covered++;
                var arguments = required.Where(name => name != omitted)
                    .ToDictionary(name => name, _ => (object?)"x");
                host.Log.Clear();
                var result = await host.Client.CallToolAsync(tool.Name, arguments, cancellationToken: host.Token);
                var text = McpInputSafetyTests.Text(result);
                var problems = new List<string>();
                if (result.IsError != true) problems.Add("not an error result");
                if (!text.Contains($"'{omitted}'")) problems.Add("text does not name the argument");
                if (!text.Contains($"'{tool.Name}'") || text.StartsWith("An error occurred invoking")) problems.Add("text does not name the tool");
                if (host.Log.Errors.Count > 0) problems.Add("logged at Error: " + string.Join(" | ", host.Log.Errors));
                if (problems.Count > 0) failures.Add($"{tool.Name}.{omitted}: {string.Join("; ", problems)} (text: {text})");
            }
        }

        covered.Should().BeGreaterThan(50);
        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task ListHabits_WithOnlyDateTo_NamesDateFromWithItsDescription()
    {
        await using var host = await McpProductionHost.StartAsync();

        var result = await host.Client.CallToolAsync("list_habits",
            new Dictionary<string, object?> { ["dateTo"] = "2026-01-31" }, cancellationToken: host.Token);

        result.IsError.Should().BeTrue();
        var text = McpInputSafetyTests.Text(result);
        text.Should().StartWith("Missing required argument 'dateFrom' for 'list_habits': ");
        text.Should().NotContain("'dateTo'");
        text.Should().EndWith("Call the tool again with it.");
        host.Log.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ListHabits_WithNeitherDate_NamesBothInOneResult()
    {
        await using var host = await McpProductionHost.StartAsync();

        var result = await host.Client.CallToolAsync("list_habits", new Dictionary<string, object?>(), cancellationToken: host.Token);

        result.IsError.Should().BeTrue();
        var text = McpInputSafetyTests.Text(result);
        text.Should().Contain("'dateFrom'").And.Contain("'dateTo'").And.EndWith("Call the tool again with them.");
        host.Log.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task NoArgumentsObject_ReturnsTheMissingArgumentResult()
    {
        await using var host = await McpProductionHost.StartAsync();

        var result = await host.Client.CallToolAsync("list_habits", cancellationToken: host.Token);

        result.IsError.Should().BeTrue();
        McpInputSafetyTests.Text(result).Should().Contain("'dateFrom'");
        host.Log.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ANullValueForARequiredArgument_CountsAsPresent()
    {
        await using var host = await McpProductionHost.StartAsync();

        var result = await host.Client.CallToolAsync("list_habits",
            new Dictionary<string, object?> { ["dateFrom"] = null, ["dateTo"] = null }, cancellationToken: host.Token);

        McpInputSafetyTests.Text(result).Should().NotContain("Missing required argument");
    }

    [Fact]
    public async Task AToolThatThrows_StillLogsAtErrorAndReturnsTheGenericText()
    {
        await using var host = await McpProductionHost.StartAsync();

        var result = await host.Client.CallToolAsync(ThrowingTool, cancellationToken: host.Token);

        result.IsError.Should().BeTrue();
        McpInputSafetyTests.Text(result).Should().Be($"An error occurred invoking '{ThrowingTool}'.");
        host.Log.Errors.Should().ContainSingle().Which.Should().Contain("InvalidOperationException");
    }

    [Fact]
    public async Task FeatureFlagTool_ForANonAdmin_AnswersUnknownToolBeforeTheArgumentCheck()
    {
        await using var host = await McpProductionHost.StartAsync();

        var call = async () => await host.Client.CallToolAsync(FeatureFlagActions.ToolName, cancellationToken: host.Token);

        (await call.Should().ThrowAsync<McpProtocolException>()).WithMessage("*Unknown tool*");
    }

    private sealed class McpProductionHost : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
        private readonly ServiceProvider _services;
        private readonly McpServer _server;
        private readonly Task _run;

        public McpClient Client { get; }
        public RecordingLog Log { get; }
        public IReadOnlyList<Tool> Tools { get; }
        public CancellationToken Token => _timeout.Token;

        private McpProductionHost(ServiceProvider services, McpServer server, Task run, McpClient client, RecordingLog log, IReadOnlyList<Tool> tools)
        {
            _services = services;
            _server = server;
            _run = run;
            Client = client;
            Log = log;
            Tools = tools;
        }

        public static IReadOnlyList<string> RequiredNames(Tool tool) => tool.InputSchema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(name => name.GetString()!).ToList()
            : [];

        public static async Task<McpProductionHost> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            typeof(ServiceCollectionExtensions).GetMethod("AddMcpToolServer", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [builder]);
            var services = builder.Services.BuildServiceProvider();
            var options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
            options.ToolCollection!.Add(McpServerTool.Create(
                (Func<string>)(() => throw new InvalidOperationException("probe failure")), new() { Name = ThrowingTool }));
            var tools = options.ToolCollection.Select(tool => tool.ProtocolTool).ToList();
            var log = new RecordingLog();
            var loggerFactory = LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(log));

            var input = new Pipe();
            var output = new Pipe();
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var server = McpServer.Create(new StreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream()), options, loggerFactory, services);
            var run = server.RunAsync(timeout.Token);
            var client = await McpClient.CreateAsync(new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()), cancellationToken: timeout.Token);
            timeout.Dispose();
            return new McpProductionHost(services, server, run, client, log, tools);
        }

        public async ValueTask DisposeAsync()
        {
            await _timeout.CancelAsync();
            await Client.DisposeAsync();
            await _server.DisposeAsync();
            try { await _run; }
            catch (OperationCanceledException) { }
            await _services.DisposeAsync();
            _timeout.Dispose();
        }
    }

    private sealed class RecordingLog : ILoggerProvider
    {
        private readonly List<string> _errors = [];

        public IReadOnlyList<string> Errors
        {
            get { lock (_errors) return [.. _errors]; }
        }

        public void Clear()
        {
            lock (_errors) _errors.Clear();
        }

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void Dispose() { }

        private sealed class Recorder(RecordingLog owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Error) return;
                lock (owner._errors) owner._errors.Add($"{formatter(state, exception)} {exception?.GetType().Name}");
            }
        }
    }
}
