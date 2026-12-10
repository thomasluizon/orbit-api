#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenAI.Responses;
using Orbit.Application.Chat;
using Orbit.Infrastructure.AI;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>
/// The offline schema checks of the kinds shape of the typed change list (thomasluizon/orbit-tickets#2160) on each
/// client catalog, from the real provider request of the <c>ai_change_plan</c> path. They do not prove provider
/// acceptance; only the provider probe does.
/// </summary>
public sealed class ChangeListCatalogTests(ITestOutputHelper output)
{
    private const int SchemaStringBudget = 21_000;
    private const int DepthLimit = 10;

    private const string OfferDismissal = "orbit_dismissed_offer_keys";

    private static readonly string[] MergedForms = ["create_habit", "create_sub_habit", "delete_habit", "log_habit", "skip_habit"];

    [Theory]
    [InlineData("legacy")]
    [InlineData("composition")]
    [InlineData("offers")]
    public async Task TheKindsShape_StaysWithinTheDepthLimitAndTheSchemaStringBudget(string client)
    {
        var (registry, tools) = await ProviderToolControlOrderTests.BuildProviderCatalogAsync(client, "initial", changePlan: true);
        var catalog = Catalog(tools);
        var line = Measure("kinds", client, catalog);
        output.WriteLine(line);

        catalog.Sum(tool => ProviderToolControlOrderTests.SchemaStringLength(tool.Parameters)).Should().BeLessThanOrEqualTo(SchemaStringBudget);
        foreach (var (name, parameters, _) in catalog)
        {
            StrictChatToolSchemaTests.ObjectDepth(parameters).Should().BeLessThanOrEqualTo(DepthLimit, name);
            StrictChatToolSchemaTests.AssertStrict(parameters);
            StrictChatToolSchemaTests.AssertNoEnumWithPattern(parameters, "kinds/" + client + "/" + name);
        }
        var names = catalog.Select(tool => tool.Name).ToArray();
        names.Should().NotContain(PlanToolDeclaration.Name).And.NotContain(MergedForms);
        var writes = catalog.Where(tool => registry.GetTool(tool.Name) is { IsReadOnly: false }).ToArray();
        writes.Select(tool => tool.Name).Should().Equal(ChangeKinds.All(registry).Select(tool => tool.Name));
        writes.Should().OnlyContain(tool => Has(tool.Parameters, ChangeDeclarations.PlanTitleArgument)
            && Has(tool.Parameters, TerminalWriteDirective.CompleteArgument));
        Baseline().Should().Contain(line, "the pinned schema baseline of the kinds shape changes only with a reviewed schema change");
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("composition")]
    [InlineData("offers")]
    public async Task TheOldPath_StillDeclaresPresentPlanAndEachWriteTool(string client)
    {
        var (registry, tools) = await ProviderToolControlOrderTests.BuildProviderCatalogAsync(client, "initial");
        var catalog = Catalog(tools);
        output.WriteLine(Measure("old", client, catalog));

        catalog.Select(tool => tool.Name).Should().Contain(PlanToolDeclaration.Name).And.Contain(MergedForms)
            .And.Contain(registry.GetAll().Where(tool => !tool.IsReadOnly).Select(tool => tool.Name));
        catalog.Should().NotContain(tool => Has(tool.Parameters, ChangeDeclarations.PlanTitleArgument));
    }

    private static (string Name, JsonElement Parameters, JsonElement Wire)[] Catalog(IDictionary<string, ResponseTool> tools) => [.. tools
        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => (pair.Key, JsonDocument.Parse(ModelReaderWriter.Write(pair.Value).ToString()).RootElement.Clone()))
        .Select(pair => (pair.Key, pair.Item2.GetProperty("parameters"), pair.Item2))];

    private static string Measure(string shape, string client, (string Name, JsonElement Parameters, JsonElement Wire)[] catalog)
    {
        var json = JsonSerializer.Serialize(catalog.Select(tool => tool.Wire));
        int Count(string argument) => catalog.Count(tool => Has(tool.Parameters, argument));
        return $"{shape} {client} tools={catalog.Length} tokens={O200kTokenCounter.Shared.CountTokens(json)} "
            + $"S={catalog.Sum(tool => ProviderToolControlOrderTests.SchemaStringLength(tool.Parameters))} "
            + $"depth={catalog.Max(tool => StrictChatToolSchemaTests.ObjectDepth(tool.Parameters))} "
            + $"{TerminalWriteDirective.CompleteArgument}={Count(TerminalWriteDirective.CompleteArgument)} "
            + $"{ProactiveProposal.Argument}={Count(ProactiveProposal.Argument)} "
            + $"{OfferDismissal}={Count(OfferDismissal)} "
            + $"sha256={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}";
    }

    private static bool Has(JsonElement parameters, string argument) =>
        parameters.TryGetProperty("properties", out var properties) && properties.TryGetProperty(argument, out _);

    private static string[] Baseline() =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ToolSchemas", "change-kinds.baseline"));
}
