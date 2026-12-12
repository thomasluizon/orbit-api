using MediatR;
using Orbit.Application.Auth.Queries;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Auth.Commands;

/// <summary>
/// Creates or reuses an evaluation user and opens a session for it without an email code. The API
/// layer restricts the caller to a listed evaluation account on staging; the validator restricts the email.
/// </summary>
public record ProvisionEvalAccountCommand(string Email) : IRequest<Result<LoginResponse>>;

public class ProvisionEvalAccountCommandHandler(
    IAuthUserStore userStore,
    IUnitOfWork unitOfWork,
    IAuthSessionService authSessionService) : IRequestHandler<ProvisionEvalAccountCommand, Result<LoginResponse>>
{
    public Task<Result<LoginResponse>> Handle(ProvisionEvalAccountCommand request, CancellationToken cancellationToken)
    {
        var email = EvalAccountAccess.NormalizeEmail(request.Email);
        return unitOfWork.ExecuteInTransactionAsync(async transactionToken =>
        {
            var findResult = await AuthUserProvisioning.FindOrCreateUserAsync(
                userStore, email, email.Split('@')[0], "en", transactionToken);
            if (findResult.IsFailure)
                return findResult.PropagateError<LoginResponse>();

            var user = findResult.Value;
            if (user.IsDeactivated)
                return Result.Failure<LoginResponse>("Evaluation account is deactivated");

            await unitOfWork.SaveChangesAsync(transactionToken);

            var sessionResult = await authSessionService.CreateSessionAsync(user.Id, user.Email, transactionToken);
            if (sessionResult.IsFailure)
                return sessionResult.PropagateError<LoginResponse>();

            return Result.Success(new LoginResponse(
                user.Id, sessionResult.Value.AccessToken, user.Name, user.Email, false, sessionResult.Value.RefreshToken));
        }, cancellationToken);
    }
}
