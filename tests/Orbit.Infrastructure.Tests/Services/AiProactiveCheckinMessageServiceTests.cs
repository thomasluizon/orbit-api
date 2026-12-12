#pragma warning disable OPENAI001

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.AI;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class AiProactiveCheckinMessageServiceTests(ITestOutputHelper output)
{
    public static TheoryData<ProactiveTrigger, string> LocalesAndTriggers
    {
        get
        {
            var data = new TheoryData<ProactiveTrigger, string>();
            foreach (var trigger in Enum.GetValues<ProactiveTrigger>())
                foreach (var locale in new[] { "en", "pt-BR" }) data.Add(trigger, locale);
            return data;
        }
    }

    private static ProactiveFacts Facts(ProactiveTrigger trigger) => trigger switch
    {
        ProactiveTrigger.RestartAfterMiss => new(trigger, [], HadScheduledHabitsYesterday: true,
            HadPositiveLogsYesterday: false, HadRecentActivity: true),
        ProactiveTrigger.BusyCalendarDay => new(trigger, [], TimedEventCount: 4, TimedMinutes: 240),
        ProactiveTrigger.GoalBehind => new(trigger, [], GoalId: Guid.NewGuid(), GoalTitle: "Learn", TrackingStatus: "behind"),
        ProactiveTrigger.WeeklyReview => new(trigger, [], PeriodFrom: new(2030, 10, 7), PeriodTo: new(2030, 10, 13),
            TotalCompletions: 5, TotalScheduled: 7, BadHabitSlips: 0, PreviousCompletions: 3),
        _ => new(trigger, ["Read"], HabitCount: 2, CurrentStreak: 3, HasEstablishedStreak: true)
    };

    [Theory]
    [MemberData(nameof(LocalesAndTriggers))]
    public async Task EveryTriggerAndLocale_HasGroundedTemplateAndLocalizedAction(ProactiveTrigger trigger, string locale)
    {
        var facts = Facts(trigger);
        var service = Service(null);
        var result = await service.GenerateAsync(facts, locale, [], default);
        result.Text.Length.Should().BeLessThanOrEqualTo(140);
        result.ActionLabel.Should().NotBeNullOrWhiteSpace();
        result.ActionPrompt.Should().NotBeNullOrWhiteSpace();
        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
        if (locale == "pt-BR") result.Text.Should().NotContain("pronto");
    }

    [Theory]
    [InlineData("You have 99 habits still open today.")]
    [InlineData("You have -2 habits still open today.")]
    [InlineData("Upgrade your plan today.")]
    [InlineData("Seu plano Pro está pronto hoje.")]
    [InlineData("A habit is open. Pick one.")]
    [InlineData("A habit is open\nPick one.")]
    public async Task UngroundedOrInvalidSentence_UsesWholeTemplate(string candidate)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var result = await Service(candidate).GenerateAsync(facts, "en", [], default);
        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Fact]
    public async Task LongSentence_UsesTemplate()
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        (await Service(new string('a', 141) + ".").GenerateAsync(facts, "en", [], default)).Should()
            .Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("en", "{{habit:0|Read}} is still open today.", "\u201cRead\u201d is still open today.")]
    [InlineData("pt-BR", "Você tem 2 hábitos pendentes hoje.", "Você tem 2 hábitos pendentes hoje.")]
    public async Task GroundedSentence_UsesModelWithLowReasoning(string locale, string sentence, string expected)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        string? body = null;
        var service = Service(sentence, captureRequest: request => body = request);
        (await service.GenerateAsync(facts, locale, [], default)).Text.Should().Be(expected);
        using var document = JsonDocument.Parse(body!);
        var request = document.RootElement;
        request.GetProperty("model").GetString().Should().Be("gpt-6-luna");
        request.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("low");
        request.TryGetProperty("temperature", out _).Should().BeFalse();
        request.GetProperty("text").GetProperty("format").GetProperty("type").GetString().Should().Be("json_object");
        body.Should().Contain("Read");
        if (locale == "pt-BR") body.Should().Contain("masculine");
        else body.Should().NotContain("masculine");
        body.Should().Contain("{{habit:N|phrase}}").And.Contain("{{goal}}")
            .And.Contain("zero-based index").And.Contain("Outside the placeholders, never write a habit or goal title")
            .And.Contain("Never name anything that is not in the facts").And.Contain("AFTER the server substitutes")
            .And.Contain("A name, brand, product, app or loanword that people use as it is stays as written");
    }

    [Fact]
    public async Task GroundedMarkdownSentence_ReturnsPlainText()
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with { HabitTitles = ["Read *daily*"] };
        const string text = "**{{habit:0|your reading}}** is __still open__ today.";
        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, "en", [], default);

        result.Text.Should().Be("your reading is still open today.");
    }

    [Theory]
    [InlineData("en", "Between {{habit:0|Read}} and {{habit:1|Walk}}, choose your quiet finish without filling every gap.",
        "Between \u201cRead\u201d and \u201cWalk\u201d, choose your quiet finish without filling every gap.")]
    [InlineData("pt-BR", "Entre {{habit:0|a leitura}} e {{habit:1|a caminhada}}, escolha o que cabe nesta noite.",
        "Entre a leitura e a caminhada, escolha o que cabe nesta noite.")]
    public async Task NaturalSentence_WithOrdinaryWords_UsesModel(string locale, string sentence, string expected)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with
        {
            HabitTitles = locale == "pt-BR" ? ["Leitura", "Caminhada"] : ["Read", "Walk"]
        };
        var result = await Service(sentence, line: Line(sentence, facts)).GenerateAsync(facts, locale, facts.HabitTitles, default);

        result.Text.Should().Be(expected);
    }

    [Theory]
    [InlineData("pt-BR", "Choose your habit today", "Para esta noite, escolha o que combina com você: {{habit:0}}.")]
    [InlineData("en", "Escolha seu hábito hoje", "Choose what fits tonight: {{habit:0}}.")]
    public async Task ForeignHabitTitleInsideALine_IsRefusedWhenTheModelDoesNotSayItInThePhrase(string locale, string title, string text)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.EveningCheckin, [title], HabitCount: 1);

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, locale, facts.HabitTitles, default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
    }

    [Theory]
    [InlineData("pt-BR", "Choose your next step", "Para {{goal}}, escolha um passo que caiba no seu dia.")]
    [InlineData("en", "Escolha seu próximo passo", "For {{goal}}, choose a step that fits your day.")]
    public async Task ForeignGoalTitle_RendersQuotedAsItsOwnPhrase(string locale, string title, string text)
    {
        var facts = Facts(ProactiveTrigger.GoalBehind) with { GoalTitle = title };

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, locale, [title], default);

        result.Text.Should().Be(text.Replace("{{goal}}", "\u201c" + title + "\u201d", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en", "You can restart today with {{habit:0|your walk}}; yesterday had no positive logs, so no make-up is needed.")]
    [InlineData("en", "Yesterday had no positive logs, so restart today with {{habit:0|your walk}}; the other 4 can wait.")]
    [InlineData("pt-BR", "Como ontem ficou sem registros, hoje você pode recomeçar por {{habit:0|sua caminhada}}.")]
    public async Task InternalDataWordingReplay_UsesLocalizedTemplate(string locale, string text)
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss) with { HabitTitles = ["Morning walk"], HabitCount = 5 };

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, locale, facts.HabitTitles, default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
    }

    [Theory]
    [InlineData("en", "log")]
    [InlineData("en", "logs")]
    [InlineData("en", "logged")]
    [InlineData("en", "positive")]
    [InlineData("en", "make-up")]
    [InlineData("en", "facts")]
    [InlineData("en", "data")]
    [InlineData("pt-BR", "registro")]
    [InlineData("pt-BR", "registros")]
    [InlineData("pt-BR", "positivo")]
    [InlineData("pt-BR", "dados")]
    public async Task InternalDataWordInModelProse_UsesLocalizedTemplate(string locale, string word)
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss) with { HabitTitles = ["Morning walk"], HabitCount = 5 };
        var text = locale == "en"
            ? "For today, start with {{habit:0|your walk}} (" + word + ")."
            : "Para hoje, comece por {{habit:0|sua caminhada}} (" + word + ").";

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, locale, facts.HabitTitles, default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
    }

    [Theory]
    [InlineData("en", "Log meals", "This morning, start with {{habit:0}}.")]
    [InlineData("pt-BR", "Log meals", "Nesta manhã, comece por {{habit:0}}.")]
    [InlineData("pt-BR", "Rever registros", "Nesta manhã, comece por {{habit:0}}.")]
    public async Task InternalDataWordInHabitTitle_RendersQuotedInTheModelSentence(string locale, string title, string text)
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss) with { HabitTitles = [title], HabitCount = 1 };
        var line = text.Replace("{{habit:0}}", "{{habit:0|" + title + "}}", StringComparison.Ordinal);

        var result = await Service(line, line: Line(line, facts)).GenerateAsync(facts, locale, facts.HabitTitles, default);

        result.Text.Should().Be(text.Replace("{{habit:0}}", "\u201c" + title + "\u201d", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en", "Positive data", "For {{goal}}, choose a step that fits your day.")]
    [InlineData("pt-BR", "Dados positivos", "Para {{goal}}, escolha um passo que caiba no seu dia.")]
    public async Task InternalDataWordInGoalTitle_RendersQuotedInTheModelSentence(string locale, string title, string text)
    {
        var facts = Facts(ProactiveTrigger.GoalBehind) with { GoalTitle = title };

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, locale, [title], default);

        result.Text.Should().Be(text.Replace("{{goal}}", "\u201c" + title + "\u201d", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task Request_ExpressesRestartAsNextStepWithoutInternalDiagnostics(string locale)
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss) with { HabitTitles = ["Morning walk"], HabitCount = 5 };
        string? body = null;

        await Service(null, captureRequest: request => body = request).GenerateAsync(facts, locale, facts.HabitTitles, default);

        output.WriteLine(body);
        using var document = JsonDocument.Parse(body!);
        var messages = document.RootElement.GetProperty("input");
        var system = messages[0].GetProperty("content")[0].GetProperty("text").GetString()!;
        system.Should().Contain("Never mention data, logs, facts, or why this message was chosen");
        var prompt = messages[1].GetProperty("content")[0].GetProperty("text").GetString()!;
        prompt.Should().NotContain("HadPositiveLogsYesterday").And.NotContain("HadScheduledHabitsYesterday")
            .And.NotContain("HadRecentActivity").And.NotContain("positive logs").And.NotContain("make-up")
            .And.NotContain("making up for yesterday");
        prompt.Should().Contain("Only suggest starting again when yesterday's scheduled habits were left undone and the person was active recently")
            .And.Contain("Morning; offer a small first step for today, without explaining yesterday or asking the person to catch up");
    }

    [Theory]
    [InlineData("en", "English")]
    [InlineData("pt-BR", "Brazilian Portuguese")]
    public async Task Request_PrioritizesAccountLanguageOverFactAndInstructionLanguage(string locale, string languageName)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.EveningCheckin,
            [locale == "en" ? "Leitura" : "Journal"], HabitCount: 1);
        string? body = null;

        await Service(null, captureRequest: request => body = request).GenerateAsync(facts, locale, facts.HabitTitles, default);

        output.WriteLine(body);
        using var document = JsonDocument.Parse(body!);
        var messages = document.RootElement.GetProperty("input");
        messages[0].GetProperty("role").GetString().Should().Be("system");
        var system = messages[0].GetProperty("content")[0].GetProperty("text").GetString()!;
        system.Should().StartWith($"You are Orbit. Write ONLY in {languageName}.");
        system.Should().Contain("Do not infer the language from titles or from the language of these instructions");
        if (locale == "en") system.Should().NotContain("Portuguese").And.NotContain("você");
        else system.Should().Contain("masculine").And.Contain("você");
        messages[1].GetProperty("role").GetString().Should().Be("user");
        var prompt = messages[1].GetProperty("content")[0].GetProperty("text").GetString()!;
        prompt.Should().StartWith($"Write ONLY in {languageName}.")
            .And.EndWith($"Write ONLY in {languageName}.")
            .And.NotContain("Grounded fallback:");
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task EveningTemplate_NamesOpenHabitsAndSuppliedProgress(string locale)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with
        {
            HabitTitles = ["Read", "Walk", "Stretch", "Cook", "Write"],
            HabitCount = 5,
            TotalCompletions = 12
        };

        var result = await Service(null).GenerateAsync(facts, locale, [], default);

        result.Text.Should().Contain("\u201cRead\u201d").And.Contain("4");
        result.Text.Should().Contain("12");
        result.Text.Should().NotContain("Walk").And.NotContain("Stretch").And.NotContain("Cook").And.NotContain("Write");
        result.Text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxTextLength);
    }

    [Fact]
    public async Task ModelFailure_UsesTemplate()
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss);
        var service = Service(null, fail: true);
        (await service.GenerateAsync(facts, "pt-BR", [], default)).Should().Be(AiProactiveCheckinMessageService.Template(facts, "pt-BR"));
    }

    [Theory]
    [InlineData("Read and Swim are still open today.", "Read|Swim", "")]
    [InlineData("Read and Return are still open today.", "Read|Return", "")]
    [InlineData("Your goal Marathon needs attention today.", "", "Marathon")]
    [InlineData("Your goal Home needs attention today.", "", "Home")]
    [InlineData("Leitura e Natação cabem nesta noite.", "Leitura|Natação", "")]
    public async Task InventedTitle_InStructuredModelOutput_UsesWholeTemplate(string text, string habits, string goals)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var line = new AiProactiveCheckinMessageService.ProactiveLine(text,
            habits.Split('|', StringSplitOptions.RemoveEmptyEntries), goals.Split('|', StringSplitOptions.RemoveEmptyEntries));

        var result = await Service(text, line: line).GenerateAsync(facts, "en", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Fact]
    public async Task MissingTitleDeclarations_UsesWholeTemplate()
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var result = await Service("{{habit:0|Read}} fits tonight.",
            line: new("{{habit:0|Read}} fits tonight.", null, null)).GenerateAsync(facts, "en", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("Read and Swim are still open today.", "Read")]
    [InlineData("Your goal Marathon needs attention today.", "")]
    public async Task UndeclaredInventedTitle_UsesWholeTemplate(string text, string declaredHabit)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.EveningCheckin, ["Read"], HabitCount: 1);
        var line = new AiProactiveCheckinMessageService.ProactiveLine(text,
            string.IsNullOrEmpty(declaredHabit) ? [] : [declaredHabit], []);

        var result = await Service(text, line: line).GenerateAsync(facts, "en", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("{{habit:0|Read}} and Swim are still open today.")]
    [InlineData("Your goal Marathon needs attention today.")]
    [InlineData("{{habit:0|Read}} e Natação cabem nesta noite.")]
    public async Task UnknownProperName_UsesWholeTemplate(string text)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);

        var result = await Service(text).GenerateAsync(facts, "en", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("{{habit:0|Read}} and swim can fit tonight.", "Swim")]
    [InlineData("Your goal marathon needs attention today.", "Marathon")]
    [InlineData("{{habit:0|Read}} e natação cabem nesta noite.", "Natação")]
    [InlineData("{{habit:0|Read}} and SWIM can fit tonight.", "swim")]
    public async Task AccountTitleOutsideFacts_UsesWholeTemplate(string text, string accountTitle)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);

        var result = await Service(text).GenerateAsync(facts, "en", ["Read", accountTitle], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Fact]
    public async Task AccountTitleInsideLargerWord_DoesNotRejectNaturalProse()
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        const string text = "{{habit:0|Read}} can be your unhurried finish this evening.";

        var result = await Service(text).GenerateAsync(facts, "en", ["Read", "Hurry", "Even"], default);

        result.Text.Should().Be("\u201cRead\u201d can be your unhurried finish this evening.");
    }

    [Theory]
    [InlineData("{{habit:1|Read}} fits tonight.")]
    [InlineData("{{habit:-1|Read}} fits tonight.")]
    [InlineData("{{habit:01|Read}} fits tonight.")]
    [InlineData("{{habit:99999999999999999999|Read}} fits tonight.")]
    [InlineData("{{habit:x|Read}} fits tonight.")]
    [InlineData("{{goal}} fits tonight.")]
    [InlineData("{{goal:0}} fits tonight.")]
    [InlineData("{{other}} fits tonight.")]
    [InlineData("{{habit:0|Read} fits tonight.")]
    [InlineData("{{habit:0}} fits tonight.")]
    [InlineData("{{habit:0|}} fits tonight.")]
    public async Task InvalidPlaceholder_UsesWholeTemplate(string text)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);

        var result = await Service(text).GenerateAsync(facts, "en", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("read fits tonight.")]
    [InlineData("Start with READ tonight.")]
    [InlineData("Read fits tonight.")]
    [InlineData("{{habit:0|Read}} and read fit tonight.")]
    public async Task RawSuppliedTitle_UsesWholeTemplate(string text)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var line = new AiProactiveCheckinMessageService.ProactiveLine(text, ["Read"], []);

        var result = await Service(text, line: line).GenerateAsync(facts, "en", ["Read"], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Fact]
    public async Task GoalPlaceholder_SubstitutesLiteralTitle()
    {
        var facts = Facts(ProactiveTrigger.GoalBehind);
        const string text = "For {{goal}}, choose a smaller next step that fits your day.";

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, "en", ["Learn"], default);

        result.Text.Should().Be("For \u201cLearn\u201d, choose a smaller next step that fits your day.");
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task RawGoalTitle_UsesWholeTemplate(string language)
    {
        var facts = Facts(ProactiveTrigger.GoalBehind);
        const string text = "Learn can start with a smaller next step today.";

        var result = await Service(text, line: new(text, [], ["Learn"]))
            .GenerateAsync(facts, language, ["Learn"], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, language));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnglishPronounAndCalendarName_UsesModel(bool month)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var format = CultureInfo.GetCultureInfo("en").DateTimeFormat;
        var name = month ? format.GetMonthName(10) : format.GetDayName(DayOfWeek.Monday);
        var text = "For {{habit:0|Read}}, I can help you choose a " + name + " starting point.";

        var result = await Service(text).GenerateAsync(facts, "en", ["Read"], default);

        result.Text.Should().Be("For \u201cRead\u201d, I can help you choose a " + name + " starting point.");
    }

    [Theory]
    [InlineData("Ask Orbit to help you fit {{habit:0|Read}} into your evening.")]
    [InlineData("Open Orbit to choose where {{habit:0|Read}} fits tonight.")]
    public async Task AllowedBrandName_UsesModel(string text)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);

        var result = await Service(text).GenerateAsync(facts, "en", ["Read"], default);

        result.Text.Should().Be(text.Replace("{{habit:0|Read}}", "\u201cRead\u201d", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(65, true)]
    [InlineData(66, false)]
    public async Task LengthLimit_AppliesAfterSubstitution(int leadLength, bool expectModelLine)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin);
        var text = new string('a', leadLength) + " {{habit:0|" + new string('b', 60) + "}} fits tonight.";

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, "en", facts.HabitTitles, default);

        if (expectModelLine) result.Text.Should().HaveLength(ProactiveRules.MaxTextLength);
        else result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task LongLiteralTitles_KeepFallbackWithinLimitWithoutInventingShortNames(string locale)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with { HabitTitles = [new string('a', 200)], HabitCount = 1 };

        var result = await Service(null).GenerateAsync(facts, locale, [], default);

        result.Text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxTextLength);
        result.Text.Should().Contain("1");
        result.Text.Should().NotContain("aaaa");
    }

    [Theory]
    [InlineData("en", "yesterday")]
    [InlineData("pt-BR", "ontem")]
    public async Task RestartTemplate_RefersToMissOnlyWhenConfirmed(string locale, string yesterday)
    {
        var facts = Facts(ProactiveTrigger.RestartAfterMiss);
        (await Service(null).GenerateAsync(facts, locale, [], default)).Text.Should().Contain(yesterday);
        var unconfirmed = facts with { HadPositiveLogsYesterday = null };
        (await Service(null).GenerateAsync(unconfirmed, locale, [], default)).Text.Should().NotContain(yesterday);
    }

    [Fact]
    public async Task LiteralTitleNumbersAndPunctuation_DoNotGroundUnrelatedFigures()
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with { HabitTitles = ["Read 99 pages. Plan"], HabitCount = 1 };
        const string valid = "{{habit:0|reading}} can be your quiet finish tonight.";
        (await Service(valid, line: Line(valid, facts)).GenerateAsync(facts, "en", [], default)).Text.Should()
            .Be("reading can be your quiet finish tonight.");
        const string invented = "{{habit:0|reading}} and 99 more habits are still open.";
        (await Service(invented, line: Line(invented, facts)).GenerateAsync(facts, "en", [], default)).Should()
            .Be(AiProactiveCheckinMessageService.Template(facts, "en"));
    }

    [Theory]
    [InlineData("en", "{{habit:0|Psyllium 5g}} can fit your day.", "\u201cPsyllium 5g\u201d can fit your day.")]
    [InlineData("pt-BR", "{{habit:0|Psyllium 5g}} pode caber no seu dia.", "\u201cPsyllium 5g\u201d pode caber no seu dia.")]
    public async Task StoredTitleDigits_AreNotInventedFigures(string language, string text, string expected)
    {
        var facts = Facts(ProactiveTrigger.EveningCheckin) with { HabitTitles = ["Psyllium 5g"], HabitCount = 1 };
        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, language, facts.HabitTitles, default);
        result.Text.Should().Be(expected);
    }

    private const string OwnerWater = "Water - 1.18L";
    private const string OwnerEmail = "Change twitter founder account email";

    private static ProactiveFacts OwnerMorning() => new(ProactiveTrigger.MorningPlan, [OwnerWater, OwnerEmail], HabitCount: 2);

    [Fact]
    public async Task OwnerHabitsInPortuguese_ReadAsOneSentenceInPortugueseWithBrandKept()
    {
        var facts = OwnerMorning();
        const string recorded = "Para começar a manhã, comece com {{habit:0|seu litro de água}} e depois {{habit:1|alterar o email do Twitter}}.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", [OwnerWater, OwnerEmail], default);

        result.Text.Should().Be("Para começar a manhã, comece com seu litro de água e depois alterar o email do Twitter.");
        result.Text.Should().NotContain("Water").And.NotContain("Change");
    }

    [Theory]
    [InlineData("pt-BR", "Para começar a manhã, comece com {{habit:0}} e depois {{habit:1}}.")]
    [InlineData("pt-BR", "Para começar a manhã, comece com {{habit:0|seu litro de água}} e depois {{habit:1}}.")]
    [InlineData("en", "To start the morning, begin with {{habit:0}} and then {{habit:1}}.")]
    public async Task BarePlaceholder_UsesTheFallbackBecauseItWouldRenderTheRawTitle(string locale, string text)
    {
        var facts = OwnerMorning();

        var result = await Service(text, line: Line(text, facts))
            .GenerateAsync(facts, locale, [OwnerWater, OwnerEmail], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
    }

    [Fact]
    public async Task PhraseThatCopiesItsWholeTitle_RendersTheTitleQuotedAsItsOwnPhrase()
    {
        var facts = OwnerMorning();
        const string recorded = "Para começar a manhã, comece com {{habit:0|Water - 1.18L}} e depois {{habit:1|Change twitter founder account email}}.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", [OwnerWater, OwnerEmail], default);

        result.Text.Should().Be("Para começar a manhã, comece com \u201cWater - 1.18L\u201d e depois \u201cChange twitter founder account email\u201d.");
    }

    [Fact]
    public async Task PhraseThatOnlySharesWordsWithItsTitle_RendersUnchanged()
    {
        var facts = new ProactiveFacts(ProactiveTrigger.MorningPlan, ["Duolingo", "Read"], HabitCount: 2);
        const string recorded = "Para começar a manhã, abra {{habit:0|o Duolingo}} e depois {{habit:1|leia um pouco}}.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", facts.HabitTitles, default);

        result.Text.Should().Be("Para começar a manhã, abra o Duolingo e depois leia um pouco.");
    }

    [Fact]
    public async Task GoalPlaceholder_RendersTheGoalTitleQuotedAsItsOwnPhrase()
    {
        var facts = Facts(ProactiveTrigger.GoalBehind) with { GoalTitle = "Learn English" };
        const string recorded = "Para {{goal}}, escolha um passo que caiba no seu dia.";

        var result = await Service(recorded, line: Line(recorded, facts)).GenerateAsync(facts, "pt-BR", [facts.GoalTitle], default);

        result.Text.Should().Be("Para \u201cLearn English\u201d, escolha um passo que caiba no seu dia.");
    }

    [Theory]
    [InlineData("Water")]
    [InlineData("Email")]
    [InlineData("Twitter")]
    public async Task AccountTitleThatIsAWordOfAnAnsweredHabit_DoesNotRefuseTheLine(string otherAccountTitle)
    {
        var facts = OwnerMorning();
        const string recorded = "Para começar a manhã, comece com {{habit:0|seu litro de água}} e depois {{habit:1|alterar o email do Twitter}}.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", [OwnerWater, OwnerEmail, otherAccountTitle], default);

        result.Text.Should().Be("Para começar a manhã, comece com seu litro de água e depois alterar o email do Twitter.");
    }

    [Fact]
    public async Task BrandNameStaysInEnglishInsideAPortugueseLine()
    {
        var facts = new ProactiveFacts(ProactiveTrigger.MorningPlan, ["Duolingo streak"], HabitCount: 1);
        const string recorded = "Para começar a manhã, abra {{habit:0|o Duolingo}} e faça sua prática.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", facts.HabitTitles, default);

        result.Text.Should().Be("Para começar a manhã, abra o Duolingo e faça sua prática.");
    }

    [Fact]
    public async Task NumberOfTheNamedHabitTitle_MayAppearInItsPhraseWithEitherDecimalSeparator()
    {
        var facts = OwnerMorning();
        const string recorded = "Para começar a manhã, tome {{habit:0|1,18 L de água}} e depois {{habit:1|troque o email}}.";

        var result = await Service(recorded, line: Line(recorded, facts))
            .GenerateAsync(facts, "pt-BR", [OwnerWater, OwnerEmail], default);

        result.Text.Should().Be("Para começar a manhã, tome 1,18 L de água e depois troque o email.");
    }

    [Theory]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|sua leitura}} ou a Natação.", "Natação")]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|sua leitura e a natação}}.", "Natação")]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|Journal e Natação}}.", "Natação")]
    [InlineData("en", "For today, choose {{habit:0|your reading and the swim}}.", "Swim")]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|sua leitura}} e {{habit:1|a caminhada}}.", "")]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|sua leitura ou a Natação}}.", "")]
    [InlineData("pt-BR", "Para hoje, escolha {{habit:0|no diário com a Ana}}.", "")]
    public async Task LineThatNamesAHabitOutsideTheFacts_UsesTheFallback(string locale, string text, string otherAccountTitle)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.MorningPlan, ["Journal"], HabitCount: 1);
        var line = new AiProactiveCheckinMessageService.ProactiveLine(text,
            text.Contains("{{habit:1", StringComparison.Ordinal) ? ["Journal", "Walk"] : ["Journal"], []);
        string[] account = otherAccountTitle.Length == 0 ? ["Journal"] : ["Journal", otherAccountTitle];

        var result = await Service(text, line: line).GenerateAsync(facts, locale, account, default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, locale));
    }

    [Theory]
    [InlineData("Para hoje, comece com {{habit:0|seus 99 minutos de leitura}}.")]
    [InlineData("Para hoje, comece com {{habit:0| }}.")]
    [InlineData("Para hoje, comece com {{habit:0|ler. Depois descansar}}.")]
    [InlineData("Para hoje, comece com {{habit:0|plano premium}}.")]
    [InlineData("Para hoje, comece com {{habit:0|os registros}}.")]
    public async Task UngroundedOrUnsafePhrase_UsesTheFallback(string text)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.MorningPlan, ["Journal"], HabitCount: 1);

        var result = await Service(text, line: Line(text, facts)).GenerateAsync(facts, "pt-BR", ["Journal"], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "pt-BR"));
    }

    [Fact]
    public async Task RefusedLine_LogsTheTriggerAndTheReasonWithoutTheTitles()
    {
        var facts = OwnerMorning();
        const string text = "Para hoje, comece com {{habit:0|seu litro de água}} e a Natação.";
        var logger = new CapturingLogger();
        var client = new ResponsesClient(new ApiKeyCredential("test-key"), new ResponsesClientOptions
        {
            Endpoint = new Uri("https://orbit.test/v1"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(new HttpClient(new ResponseHandler(
                JsonSerializer.Serialize(Line(text, facts)), null, false)))
        });
        var completion = new AiCompletionClient(client, NullLogger<AiCompletionClient>.Instance, Substitute.For<IAiUsageRecorder>());
        var service = new AiProactiveCheckinMessageService(AiBudgetTestDouble.Wrap(completion), logger);

        await service.GenerateAsync(facts, "pt-BR", [OwnerWater, OwnerEmail], default);

        logger.Entries.Should().ContainSingle().Which.Should().Be(
            (LogLevel.Warning, "Proactive text refused for MorningPlan because of unknown-name; using grounded template"));
    }

    private sealed class CapturingLogger : ILogger<AiProactiveCheckinMessageService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Theory]
    [InlineData("pt-BR", "Para começar a manhã, escolha o que cabe: \u201cWater - 1.18L\u201d e mais 1.")]
    [InlineData("en", "This morning, choose your starting point: \u201cWater - 1.18L\u201d and 1 more.")]
    public void OwnerMorningFallback_QuotesTheTitleAsItsOwnPhraseAndCountsTheRest(string locale, string expected) =>
        AiProactiveCheckinMessageService.Template(OwnerMorning(), locale).Text.Should().Be(expected);

    [Theory]
    [MemberData(nameof(LocalesAndTriggers))]
    public void Fallback_IsOneSentenceThatNeverPutsARawTitleInsideTheLanguageOfTheApp(ProactiveTrigger trigger, string locale)
    {
        var facts = Facts(trigger) with
        {
            HabitTitles = locale == "pt-BR" ? [OwnerWater, OwnerEmail] : ["Ler 10 páginas", "Alterar o email do Twitter"],
            HabitCount = 2,
            GoalTitle = trigger == ProactiveTrigger.GoalBehind ? (locale == "pt-BR" ? "Learn English" : "Aprender inglês") : null,
            TotalCompletions = trigger == ProactiveTrigger.EveningCheckin ? 1 : null
        };

        var text = AiProactiveCheckinMessageService.Template(facts, locale).Text;

        text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxTextLength);
        System.Text.RegularExpressions.Regex.Matches(text, @"[.!?](?:\s|$)").Should().HaveCount(1);
        foreach (var title in facts.HabitTitles.Append(facts.GoalTitle ?? string.Empty).Where(t => t.Length > 0))
            if (text.Contains(title, StringComparison.Ordinal))
                text.Should().Contain("\u201c" + title + "\u201d", "a title that another language wrote stays a quoted phrase of its own");
        text.Should().NotContain(facts.HabitTitles[^1]);
    }

    internal static AiProactiveCheckinMessageService.ProactiveLine Line(string? text, ProactiveFacts facts) => new(text,
        facts.HabitTitles.Where((_, index) => text is not null && System.Text.RegularExpressions.Regex.IsMatch(text,
            @"\{\{habit:" + index.ToString(CultureInfo.InvariantCulture) + @"[|}]")).ToArray(),
        facts.GoalTitle is not null && text?.Contains("{{goal}}", StringComparison.Ordinal) == true ? [facts.GoalTitle] : []);

    internal static AiProactiveCheckinMessageService Service(string? text,
        AiProactiveCheckinMessageService.ProactiveLine? line = null, Action<string>? captureRequest = null, bool fail = false)
    {
        var client = new ResponsesClient(new ApiKeyCredential("test-key"), new ResponsesClientOptions
        {
            Endpoint = new Uri("https://orbit.test/v1"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(new HttpClient(new ResponseHandler(
                JsonSerializer.Serialize(line ?? Line(text, Facts(ProactiveTrigger.EveningCheckin))), captureRequest, fail)))
        });
        var completion = new AiCompletionClient(client, NullLogger<AiCompletionClient>.Instance, Substitute.For<IAiUsageRecorder>());
        return new(AiBudgetTestDouble.Wrap(completion), NullLogger<AiProactiveCheckinMessageService>.Instance);
    }

    private sealed class ResponseHandler(string content, Action<string>? captureRequest, bool fail) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fail) throw new HttpRequestException("Unavailable");
            captureRequest?.Invoke(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(ResponsesTestData.Text(content), Encoding.UTF8, "application/json")
            };
        }
    }

    [Theory]
    [InlineData("en", 1, "With 1 habit done today, choose what fits tonight: \u201cRead\u201d.")]
    [InlineData("en", 0, "Choose what fits tonight: \u201cRead\u201d.")]
    [InlineData("pt-BR", 1, "Você já concluiu 1 hábito hoje; para a noite, escolha o que cabe: \u201cRead\u201d.")]
    [InlineData("pt-BR", 0, "Hoje à noite, escolha o que cabe: \u201cRead\u201d.")]
    public void EveningTemplate_NamesOneCompletionInTheSingularAndOmitsZero(string locale, int completions, string expected)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.EveningCheckin, ["Read"], HabitCount: 1, TotalCompletions: completions);

        AiProactiveCheckinMessageService.Template(facts, locale).Text.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", 1, "With 1 event today, choose a gap before fitting in a habit.")]
    [InlineData("pt-BR", 1, "Com 1 evento hoje, escolha um intervalo antes de encaixar um hábito.")]
    [InlineData("pt-BR", 3, "Com 3 eventos hoje, escolha um intervalo antes de encaixar um hábito.")]
    public void BusyDayTemplate_AgreesWithTheEventCount(string locale, int events, string expected)
    {
        var facts = new ProactiveFacts(ProactiveTrigger.BusyCalendarDay, [], TimedEventCount: events, TimedMinutes: 60);

        AiProactiveCheckinMessageService.Template(facts, locale).Text.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", "Learn", "For the goal \u201cLearn\u201d, choose a smaller next step that fits your day.", "Look at my goal \"Learn\" and help me choose the next step based on its current progress.")]
    [InlineData("en", " ", "For your goal, choose a smaller next step that fits your day.", "Look at my goal and help me choose the next step based on its current progress.")]
    [InlineData("pt-BR", null, "Para sua meta, escolha um próximo passo menor que caiba no seu dia.", "Veja minha meta e me ajude a escolher o próximo passo com base no progresso atual.")]
    public void GoalTemplate_NamesTheGoalAndNeverItsId(string locale, string? title, string expectedText, string expectedPrompt)
    {
        var goalId = Guid.NewGuid();
        var facts = new ProactiveFacts(ProactiveTrigger.GoalBehind, [], GoalId: goalId, GoalTitle: title, TrackingStatus: "behind");

        var message = AiProactiveCheckinMessageService.Template(facts, locale);

        message.Text.Should().Be(expectedText);
        message.ActionPrompt.Should().Be(expectedPrompt).And.NotContain(goalId.ToString());
    }

    private static ProactiveFacts Weekly(int? previous = 9, int done = 12, int scheduled = 20) => new(ProactiveTrigger.WeeklyReview,
        ["Water", "Read"], PeriodFrom: new(2030, 10, 7), PeriodTo: new(2030, 10, 13), TotalCompletions: done, TotalScheduled: scheduled,
        BadHabitSlips: 0, PreviousCompletions: previous, WeekHabits: [new(3, 7, 6), new(7, 7, 2)]);

    [Theory]
    [InlineData("en", 9, 12, 20, "Last week you did 12 of 20 scheduled habits, against 9 the week before; choose what to keep or adjust.")]
    [InlineData("pt-BR", 9, 12, 20, "Na semana passada você fez 12 de 20 hábitos previstos, contra 9 na anterior; escolha o que manter ou ajustar.")]
    [InlineData("pt-BR", null, 1, 1, "Na semana passada você fez 1 de 1 hábito previsto; escolha o que manter ou ajustar.")]
    [InlineData("en", null, 0, 7, "Last week you did 0 of 7 scheduled habits; choose what to keep or adjust.")]
    public void WeeklyTemplate_NamesTheCountsAndTheChangeFromTheWeekBefore(string locale, int? previous, int done, int scheduled, string expected) =>
        AiProactiveCheckinMessageService.Template(Weekly(previous, done, scheduled), locale).Text.Should().Be(expected);

    [Theory]
    [InlineData("en", "From October 7 to October 13, choose what to keep or adjust.", "Show my weekly retrospective from October 7 to October 13.")]
    [InlineData("pt-BR", "Da semana de 7 de outubro a 13 de outubro, escolha o que manter ou ajustar.", "Mostre minha retrospectiva da semana de 7 de outubro a 13 de outubro.")]
    public void WeeklyTemplate_WithoutCountsNamesTheDays(string locale, string expectedText, string expectedPrompt)
    {
        var message = AiProactiveCheckinMessageService.Template(Weekly() with { TotalCompletions = null, TotalScheduled = null }, locale);

        message.Text.Should().Be(expectedText);
        message.ActionPrompt.Should().Be(expectedPrompt);
    }

    public static TheoryData<ProactiveFacts, string, string> EveryTemplateBranch => new()
    {
        { new(ProactiveTrigger.RestartAfterMiss, [], HabitCount: 3, HadScheduledHabitsYesterday: true, HadPositiveLogsYesterday: false, HadRecentActivity: true), "en", "This morning, choose a starting point: 3 habits; no need to make up for yesterday." },
        { new(ProactiveTrigger.RestartAfterMiss, [], HabitCount: 3, HadScheduledHabitsYesterday: true, HadPositiveLogsYesterday: false, HadRecentActivity: true), "pt-BR", "Hoje de manhã, comece pelo que cabe: 3 hábitos; sem precisar compensar ontem." },
        { new(ProactiveTrigger.RestartAfterMiss, [], HabitCount: 3), "en", "This morning, choose a starting point: 3 habits." },
        { new(ProactiveTrigger.RestartAfterMiss, [], HabitCount: 3), "pt-BR", "Hoje de manhã, escolha por onde começar: 3 hábitos." },
        { new(ProactiveTrigger.EveningCheckin, ["Read"], HabitCount: 1), "en", "Choose what fits tonight: \u201cRead\u201d." },
        { new(ProactiveTrigger.EveningCheckin, ["Read"], HabitCount: 1), "pt-BR", "Hoje à noite, escolha o que cabe: \u201cRead\u201d." },
        { new(ProactiveTrigger.BusyCalendarDay, [], TimedEventCount: 4), "en", "With 4 events today, choose a gap before fitting in a habit." },
        { new(ProactiveTrigger.BusyCalendarDay, [], TimedEventCount: 4), "pt-BR", "Com 4 eventos hoje, escolha um intervalo antes de encaixar um hábito." },
        { new(ProactiveTrigger.GoalBehind, [], GoalTitle: "Learn"), "en", "For the goal \u201cLearn\u201d, choose a smaller next step that fits your day." },
        { new(ProactiveTrigger.GoalBehind, [], GoalTitle: "Learn"), "pt-BR", "Para a meta \u201cLearn\u201d, escolha um próximo passo menor que caiba no seu dia." },
        { Weekly(), "en", "Last week you did 12 of 20 scheduled habits, against 9 the week before; choose what to keep or adjust." },
        { Weekly(), "pt-BR", "Na semana passada você fez 12 de 20 hábitos previstos, contra 9 na anterior; escolha o que manter ou ajustar." },
        { new(ProactiveTrigger.MorningPlan, ["Read", "Run"], HabitCount: 2), "en", "This morning, choose your starting point: \u201cRead\u201d and 1 more." },
        { new(ProactiveTrigger.MorningPlan, ["Read", "Run"], HabitCount: 2), "pt-BR", "Para começar a manhã, escolha o que cabe: \u201cRead\u201d e mais 1." }
    };

    [Theory]
    [MemberData(nameof(EveryTemplateBranch))]
    public void EveryTemplateBranch_NamesARealFactInTheAppLanguage(ProactiveFacts facts, string locale, string expected)
    {
        var text = AiProactiveCheckinMessageService.Template(facts, locale).Text;

        text.Should().Be(expected);
        text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxTextLength);
        (text.Any(char.IsDigit) || facts.HabitTitles.Append(facts.GoalTitle ?? "-").Any(text.Contains) || text.Contains("ontem")).Should().BeTrue("the line names a fact");
        if (locale == "pt-BR") text.Should().NotContainAny("Last week", "choose", "This morning", "With ");
    }

    [Theory]
    [InlineData("pt-BR", "Sua {{habit:0|água}} caiu de 6 para 3 dias na semana de 7 a 13 de outubro.", "Sua água caiu de 6 para 3 dias na semana de 7 a 13 de outubro.")]
    [InlineData("pt-BR", "Seu {{habit:1|hábito de leitura}} foi a 7 de 7 dias; mantenha-o.", "Seu hábito de leitura foi a 7 de 7 dias; mantenha-o.")]
    public async Task WeeklyModelLine_MayUseTheHabitNumbersAndTheDaysOfThePeriod(string locale, string candidate, string expected)
    {
        var facts = Weekly() with { WeekHabits = [new(3, 7, 6), new(7, 7, 2)] };

        var result = await Service(candidate, line: Line(candidate, facts)).GenerateAsync(facts, locale, ["Water", "Read"], default);

        result.Text.Should().Be(expected);
    }

    [Theory]
    [InlineData("Na semana de 20 a 26 de outubro você fez 12 de 20 hábitos.")]
    [InlineData("Na semana de 7 a 13 de outubro você fez 15 de 20 hábitos.")]
    public async Task WeeklyModelLine_RefusesADayOutsideThePeriodAndAnInventedCount(string candidate)
    {
        var facts = Weekly();

        var result = await Service(candidate, line: Line(candidate, facts)).GenerateAsync(facts, "pt-BR", [], default);

        result.Should().Be(AiProactiveCheckinMessageService.Template(facts, "pt-BR"));
    }

    [Theory]
    [InlineData("en", "Get back to a habit")]
    [InlineData("pt-BR", "Retomar um hábito")]
    public void RestartTemplate_LabelsARealMissAsGettingBack(string locale, string expectedLabel) =>
        AiProactiveCheckinMessageService.Template(Facts(ProactiveTrigger.RestartAfterMiss), locale).ActionLabel.Should().Be(expectedLabel);
}

