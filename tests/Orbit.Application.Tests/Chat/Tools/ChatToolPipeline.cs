using System.Linq.Expressions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Auth.Services;
using Orbit.Application.Behaviors;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Common;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

internal sealed class ChatToolPipeline : IDisposable
{
    private readonly ServiceProvider provider;

    public User User { get; } = User.Create("Alex", "alex@example.com").Value;
    public IUnitOfWork UnitOfWork { get; } = Substitute.For<IUnitOfWork>();
    public IUserDateService UserDates { get; } = Substitute.For<IUserDateService>();
    public IGenericRepository<User> Users { get; }
    public List<Notification> Notifications { get; } = [];
    public List<PushSubscription> PushSubscriptions { get; } = [];
    public List<GoogleCalendarSyncSuggestion> Suggestions { get; } = [];
    public List<ChecklistTemplate> ChecklistTemplates { get; } = [];
    public IEmailService Email { get; } = Substitute.For<IEmailService>();
    public List<ApiKey> ApiKeys { get; } = [];
    public List<Referral> Referrals { get; } = [];
    public IPushNotificationService Push { get; } = Substitute.For<IPushNotificationService>();
    public ICalendarEventFetcher Calendar { get; } = Substitute.For<ICalendarEventFetcher>();
    public IMediator Mediator => provider.GetRequiredService<IMediator>();

    public ChatToolPipeline()
    {
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        Users = Repository([User]);
        Calendar.FetchAsync(default!, default, default, default, default).ReturnsForAnyArgs(new List<CalendarEventItem>());
        Calendar.ListCalendarsAsync(default!, default).ReturnsForAnyArgs([new CalendarListItem("primary", "Alex", "owner", true, null, true)]);
        var tokens = Substitute.For<IGoogleTokenService>();
        tokens.GetValidAccessTokenAsync(User, Arg.Any<CancellationToken>()).Returns("token");
        var syncLock = Substitute.For<ICalendarSyncLock>();
        syncLock.TryAcquireAsync(User.Id, Arg.Any<CancellationToken>()).Returns(true);
        var inbox = Substitute.For<INotificationInboxAggregateReader>();
        inbox.ReadAsync(User.Id, Arg.Any<CancellationToken>())
            .Returns(_ => new NotificationInboxAggregate(Notifications.Count(row => !row.IsRead), Notifications.Count, "r1"));
        UserDates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 5, 1));

        var appConfig = Substitute.For<IAppConfigService>();
        appConfig.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(1));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<GetProfileQuery>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<GetProfileQuery>();
        services.AddSingleton(Users)
            .AddSingleton(Repository(Notifications))
            .AddSingleton(Repository(PushSubscriptions))
            .AddSingleton(Repository(Suggestions))
            .AddSingleton(Repository(ChecklistTemplates))
            .AddSingleton(Email)
            .AddSingleton(Push)
            .AddSingleton(Calendar)
            .AddSingleton(tokens)
            .AddSingleton(syncLock)
            .AddSingleton(inbox)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<GetCalendarEventsRepositories>()
            .AddSingleton<CalendarAutoSyncDependencies>()
            .AddSingleton(Repository(new List<Habit>()))
            .AddSingleton(Repository(ApiKeys))
            .AddSingleton(Repository(Referrals))
            .AddSingleton(Options.Create(new FrontendSettings { BaseUrl = "https://useorbit.org" }))
            .AddSingleton(Substitute.For<IEmailChallengeStore>())
            .AddSingleton<EmailChallengeService>()
            .AddSingleton<ApiKeyManagementAuthorization>()
            .AddSingleton(Repository(new List<StreakFreeze>()))
            .AddSingleton(UnitOfWork)
            .AddSingleton(UserDates)
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(appConfig)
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
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IQueryable<T>, IQueryable<T>>>()(Matching(call.Arg<Expression<Func<T, bool>>>()).AsQueryable()).ToList());
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()));
        repository.When(x => x.AddAsync(Arg.Any<T>(), Arg.Any<CancellationToken>())).Do(call => rows.Add(call.Arg<T>()));
        repository.DeleteAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.RemoveAll(call.Arg<Expression<Func<T, bool>>>().Compile().Invoke));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).SingleOrDefault());
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Matching(call.Arg<Expression<Func<T, bool>>>()).Count);
        return repository;
    }
}
