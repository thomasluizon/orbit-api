using System.Linq.Expressions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

internal sealed class ProfileToolPipeline : IDisposable
{
    private readonly ServiceProvider provider;

    public User User { get; } = User.Create("Alex", "alex@example.com").Value;
    public IUnitOfWork UnitOfWork { get; } = Substitute.For<IUnitOfWork>();
    public IUserDateService UserDates { get; } = Substitute.For<IUserDateService>();
    public IMediator Mediator => provider.GetRequiredService<IMediator>();

    public ProfileToolPipeline()
    {
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(call.Arg<CancellationToken>()));
        UserDates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 5, 1));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<GetProfileQuery>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<GetProfileQuery>();
        services.AddSingleton(Repository([User]))
            .AddSingleton(Repository(new List<Habit>()))
            .AddSingleton(Repository(new List<ApiKey>()))
            .AddSingleton(Repository(new List<StreakFreeze>()))
            .AddSingleton(UnitOfWork)
            .AddSingleton(UserDates)
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(Substitute.For<IAppConfigService>())
            .AddSingleton(Substitute.For<IHabitLogReader>())
            .AddSingleton(Substitute.For<IUserStreakService>())
            .AddSingleton(Substitute.For<IIdempotencyContext>())
            .AddSingleton(Substitute.For<IIdempotencyStore>())
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton<ProfileStreakServices>();
        provider = services.BuildServiceProvider();
    }

    public void Dispose() => provider.Dispose();

    private static IGenericRepository<T> Repository<T>(List<T> rows) where T : Entity
    {
        var repository = Substitute.For<IGenericRepository<T>>();
        List<T> Matching(Expression<Func<T, bool>> predicate) => rows.Where(predicate.Compile()).ToList();
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.SingleOrDefault(row => row.Id == call.Arg<Guid>()));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).SingleOrDefault());
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).Count);
        return repository;
    }
}
