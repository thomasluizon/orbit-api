using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using MediatR;
using NSubstitute;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;
using Orbit.Application.Notifications.Queries;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class ProfileNotificationCalendarToolTests : IDisposable
{
    private readonly ChatToolPipeline app = new();
    private IMediator Mediator => app.Mediator;
    private Guid UserId => app.User.Id;
    private const string Device = "https://fcm.googleapis.com/fcm/send/device";

    public void Dispose() => app.Dispose();

    [Fact]
    public void ToolMetadata_ExposesNamesAndSchemas()
    {
        var mediator = Mediator;
        typeof(IAiTool).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsInterface: false }
                && typeof(ToggleProfileSettingTool).IsAssignableFrom(type))
            .Select(type => ((IAiTool)Activator.CreateInstance(type, mediator)!).Name)
            .Should().Contain("set_proactive_astra");
        var profileTool = new GetProfileTool(mediator);
        var preferencesTool = new UpdateProfilePreferencesTool(mediator);
        var aiSummaryTool = new SetAiSummaryTool(mediator);
        var notificationsTool = new GetNotificationsTool(mediator);
        var updateNotificationsTool = new UpdateNotificationsTool(mediator);
        var deleteNotificationsTool = new DeleteNotificationsTool(mediator);
        var calendarOverviewTool = new GetCalendarOverviewTool(mediator);
        var calendarSyncTool = new ManageCalendarSyncTool(mediator);

        profileTool.Name.Should().Be("get_profile");
        profileTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(profileTool.GetParameterSchema()).Should().Contain("properties");

        preferencesTool.Name.Should().Be("update_profile_preferences");
        JsonSerializer.Serialize(preferencesTool.GetParameterSchema()).Should().Contain("set_theme_preference");


        aiSummaryTool.Name.Should().Be("set_ai_summary");
        JsonSerializer.Serialize(aiSummaryTool.GetParameterSchema()).Should().Contain("enabled");

        notificationsTool.Name.Should().Be("get_notifications");
        notificationsTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(notificationsTool.GetParameterSchema()).Should().Contain("properties");

        updateNotificationsTool.Name.Should().Be("update_notifications");
        JsonSerializer.Serialize(updateNotificationsTool.GetParameterSchema()).Should().Contain("subscribe_push");

        deleteNotificationsTool.Name.Should().Be("delete_notifications");
        JsonSerializer.Serialize(deleteNotificationsTool.GetParameterSchema()).Should().Contain("delete_all");

        calendarOverviewTool.Name.Should().Be("get_calendar_overview");
        calendarOverviewTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(calendarOverviewTool.GetParameterSchema()).Should().Contain("include_auto_sync_state");

        calendarSyncTool.Name.Should().Be("manage_calendar_sync");
        JsonSerializer.Serialize(calendarSyncTool.GetParameterSchema()).Should().Contain("dismiss_suggestion");
    }

    [Fact]
    public async Task GetProfileTool_ReturnsSuccessPayload()
    {
        var tool = new GetProfileTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Error.Should().BeNull();
        result.Payload.Should().BeOfType<ProfileResponse>().Which.Name.Should().Be("Alex");
    }

    [Fact]
    public async Task GetProfileTool_ReturnsFailure()
    {
        var tool = new GetProfileTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_RequiresAction()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_SetsTimezone()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_timezone","timezone":"America/New_York"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Timezone set to America/New_York");
        app.User.TimeZone.Should().Be("America/New_York");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await app.UserDates.Received(1).InvalidateUserDatePreferencesAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_RequiresTimezone()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_timezone"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("timezone is required.");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_SetsLanguage()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_language","language":"pt-BR"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.Language.Should().Be("pt-BR");
        result.EntityName.Should().Be("Language set to pt-BR");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_RequiresWeekStartDay()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_week_start_day"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("week_start_day is required.");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_RequiresClockFormatFlag()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_clock_format"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("uses_24_hour_clock is required.");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_SetsClockFormat()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"set_clock_format","uses_24_hour_clock":false}"""),
            UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.Uses24HourClockPreference.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_RequiresThemePreferenceProperty()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_theme_preference"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("theme_preference is required.");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_SetsThemePreference()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"set_theme_preference","theme_preference":"dark"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.ThemePreference.Should().Be("dark");
        result.EntityName.Should().Be("Theme preference updated");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_CompletesOnboarding()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"complete_onboarding"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.HasCompletedOnboarding.Should().BeTrue();
        result.EntityName.Should().Be("Onboarding completed");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_CompletesTour()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"complete_tour"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.HasCompletedTour.Should().BeTrue();
        result.EntityName.Should().Be("Tour completed");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_ResetsTour()
    {
        app.User.CompleteTour();
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"reset_tour"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.HasCompletedTour.Should().BeFalse();
        result.EntityName.Should().Be("Tour reset");
    }

    [Fact]
    public async Task UpdateProfilePreferencesTool_ReturnsFailureForUnsupportedAction()
    {
        var tool = new UpdateProfilePreferencesTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    [Fact]
    public async Task SetAiSummaryTool_BuildsAiSummaryDisabledEntityName()
    {
        app.User.SetAiSummary(true);
        var tool = new SetAiSummaryTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"enabled":false}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        app.User.AiSummaryEnabled.Should().BeFalse();
        result.EntityName.Should().Be("AI summary disabled");
    }

    [Fact]
    public async Task SetAiSummaryTool_PropagatesCommandFailure()
    {
        app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
        var tool = new SetAiSummaryTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"enabled":true}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
    }

    [Fact]
    public async Task SetAiSummaryTool_RequiresEnabled()
    {
        var tool = new SetAiSummaryTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("enabled is required.");
    }

    [Fact]
    public async Task GetNotificationsTool_ReturnsSuccessPayload()
    {
        var notification = Notification.Create(UserId, "Title", "Body");
        app.Notifications.Add(notification);
        var tool = new GetNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var response = result.Payload.Should().BeOfType<GetNotificationsResponse>().Subject;
        response.Items.Should().ContainSingle().Which.Title.Should().Be("Title");
        response.UnreadCount.Should().Be(1);
    }

    [Fact]
    public async Task GetNotificationsTool_RejectsAnEmptyUserId()
    {
        var tool = new GetNotificationsTool(Mediator);

        var act = () => tool.ExecuteAsync(Parse("{}"), Guid.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task UpdateNotificationsTool_RequiresAction()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
    }

    [Fact]
    public async Task UpdateNotificationsTool_RejectsInvalidNotificationId()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"mark_read","notification_id":"bad"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("notification_id must be a valid GUID.");
    }

    [Fact]
    public async Task UpdateNotificationsTool_MarksNotificationRead()
    {
        var notification = Notification.Create(UserId, "Title", "Body");
        app.Notifications.Add(notification);
        var notificationId = notification.Id;
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse($$"""{"action":"mark_read","notification_id":"{{notificationId}}"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(notificationId.ToString());
        result.EntityName.Should().Be("Marked notification as read");
        notification.IsRead.Should().BeTrue();
    }

    [Fact]
    public async Task UpdateNotificationsTool_MarksAllNotificationsRead()
    {
        var notification = Notification.Create(UserId, "Title", "Body");
        app.Notifications.Add(notification);
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"mark_all_read"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Marked all notifications as read");
        notification.IsRead.Should().BeTrue();
        JsonSerializer.Serialize(result.Payload).Should().Contain("\"markedCount\":1");
    }

    [Fact]
    public async Task UpdateNotificationsTool_RequiresSubscriptionFields()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"subscribe_push","endpoint":"https://push"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("endpoint, p256dh, and auth are required.");
    }

    [Fact]
    public async Task UpdateNotificationsTool_SubscribesPush()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"subscribe_push","endpoint":"https://fcm.googleapis.com/fcm/send/device","p256dh":"key","auth":"secret"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Push subscription registered");
        app.PushSubscriptions.Should().ContainSingle().Which.UserId.Should().Be(UserId);
    }

    [Fact]
    public async Task UpdateNotificationsTool_UnsubscribesPush()
    {
        app.PushSubscriptions.Add(PushSubscription.Create(UserId, Device, "key", "secret").Value);
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse($$"""{"action":"unsubscribe_push","endpoint":"{{Device}}"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Push subscription removed");
        app.PushSubscriptions.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateNotificationsTool_UnsubscribePushWithDeviceKeysDefaultsToOwnerOnly()
    {
        app.PushSubscriptions.Add(PushSubscription.Create(Guid.NewGuid(), Device, "key", "secret").Value);
        var tool = new UpdateNotificationsTool(Mediator);

        await tool.ExecuteAsync(
            Parse($$"""{"action":"unsubscribe_push","endpoint":"{{Device}}","p256dh":"key","auth":"secret"}"""),
            UserId,
            CancellationToken.None);

        app.PushSubscriptions.Should().ContainSingle();
        using var schema = JsonDocument.Parse(JsonSerializer.Serialize(tool.GetParameterSchema()));
        schema.RootElement.GetProperty("properties").GetProperty("release_other_account")
            .GetProperty("type").EnumerateArray().Select(type => type.GetString()).Should().BeEquivalentTo("boolean", "null");
        schema.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString())
            .Should().NotContain("release_other_account");
    }

    [Fact]
    public async Task UpdateNotificationsTool_UnsubscribePushForwardsExplicitCrossAccountReleaseAndDeviceKeys()
    {
        app.PushSubscriptions.Add(PushSubscription.Create(Guid.NewGuid(), Device, "key", "secret").Value);
        var tool = new UpdateNotificationsTool(Mediator);

        await tool.ExecuteAsync(
            Parse($$"""{"action":"unsubscribe_push","endpoint":"{{Device}}","p256dh":"key","auth":"secret","release_other_account":true}"""),
            UserId,
            CancellationToken.None);

        app.PushSubscriptions.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateNotificationsTool_RequiresEndpointForUnsubscribe()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unsubscribe_push"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("endpoint is required.");
    }

    [Fact]
    public async Task UpdateNotificationsTool_HandlesTestPushFailure()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"test_push"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.NoPushSubscriptions.Message);
    }

    [Fact]
    public async Task UpdateNotificationsTool_ReturnsTestPushSuccess()
    {
        app.PushSubscriptions.Add(PushSubscription.Create(UserId, Device, "key", "secret").Value);
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"test_push"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Test push requested");
        result.Payload.Should().BeOfType<TestPushNotificationResponse>().Which.SubscriptionCount.Should().Be(1);
        await app.Push.ReceivedWithAnyArgs(1).SendToUserAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task UpdateNotificationsTool_ReturnsFailureForUnsupportedAction()
    {
        var tool = new UpdateNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    [Fact]
    public async Task DeleteNotificationsTool_RequiresAction()
    {
        var tool = new DeleteNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
    }

    [Fact]
    public async Task DeleteNotificationsTool_DeletesAll()
    {
        var notification = Notification.Create(UserId, "Title", "Body");
        app.Notifications.Add(notification);
        var tool = new DeleteNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"delete_all"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Deleted all notifications");
        notification.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteNotificationsTool_DeletesOne()
    {
        var notification = Notification.Create(UserId, "Title", "Body");
        var kept = Notification.Create(UserId, "Kept", "Body");
        app.Notifications.AddRange([notification, kept]);
        var notificationId = notification.Id;
        var tool = new DeleteNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse($$"""{"action":"delete_one","notification_id":"{{notificationId}}"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(notificationId.ToString());
        result.EntityName.Should().Be("Deleted notification");
        notification.IsDeleted.Should().BeTrue();
        kept.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteNotificationsTool_RejectsInvalidNotificationId()
    {
        var tool = new DeleteNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"delete_one","notification_id":"bad"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("notification_id must be a valid GUID.");
    }

    [Fact]
    public async Task DeleteNotificationsTool_ReturnsFailureForUnsupportedAction()
    {
        var tool = new DeleteNotificationsTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    [Fact]
    public async Task GetCalendarOverviewTool_ReturnsOverview()
    {
        app.Calendar.FetchAsync(default!, default, default, default, default).ReturnsForAnyArgs(
            new List<CalendarEventItem> { new("event-1", "Standup", null, "2026-05-02", null, null, false, null, []) });
        var tool = new GetCalendarOverviewTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var overview = result.Payload.Should().BeOfType<CalendarOverviewPayload>().Subject;
        overview.Events.Should().ContainSingle().Which.Title.Should().Be("Standup");
        overview.Calendars.Should().ContainSingle().Which.Id.Should().Be("primary");
        overview.AutoSyncState.Should().NotBeNull();
    }

    [Fact]
    public async Task GetCalendarOverviewTool_StopsOnEventsFailure()
    {
        app.Calendar.FetchAsync(default!, default, default, default, default).ReturnsForAnyArgs<List<CalendarEventItem>>(
            _ => throw new CalendarProviderException(CalendarFetchErrorKind.Transient, null, "events", new HttpRequestException()));
        var tool = new GetCalendarOverviewTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.CalendarFetchFailed.Message);
        await app.Calendar.DidNotReceiveWithAnyArgs().ListCalendarsAsync(default!, default);
    }

    [Fact]
    public async Task GetCalendarOverviewTool_StopsOnAutoSyncFailure()
    {
        var tool = new GetCalendarOverviewTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"include_events":false,"include_suggestions":false,"include_calendars":false}"""), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task GetCalendarOverviewTool_StopsOnSuggestionsFailure()
    {
        var tool = new GetCalendarOverviewTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"include_events":false,"include_auto_sync_state":false,"include_calendars":false}"""), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task GetCalendarOverviewTool_SkipsQueriesWhenFlagsAreFalse()
    {
        var tool = new GetCalendarOverviewTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_events":false,"include_auto_sync_state":false,"include_suggestions":false,"include_calendars":false}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        app.Users.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ManageCalendarSyncTool_RequiresAction()
    {
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
    }

    [Fact]
    public async Task ManageCalendarSyncTool_RequiresEnabledForAutoSync()
    {
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_auto_sync"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("enabled is required.");
    }

    [Fact]
    public async Task ManageCalendarSyncTool_SetsAutoSync()
    {
        app.User.SetGoogleTokens("token", "refresh");
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"set_auto_sync","enabled":true}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Calendar auto-sync enabled");
        app.User.GoogleCalendarAutoSyncEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task ManageCalendarSyncTool_RejectsInvalidSuggestionId()
    {
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"dismiss_suggestion","suggestion_id":"bad"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("suggestion_id must be a valid GUID.");
    }

    [Fact]
    public async Task ManageCalendarSyncTool_DismissesSuggestion()
    {
        var suggestion = GoogleCalendarSyncSuggestion.Create(UserId, "event-1", "Standup", DateTime.UtcNow, "{}", DateTime.UtcNow);
        app.Suggestions.Add(suggestion);
        var suggestionId = suggestion.Id;
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(
            Parse($$"""{"action":"dismiss_suggestion","suggestion_id":"{{suggestionId}}"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(suggestionId.ToString());
        suggestion.DismissedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task ManageCalendarSyncTool_DismissesImport()
    {
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"dismiss_import"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Dismissed calendar import prompt");
        app.User.HasImportedCalendar.Should().BeTrue();
    }

    [Fact]
    public async Task ManageCalendarSyncTool_RunsSync()
    {
        app.User.SetGoogleTokens("token", "refresh", DateTime.UtcNow.AddHours(1));
        app.User.EnableCalendarAutoSync();
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"run_sync"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Calendar sync requested");
        app.User.GoogleCalendarLastSyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ManageCalendarSyncTool_HandlesRunSyncFailure()
    {
        app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"run_sync"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
    }

    [Fact]
    public async Task ManageCalendarSyncTool_ReturnsFailureForUnsupportedAction()
    {
        var tool = new ManageCalendarSyncTool(Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    private static JsonElement Parse(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}
