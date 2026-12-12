using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public class DistributedQuotaTests
{
    private static readonly DateTimeOffset MidDay = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("2026-01-15T12:00:00.000Z")]
    [InlineData("2026-01-15T23:59:59.999Z")]
    public async Task Reservations_NeverExceedBudget_AndPersistOnlyBuckets(string instant)
    {
        await using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new DistributedRateLimitService(db,
            new FakeTimeProvider(DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture)));
        (await service.TryAcquireAsync("onboarding-tokens", "global", 10, 6, TimeSpan.FromDays(1), default)).Should().BeTrue();
        (await service.TryAcquireAsync("onboarding-tokens", "global", 10, 6, TimeSpan.FromDays(1), default)).Should().BeFalse();
        db.DistributedRateLimitBuckets.Single().Count.Should().Be(6);
        db.ChangeTracker.Entries().Should().OnlyContain(entry => entry.Entity is Orbit.Domain.Entities.DistributedRateLimitBucket);
    }

    [Fact]
    public async Task MissingOrInsufficientBudget_WritesNothing()
    {
        await using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new DistributedRateLimitService(db, new FakeTimeProvider(MidDay));
        (await service.TryAcquireAsync("onboarding-tokens", "global", 0, 1, TimeSpan.FromDays(1), default)).Should().BeFalse();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }
}
