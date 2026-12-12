using System.Linq.Expressions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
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

internal sealed class ProfileNotificationCalendarPipeline : IDisposable
{
    private readonly ServiceCollection services = new();
    private readonly ServiceProvider provider;

    public ProfileNotificationCalendarPipeline()
    {
        User = User.Create("Alex", "alex@example.com").Value;
        User.GrantLifetimePro();

        Users = Repository([User]);
        Repository(NotificationRows);
        Repository(PushRows);
        Repository(SuggestionRows);
        Repository<Habit>([]);
        Repository<ApiKey>([]);
        Repository<StreakFreeze>([]);
        ConfigurePorts();
        services.AddLogging();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<GetProfileQuery>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<GetProfileQuery>();
        services.AddSingleton(TimeProvider.System).AddSingleton<IPayGateService, PayGateService>();
        services.AddSingleton<ProfileStreakServices>().AddSingleton<GetCalendarEventsRepositories>()
            .AddSingleton<CalendarAutoSyncDependencies>();
        provider = services.BuildServiceProvider();
    }

    public IMediator Mediator => provider.GetRequiredService<IMediator>();
    public User User { get; }
    public List<Notification> NotificationRows { get; } = [];
    public List<PushSubscription> PushRows { get; } = [];
    public List<GoogleCalendarSyncSuggestion> SuggestionRows { get; } = [];
    public IGenericRepository<User> Users { get; }
    public IUnitOfWork UnitOfWork { get; } = Substitute.For<IUnitOfWork>();
    public ICalendarEventFetcher EventFetcher { get; } = Substitute.For<ICalendarEventFetcher>();
    public IPushNotificationService Push { get; } = Substitute.For<IPushNotificationService>();

    public void ConnectGoogle() =>
        User.SetGoogleTokens("access", "refresh", DateTime.UtcNow.AddHours(1));

    public void Dispose() => provider.Dispose();

    private void ConfigurePorts()
    {
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        UnitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(call.Arg<CancellationToken>()));

        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(User.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 6, 1));
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(User.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        var inbox = Substitute.For<INotificationInboxAggregateReader>();
        inbox.ReadAsync(User.Id, Arg.Any<CancellationToken>()).Returns(new NotificationInboxAggregate(0, 0, "revision"));
        var google = Substitute.For<IGoogleTokenService>();
        google.GetValidAccessTokenAsync(Arg.Any<User>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<User>().GoogleAccessToken);
        var syncLock = Substitute.For<ICalendarSyncLock>();
        syncLock.TryAcquireAsync(User.Id, Arg.Any<CancellationToken>()).Returns(true);
        EventFetcher.FetchAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<DateTime?>(),
            Arg.Any<CancellationToken>(), Arg.Any<CalendarReadWindow?>()).Returns(new List<CalendarEventItem>());
        EventFetcher.ListCalendarsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new List<CalendarListItem>());

        services.AddSingleton(UnitOfWork).AddSingleton(EventFetcher).AddSingleton(Push)
            .AddSingleton(dates).AddSingleton(flags).AddSingleton(inbox).AddSingleton(google).AddSingleton(syncLock)
            .AddSingleton(Substitute.For<IAppConfigService>())
            .AddSingleton(Substitute.For<IHabitLogReader>())
            .AddSingleton(Substitute.For<IUserStreakService>())
            .AddSingleton(Substitute.For<IIdempotencyContext>())
            .AddSingleton(Substitute.For<IIdempotencyStore>());
    }

    private IGenericRepository<T> Repository<T>(List<T> rows) where T : Entity
    {
        var repository = Substitute.For<IGenericRepository<T>>();
        Func<T, bool> Match(NSubstitute.Core.CallInfo call) => call.Arg<Expression<Func<T, bool>>>().Compile();
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.SingleOrDefault(row => row.Id == call.Arg<Guid>()));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(),
                Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.SingleOrDefault(Match(call)));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(Match(call)).ToList());
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(),
                Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(Match(call)).ToList());
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(Match(call)).ToList());
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.Count(Match(call)));
        repository.AddAsync(Arg.Any<T>(), Arg.Any<CancellationToken>())
            .Returns(call => { rows.Add(call.Arg<T>()); return Task.CompletedTask; });
        repository.DeleteAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => { var match = Match(call); return rows.RemoveAll(row => match(row)); });
        services.AddSingleton(repository);
        return repository;
    }
}
