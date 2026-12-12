using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Queries;

public sealed record GetLatestConversationQuery(Guid UserId, Guid? ConversationId = null, long? BeforeOrder = null, int PageSize = 40,
    AgentClientContext? ClientContext = null) : IRequest<Result<ConversationPage>>;

public sealed class GetLatestConversationQueryHandler(IConversationTurnRecorder store, IFeatureFlagService flags,
    SameTitleDetailWriter sameTitleDetail,
    IGenericRepository<User> users) : IRequestHandler<GetLatestConversationQuery, Result<ConversationPage>>
{
    public async Task<Result<ConversationPage>> Handle(GetLatestConversationQuery request, CancellationToken cancellationToken)
    {
        if (!(await flags.GetEnabledKeysForUserAsync(request.UserId, cancellationToken)).Contains(FeatureFlagKeys.AiConversationRecording))
            return Result.Failure<ConversationPage>(ConversationErrors.NotFound);
        var conversation = await store.GetLatestAsync(request.UserId, request.ConversationId, request.BeforeOrder, request.PageSize, cancellationToken);
        if (conversation is null)
            return Result.Failure<ConversationPage>(ConversationErrors.NotFound);
        var locale = request.ClientContext?.Locale;
        if (string.IsNullOrWhiteSpace(locale) && conversation.Turns.Any(AiQuestionAnswerText.IsStoredAnswer))
            locale = (await users.GetByIdAsync(request.UserId, cancellationToken))?.Language;
        var readable = conversation with
        {
            Turns = [.. conversation.Turns.Select(turn => AiQuestionAnswerText.IsStoredAnswer(turn)
                ? turn with { Content = AiQuestionAnswerText.ReadStored(turn.Content, locale) }
                : turn)]
        };
        return Result.Success(await sameTitleDetail.WriteAsync(request.UserId, readable, request.ClientContext, cancellationToken));
    }
}