/// <summary>Replays <c>evals/astra/proactive-line.json</c> against the real template and the real guard, with no provider call.</summary>
public sealed class ProactiveLineEvalTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static JsonElement[] Cases() => [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "AstraDates", "proactive-line.json"))).RootElement.GetProperty("cases").EnumerateArray()];

    public static TheoryData<string> CaseIds => [.. Cases().Select(c => c.GetProperty("id").GetString()!)];

    [Theory]
    [MemberData(nameof(CaseIds))]
    public async Task Case_NamesARealFactInOneSentenceOfAtMost140Characters(string id)
    {
        var eval = Cases().Single(c => c.GetProperty("id").GetString() == id);
        var language = eval.GetProperty("language").GetString()!;
        var facts = eval.GetProperty("facts").Deserialize<ProactiveFacts>(Json)!;
        var modelLine = eval.GetProperty("modelLine").GetString()!;
        var template = AiProactiveCheckinMessageService.Template(facts, language).Text;
        var service = AiProactiveCheckinMessageServiceTests.Service(modelLine, line: AiProactiveCheckinMessageServiceTests.Line(modelLine, facts));
        var accepted = (await service.GenerateAsync(facts, language, facts.HabitTitles.ToList(), default)).Text;

        accepted.Should().NotBe(template, "the real guard accepts the model line");
        foreach (var text in new[] { template, accepted })
        {
            text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxTextLength);
            System.Text.RegularExpressions.Regex.Matches(text, @"[.!?](?:\s|$)").Should().HaveCount(1);
        }
        (template.Any(char.IsDigit) || facts.HabitTitles.Any(template.Contains)).Should().BeTrue("the template names a fact");
        eval.GetProperty("factsNamed").EnumerateArray().Any(f => accepted.Contains(f.GetString()!)).Should().BeTrue("the model line names a fact");
    }
}
