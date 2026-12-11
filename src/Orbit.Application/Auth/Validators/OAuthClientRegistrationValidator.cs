using FluentValidation;
using Orbit.Application.Auth.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Auth.Validators;

public sealed class OAuthClientRegistrationValidator : AbstractValidator<RegisterOAuthClientCommand>
{
    public OAuthClientRegistrationValidator()
    {
        RuleFor(value => value.ClientName).NotEmpty().MaximumLength(OAuthClient.MaxNameLength);
        RuleFor(value => value.RedirectUris).NotEmpty().Must(uris => uris is { Length: <= 50 });
        RuleForEach(value => value.RedirectUris).Must(OAuthRedirectUri.IsValid);
    }
}
