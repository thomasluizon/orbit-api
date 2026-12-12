using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public class ConversationEndpointHandlersTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latest_RequiresRecordingGate_AndScopesRequestToAccount(bool enabled)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(enabled ? new[] { FeatureFlagKeys.AiConversationRecording } : []);
        store.GetLatestAsync(user, conversation, 9, 4, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation, [], null));
        var result = await new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), Substitute.For<IGenericRepository<User>>()).Handle(new(user, conversation, 9, 4), default);
        result.IsSuccess.Should().Be(enabled);
        if (enabled) await store.Received(1).GetLatestAsync(user, conversation, 9, 4, Arg.Any<CancellationToken>());
        else
        {
            result.ErrorCode.Should().Be(ConversationErrors.NotFoundCode);
            await store.DidNotReceiveWithAnyArgs().GetLatestAsync(default, default, default, default);
        }
    }

    [Fact]
    public async Task Latest_ShowsAnOldStoredQuestionAnswerAsPlainLines()
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var stored = "{\"form\":\"question\",\"blockId\":\"" + Guid.NewGuid() + "\",\"title\":\"Plan\",\"questions\":["
            + "{\"id\":\"yes\",\"type\":\"yesNo\",\"prompt\":\"Ready?\"},"
            + "{\"id\":\"when\",\"type\":\"singleChoice\",\"prompt\":\"When?\",\"options\":[{\"id\":\"a\",\"label\":\"Morning\"},{\"id\":\"b\",\"label\":\"Evening\"}]}],"
            + "\"answers\":[{\"questionId\":\"yes\",\"boolean\":true},{\"questionId\":\"when\",\"selectedIds\":[\"b\"]}]}";
        var turns = new[]
        {
            new ConversationDisplayTurn(Guid.NewGuid(), 1, "user", DateTime.UtcNow, stored, null, "[]", null),
            new ConversationDisplayTurn(Guid.NewGuid(), 2, "user", DateTime.UtcNow, "{\"form\":\"question\" broken", null, "[]", null),
            new ConversationDisplayTurn(Guid.NewGuid(), 3, "user", DateTime.UtcNow, "Plain text", null, "[]", null)
        };
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        store.GetLatestAsync(user, conversation, null, 40, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation, turns, null));
        var result = await new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), Substitute.For<IGenericRepository<User>>())
            .Handle(new(user, conversation, ClientContext: new(Locale: "pt-BR")), default);
        result.Value.Turns[0].Content.Should().Be("Ready?\nSim\n\nWhen?\nEvening");
        result.Value.Turns[1].Content.Should().Be("{\"form\":\"question\" broken");
        result.Value.Turns[2].Content.Should().Be("Plain text");
    }

    [Theory]
    [InlineData("pt-BR", "Sim", false)]
    [InlineData("en", "Yes", false)]
    [InlineData("en", "Sim", true)]
    public async Task Latest_ReadsTheYesNoLanguageOfAnOldAnswerFromTheClientThenTheProfile(string profile, string expected, bool clientIsPortuguese)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var stored = "{\"form\":\"question\",\"questions\":[{\"id\":\"yes\",\"type\":\"yesNo\",\"prompt\":\"Ready?\"}],"
            + "\"answers\":[{\"questionId\":\"yes\",\"boolean\":true}]}";
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        store.GetLatestAsync(user, conversation, null, 40, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation,
            [new(Guid.NewGuid(), 1, "user", DateTime.UtcNow, stored, null, "[]", null)], null));
        var account = User.Create("Person", "history-language@example.com").Value;
        account.SetLanguage(profile);
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(user, Arg.Any<CancellationToken>()).Returns(account);
        var handler = new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), users);
        var client = clientIsPortuguese ? new AgentClientContext(Locale: "pt-BR") : null;
        var result = await handler.Handle(new(user, conversation, ClientContext: client), default);
        result.Value.Turns[0].Content.Should().Be("Ready?\n" + expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_MapsMissingAndDeletedConversations(bool exists)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var store = Substitute.For<IConversationTurnRecorder>();
        store.DeleteAsync(user, conversation, Arg.Any<CancellationToken>()).Returns(exists);
        var result = await new DeleteConversationCommandHandler(store).Handle(new(user, conversation), default);
        result.IsSuccess.Should().Be(exists);
        if (!exists) result.ErrorCode.Should().Be(ConversationErrors.NotFoundCode);
        await store.Received(1).DeleteAsync(user, conversation, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CloseBlock_TakesTheBlockLockBeforeTheStoreCloses()
    {
        var user = Guid.NewGuid();
        var block = Guid.NewGuid();
        var store = Substitute.For<IIssuedAiBlockStore>();
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(default));
        store.CloseAsync(block, user, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        (await new CloseChatBlockCommandHandler(store, work).Handle(new(user, block), default)).IsSuccess.Should().BeTrue();
        Received.InOrder(() =>
        {
            work.AcquireAdvisoryLockAsync($"astra-blocks:{user}", Arg.Any<CancellationToken>());
            store.CloseAsync(block, user, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        });
        new CloseChatBlockCommandValidator().Validate(new CloseChatBlockCommand(user, Guid.Empty)).IsValid.Should().BeFalse();
        new CloseChatBlockCommandValidator().Validate(new CloseChatBlockCommand(Guid.Empty, block)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(101, null, false)]
    [InlineData(40, 0L, false)]
    [InlineData(40, -1L, false)]
    [InlineData(1, null, true)]
    [InlineData(100, 3L, true)]
    public void LatestValidator_BoundsPageAndCursor(int size, long? before, bool accepted) =>
        new GetLatestConversationQueryValidator().Validate(new GetLatestConversationQuery(Guid.NewGuid(), null, before, size)).IsValid.Should().Be(accepted);

    [Fact]
    public void Validators_RequireAccountConversationAndImageTurnIdentifiers()
    {
        new GetLatestConversationQueryValidator().Validate(new GetLatestConversationQuery(Guid.Empty)).IsValid.Should().BeFalse();
        new GetLatestConversationQueryValidator().Validate(new GetLatestConversationQuery(Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse();
        new DeleteConversationCommandValidator().Validate(new DeleteConversationCommand(Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse();
        new DeleteConversationCommandValidator().Validate(new DeleteConversationCommand(Guid.Empty, Guid.NewGuid())).IsValid.Should().BeFalse();
        new GetConversationImageQueryValidator().Validate(new GetConversationImageQuery(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse();
    }
}
