using Orbit.Domain.Enums;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Grounding;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using System.Linq.Expressions;

namespace Orbit.Application.Tests.Chat;

public class GroundednessCheckerTests
{
    [Fact]
    public void Check_InventedNumber_FlagsClaim()
    {
        GroundednessChecker.Check("You are on a 12-day streak.", TurnFactSet.Empty)
            .Should().Equal(new GroundingViolation("Number", "12"));
    }

    [Theory]
    [InlineData("You completed 1234.5 minutes.", "en")]
    [InlineData("Você completou 1.234,50 minutos.", "pt-BR")]
    [InlineData("You completed 1,234.50 minutes.", "en")]
    [InlineData("Você completou 1234,5 minutos.", "pt-BR")]
    [InlineData("Você completou 1.234,50 minutos.", "en")]
    [InlineData("You completed 1,234.50 minutes.", "pt-BR")]
    public void Check_ReturnedNumber_AcceptsLocalizedFormatting(string text, string language)
    {
        var facts = Facts(new { total = 1234.5m });

        GroundednessChecker.Check(text, facts, language: language).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Você completou 1.234,50 minutos.", "en")]
    [InlineData("You completed 1,234.50 minutes.", "pt-BR")]
    public void Check_LocalizedNumberWithoutFacts_FlagsClaim(string text, string language)
    {
        GroundednessChecker.Check(text, TurnFactSet.Empty, language: language)
            .Should().ContainSingle().Which.Kind.Should().Be("Number");
    }

    [Theory]
    [InlineData("The deadline is April 3, 2026.")]
    [InlineData("O prazo é 3 de abril de 2026.")]
    [InlineData("O prazo é 03/04/2026.")]
    [InlineData("The deadline is 2026-04-03.")]
    public void Check_ReturnedDate_AcceptsProseAndNumericFormats(string text)
    {
        GroundednessChecker.Check(text, Facts(new { deadline = new DateOnly(2026, 4, 3) }))
            .Should().BeEmpty();
    }

    [Fact]
    public void Check_InventedDate_DoesNotAcceptRecombinedDateComponents()
    {
        var facts = Facts(new { deadline = new DateOnly(2026, 4, 3), count = 4 });

        GroundednessChecker.Check("O prazo é 4 de abril de 2026.", facts)
            .Should().ContainSingle().Which.Kind.Should().Be("Date");
    }

    [Fact]
    public void FiveHundredNames_MatchTheRegexBoundaryRulesOnTheReplyCorpus()
    {
        var names = Enumerable.Range(0, 500).Select(i => "Atividade " + i).Concat(["Yoga", "Yoga matinal", "Café", "💪 treino"]).ToArray();
        var index = new GroundingNameIndex(names);
        foreach (var reply in new[] { "Atividade 4 e Atividade 499.", "Yoga matinal e café.", "yogas e ATIVIDADE 40x", "💪 treino; Yoga", "No known names." })
        {
            var normalized = GroundingTokens.NormalizeName(reply);
            var expected = names.Select(GroundingTokens.NormalizeName).Where(name => System.Text.RegularExpressions.Regex.IsMatch(
                normalized, $@"(?<![\p{{L}}\p{{N}}]){System.Text.RegularExpressions.Regex.Escape(name)}(?![\p{{L}}\p{{N}}])"));
            GroundednessChecker.Check(reply, TurnFactSet.Empty, nameIndex: index).Where(value => value.Kind == "EntityName")
                .Select(value => value.Claim).Should().BeEquivalentTo(expected);
        }
    }

    [Fact]
    public void Check_Names_IgnoreCaseAndAccents()
    {
        var facts = Facts(new { title = "Meditação diária" });

        GroundednessChecker.Check("Seu hábito: MEDITACAO DIARIA.", facts, ["Meditação diária"])
            .Should().BeEmpty();
        GroundednessChecker.Check("Seu hábito: meditacao diaria.", TurnFactSet.Empty, ["Meditação diária"])
            .Should().ContainSingle().Which.Kind.Should().Be("EntityName");
    }

    [Fact]
    public void Check_UnknownQuotedEntity_FlagsName()
    {
        GroundednessChecker.Check("Seu hábito \"Natação\" está ativo.", TurnFactSet.Empty)
            .Should().Equal(new GroundingViolation("EntityName", "NATACAO"));
    }

    [Theory]
    [InlineData("The habit \"Morning walk\" is ready.", "Morning walk", true)]
    [InlineData("A meditacao diaria entrou.", "quero Meditação diária", true)]
    [InlineData("The habit \"Morning walk\" is ready.", "Morning walking", false)]
    [InlineData("The habit \"Morning walk\" is ready.", "Morning", false)]
    [InlineData("The habit \"Evening run\" is ready.", "Morning walk", false)]
    public void Check_AnswerWords_GroundOnlyTheNamesThatTheyHold(string text, string answer, bool grounded)
    {
        var violations = GroundednessChecker.Check(text, TurnFactSet.Empty, ["Meditação diária"], answerWords: [answer]);

        violations.Should().HaveCount(grounded ? 0 : 1);
    }

    [Theory]
    [InlineData("Hello! How can I help?")]
    [InlineData("Não tenho esses dados disponíveis.")]
    [InlineData("1. Open the menu.\n2. Choose your habit.")]
    [InlineData("")]
    [InlineData(null)]
    public void Check_NoToolsOrFactualClaims_Passes(string? text)
    {
        GroundednessChecker.Check(text, TurnFactSet.Empty).Should().BeEmpty();
    }

    [Fact]
    public void FromToolResults_FailedToolAndIds_DoNotAuthorizeClaims()
    {
        var facts = TurnFactSet.FromToolResults([
            new AiToolCallResult("query_habits", "call_1", false, null, "12 days", null, new { title = "Meditar" }),
            new AiToolCallResult("query_goals", "call_2", true, null, null, null, new { id = "1234", habit_id = 9876, count = 5 })]);

        facts.Facts.Should().Equal(new GroundingFact("Number", "5", "query_goals", "call_2"));
        GroundednessChecker.Check("You have 1234 habits.", facts).Should().NotBeEmpty();
    }

    [Fact]
    public void FromToolResults_SeparateTurns_DoNotShareFacts()
    {
        var firstTurn = Facts(new { streak = 12 });
        var nextTurn = TurnFactSet.FromToolResults([]);

        GroundednessChecker.Check("Your streak is 12 days.", firstTurn).Should().BeEmpty();
        GroundednessChecker.Check("Your streak is 12 days.", nextTurn).Should().NotBeEmpty();
    }

    [Fact]
    public async Task FromToolResults_RealHabitToolOutput_ProvidesNamesNumbersAndDates()
    {
        var userId = Guid.NewGuid();
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, userId, "Meditação diária", null, null,
            DueDate: new DateOnly(2026, 4, 3))).Value;
        var habits = Substitute.For<IGenericRepository<Habit>>();
        habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(new List<Habit> { habit }.AsReadOnly());
        habits.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(1)(new[] { habit }.AsQueryable()).ToArray());
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(userId, Arg.Any<CancellationToken>()).Returns(User.Create("Alex", "alex@example.com").Value);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(userId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
        var output = await new QueryHabitsTool(habits, users, dates, Substitute.For<IHabitScheduleLogReader>())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), userId, CancellationToken.None);
        var facts = TurnFactSet.FromToolResults([
            new AiToolCallResult("query_habits", "real_output", output.Success,
                output.EntityId, output.EntityName, output.Error, output.Payload)]);

        GroundednessChecker.Check("Você tem 1 hábito: \"meditacao diaria\", com prazo em 3 de abril de 2026.",
            facts, [habit.Title], "pt-BR").Should().BeEmpty();
        facts.Facts.Should().Contain(new GroundingFact("EntityName", "MEDITACAO DIARIA", "query_habits", "real_output"));
    }

    [Theory]
    [InlineData("21h30", "9:30 PM", "pt-BR")]
    [InlineData("23h", "11 PM", "pt-BR")]
    [InlineData("21:30", "21h30", "pt-BR")]
    [InlineData("9:30 PM", "21:30", "en")]
    public void Check_ReturnedTime_AcceptsEquivalentClockFormats(string source, string claim, string language)
    {
        GroundednessChecker.Check(claim, Facts(new { due_time = source }), language: language)
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("9 habits")]
    [InlineData("9:30 AM")]
    [InlineData("22:30")]
    public void Check_ReturnedTime_DoesNotAuthorizeDifferentTimesOrCounts(string claim)
    {
        GroundednessChecker.Check(claim, Facts(new { due_time = "21:30" }))
            .Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("٢١:٣٠")]
    [InlineData("21h٣٠")]
    public void Check_UnsupportedClockDigits_RemainUngroundedWithoutThrowing(string claim)
    {
        GroundednessChecker.Check(claim, TurnFactSet.Empty).Should().NotBeEmpty();
    }

    private static TurnFactSet Facts(object payload) => TurnFactSet.FromToolResults([
        new AiToolCallResult("query_habits", "call_1", true, null, null, null, payload)]);
}
