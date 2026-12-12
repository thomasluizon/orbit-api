using FluentValidation;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Common;

namespace Orbit.Application.Auth.Validators;

public class ProvisionEvalAccountCommandValidator : AbstractValidator<ProvisionEvalAccountCommand>
{
    public ProvisionEvalAccountCommandValidator()
    {
        RuleFor(x => x.Email)
            .Must(EvalAccountAccess.IsEvalEmail)
            .WithMessage("Email is not an evaluation account address");
    }
}
