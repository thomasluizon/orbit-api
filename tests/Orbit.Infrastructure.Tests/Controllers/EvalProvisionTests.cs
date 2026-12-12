using System.Reflection;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Orbit.Api.Authorization;
using Orbit.Api.Controllers;
using Orbit.Api.RateLimiting;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Queries;
using Orbit.Application.Auth.Validators;
using Orbit.Application.Behaviors;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public class EvalProvisionTests
{
    private const string ValidEmail = "thomaslrgregorio+orbit-eval-2@gmail.com";

    private static EvalProvisionController CreateController(string environmentName, ISender sender)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        return new EvalProvisionController(sender, environment);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Custom")]
    public async Task Provision_OutsideStaging_ReturnsNotFoundAndSendsNothing(string environmentName)
    {
        var sender = Substitute.For<ISender>();

        var result = await CreateController(environmentName, sender)
            .Provision(new EvalProvisionController.ProvisionEvalAccountRequest(ValidEmail), CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        await sender.DidNotReceiveWithAnyArgs().Send(default(ProvisionEvalAccountCommand)!, default);
    }

    [Fact]
    public async Task Provision_OnStaging_ReturnsTheSessionOfTheCommand()
    {
        var sender = Substitute.For<ISender>();
        var login = new LoginResponse(Guid.NewGuid(), "access", "Eval", ValidEmail, false, "refresh");
        sender.Send(Arg.Is<ProvisionEvalAccountCommand>(command => command.Email == ValidEmail), Arg.Any<CancellationToken>())
            .Returns(Result.Success(login));

        var result = await CreateController("Staging", sender)
            .Provision(new EvalProvisionController.ProvisionEvalAccountRequest(ValidEmail), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(login);
    }

    [Fact]
    public void Controller_RequiresTheEvalAccountPolicyAndJwtSchemeAndIsRateLimited()
    {
        var controller = typeof(EvalProvisionController);
        var authorization = controller.GetCustomAttribute<AuthorizeAttribute>()!;
        authorization.Policy.Should().Be(EvalAccountRequirement.PolicyName);
        authorization.AuthenticationSchemes.Should().Be("JwtBearer");
        controller.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
        controller.GetMethod(nameof(EvalProvisionController.Provision))!
            .GetCustomAttribute<DistributedRateLimitAttribute>().Should().NotBeNull();
    }

    [Theory]
    [InlineData("thomaslrgregorio+orbit-eval-1@gmail.com", true)]
    [InlineData("  ThomasLrGregorio+Orbit-Eval-12@Gmail.com ", true)]
    [InlineData("thomaslrgregorio+orbit-eval-0@gmail.com", false)]
    [InlineData("thomaslrgregorio+orbit-eval-100@gmail.com", false)]
    [InlineData("thomaslrgregorio+orbit-eval-a@gmail.com", false)]
    [InlineData("thomaslrgregorio@gmail.com", false)]
    [InlineData("other+orbit-eval-2@gmail.com", false)]
    [InlineData("thomaslrgregorio+orbit-eval-2@example.com", false)]
    [InlineData("x@thomaslrgregorio+orbit-eval-2@gmail.com", false)]
    [InlineData("thomaslrgregorio+orbit-eval-2@gmail.com\nx", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Validator_AcceptsOnlyTheEvalEmailPattern(string? email, bool expected)
    {
        new ProvisionEvalAccountCommandValidator().Validate(new ProvisionEvalAccountCommand(email!)).IsValid.Should().Be(expected);
    }

    private static (IMediator Mediator, IAuthUserStore Store, IAuthSessionService Sessions) CreatePipeline()
    {
        var store = Substitute.For<IAuthUserStore>();
        store.UpsertAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<User>());
        var sessions = Substitute.For<IAuthSessionService>();
        sessions.CreateSessionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("access-token", "refresh-token")));
        var unit = Substitute.For<IUnitOfWork>();
        unit.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<LoginResponse>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result<LoginResponse>>>>()(call.Arg<CancellationToken>()));
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(sessions);
        services.AddSingleton(unit);
        services.AddValidatorsFromAssemblyContaining<ProvisionEvalAccountCommandValidator>();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<ProvisionEvalAccountCommand>();
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IMediator>(), store, sessions);
    }

    [Fact]
    public async Task Command_WithAnEvalEmail_CreatesTheUserAndReturnsASession()
    {
        var (mediator, store, sessions) = CreatePipeline();

        var result = await mediator.Send(new ProvisionEvalAccountCommand("  " + ValidEmail.ToUpperInvariant()));

        result.IsSuccess.Should().BeTrue();
        result.Value.Email.Should().Be(ValidEmail);
        result.Value.Token.Should().Be("access-token");
        result.Value.RefreshToken.Should().Be("refresh-token");
        result.Value.UserId.Should().NotBe(Guid.Empty);
        await store.Received(1).UpsertAsync(Arg.Is<User>(user => user.Email == ValidEmail), Arg.Any<CancellationToken>());
        await sessions.Received(1).CreateSessionAsync(result.Value.UserId, ValidEmail, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("someone@gmail.com")]
    [InlineData("thomaslrgregorio@gmail.com")]
    [InlineData("thomaslrgregorio+orbit-eval-2@example.com")]
    public async Task Command_WithAnotherEmail_FailsBeforeAnyUserOrSessionIsCreated(string email)
    {
        var (mediator, store, sessions) = CreatePipeline();

        var act = () => mediator.Send(new ProvisionEvalAccountCommand(email));

        await act.Should().ThrowAsync<ValidationException>();
        await store.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default);
        await sessions.DidNotReceiveWithAnyArgs().CreateSessionAsync(default, default!, default);
    }
}
