using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit.Domain.Models;

public enum AgentRiskClass
{
    Low = 0,
    Destructive = 1,
    High = 2
}

public enum AgentConfirmationRequirement
{
    None = 0,
    FreshConfirmation = 1,
    StepUp = 2
}

public enum AgentPolicyDecisionStatus
{
    Allowed = 0,
    ConfirmationRequired = 1,
    Denied = 2
}

public enum AgentOperationStatus
{
    Succeeded = 0,
    Failed = 1,
    PendingConfirmation = 2,
    Denied = 3,
    UnsupportedByPolicy = 4
}

public enum AgentAuthMethod
{
    Unknown = 0,
    Jwt = 1,
    ApiKey = 2,
    OAuth = 3
}

public enum AgentExecutionSurface
{
    Chat = 0,
    Mcp = 1,
    Metadata = 2
}

/// <summary>Describes an agent capability and cross-references equivalent REST actions.</summary>
/// <param name="ControllerActionKeys">
/// Cross-referenced REST routes are not gated by this capability's ConfirmationRequirement because
/// the REST caller is a person acting directly, whereas an agent acts on the person's behalf.
/// </param>
public record AgentCapability(
    string Id,
    string DisplayName,
    string Description,
    string Domain,
    string Scope,
    AgentRiskClass RiskClass,
    bool IsMutation,
    bool IsPhaseOneReadOnly,
    AgentConfirmationRequirement ConfirmationRequirement,
    string? PlanRequirement = null,
    IReadOnlyList<string>? FeatureFlagKeys = null,
    IReadOnlyList<string>? ChatToolNames = null,
    IReadOnlyList<string>? McpToolNames = null,
    IReadOnlyList<string>? ControllerActionKeys = null);

public record AgentOperation(
    string Id,
    string DisplayName,
    string Description,
    string CapabilityId,
    AgentRiskClass RiskClass,
    AgentConfirmationRequirement ConfirmationRequirement,
    bool IsMutation,
    bool IsAgentExecutable,
    JsonElement RequestSchema,
    JsonElement ResponseSchema);

public record AppSurface(
    string Id,
    string DisplayName,
    string Description,
    IReadOnlyList<string> HowToSteps,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> RelatedCapabilityIds,
    IReadOnlyList<string> RelatedControllerActionKeys);

public record UserDataFieldDescriptor(
    string Name,
    string Meaning,
    bool AiReadable,
    bool AiMutableInPhaseOne);

public record UserDataCatalogEntry(
    string Id,
    string DisplayName,
    string Description,
    string Sensitivity,
    string RetentionNotes,
    bool AiReadable,
    bool AiMutableInPhaseOne,
    IReadOnlyList<UserDataFieldDescriptor> Fields);

public record AgentPolicyEvaluationContext(
    string CapabilityId,
    Guid UserId,
    AgentExecutionSurface Surface,
    AgentAuthMethod AuthMethod,
    IReadOnlyCollection<string> GrantedScopes,
    string SourceName,
    string OperationSummary,
    string? OperationFingerprint = null,
    string? OperationArgumentsJson = null,
    string? ConfirmationToken = null,
    bool StepUpSatisfied = false,
    bool IsReadOnlyCredential = false,
    AgentConfirmationRequirement? ConfirmationRequirementOverride = null,
    bool PreviewOnly = false,
    PendingOperationConversation? Conversation = null);

public record AgentPolicyDecision(
    AgentPolicyDecisionStatus Status,
    AgentCapability? Capability,
    string? Reason = null,
    PendingAgentOperation? PendingOperation = null,
    AgentPolicyDecisionStatus? ShadowStatus = null,
    string? ShadowReason = null,
    bool ConsumedConfirmation = false);

public record PendingAgentOperation(
    Guid Id,
    string CapabilityId,
    string DisplayName,
    string Summary,
    AgentRiskClass RiskClass,
    AgentConfirmationRequirement ConfirmationRequirement,
    DateTime ExpiresAtUtc,
    IReadOnlyList<PendingOperationChange>? Changes = null,
    int? ChangeTargetCount = null,
    IReadOnlyList<PendingOperationItem>? Items = null,
    string? PreviewFingerprint = null,
    string? ActionKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiNextAction? NextAction = null);

public record PendingOperationItem(
    string ItemId,
    Guid? EntityId,
    string EntityName,
    IReadOnlyList<PendingOperationChange> Fields,
    string StateFingerprint,
    bool? RemovesData = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PendingOperationValidationError>? ValidationErrors = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<PendingOperationFieldOptions>? FieldOptions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PendingOperationPlacement? Placement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? EntityEmoji = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? HabitType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? EntityDetail = null);

public record PendingOperationPlacement(
    string Selected,
    string Recommended,
    string ReasonKey,
    IReadOnlyDictionary<string, string> Reason,
    IReadOnlyList<string> Alternatives,
    Guid DestinationId,
    string DestinationName);

public record PendingOperationFieldOptions(string Field, bool Required, IReadOnlyList<PendingOperationFieldOption> Options);

public record PendingOperationFieldOption(JsonElement Value, string Label);

public record PendingOperationValidationError(string Field, string ErrorCode, string Error);

public record PendingOperationChange(
    Guid EntityId,
    string EntityName,
    string Field,
    string? OldValue,
    string? NewValue,
    string ValueType,
    JsonElement? ProposedValue = null,
    bool IsEditable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? EntityEmoji = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Provenance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PendingProposalRemoval? Removal = null);

public sealed record PendingProposalRemoval(string OfferKey, string Field,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Fields = null);

public record PendingOperationChangePreview(
    IReadOnlyList<PendingOperationChange> Changes,
    int ChangeTargetCount,
    IReadOnlyList<PendingOperationItem>? Items = null,
    string? PreviewFingerprint = null)
{
    [JsonIgnore]
    public JsonElement? ExecutionArguments { get; init; }
}

public record PendingAgentOperationConfirmation(
    Guid PendingOperationId,
    string ConfirmationToken,
    DateTime ExpiresAtUtc);

public record PendingAgentOperationExecution(
    Guid PendingOperationId,
    string CapabilityId,
    string OperationId,
    JsonElement Arguments,
    AgentExecutionSurface Surface,
    AgentConfirmationRequirement ConfirmationRequirement,
    string? PreviewFingerprint = null,
    int ArgumentSchemaVersion = Orbit.Domain.Entities.PendingAgentOperationState.CurrentArgumentSchemaVersion,
    DateTime? ExpiresAtUtc = null, string? ActionKey = null)
{
    public bool RequiresReproposal => ArgumentSchemaVersion != Orbit.Domain.Entities.PendingAgentOperationState.CurrentArgumentSchemaVersion;
}

/// <summary>
/// The stored state of a pending operation that a revision replaces: its arguments, its fingerprints, the preview that
/// the person saw and its revision number. A chat turn keeps it to put the operation back when the turn changes nothing.
/// </summary>
public sealed record PendingAgentOperationRevision(string ArgumentsJson, string OperationFingerprint,
    string? PreviewFingerprint, string? RevisedPreviewJson, bool? PreviewRevised, int RevisionNumber);

public record AgentStepUpChallenge(
    Guid ChallengeId,
    Guid PendingOperationId,
    DateTime ExpiresAtUtc);

public record AgentExecuteOperationRequest(
    Guid UserId,
    string OperationId,
    JsonElement Arguments,
    AgentExecutionSurface Surface,
    AgentAuthMethod AuthMethod,
    IReadOnlyList<string>? GrantedScopes = null,
    bool IsReadOnlyCredential = false,
    string? ConfirmationToken = null,
    string? CorrelationId = null,
    bool IncludeChangePreview = false,
    Func<Task>? OnExecutionStarted = null,
    bool PreviewOnly = false,
    AgentClientContext? ClientContext = null)
{
    [JsonIgnore]
    public PendingOperationConversation? PendingOperationConversation { get; init; }

    /// <summary>
    /// Set by the execute route of a stored pending operation: a confirmation token that confirms no stored operation
    /// is then a stale approval, and the executor creates no new pending operation for it.
    /// </summary>
    [JsonIgnore]
    public bool RequiresConfirmedOperation { get; init; }
}

public record AgentOperationResult(
    string OperationId,
    string SourceName,
    AgentRiskClass RiskClass,
    AgentConfirmationRequirement ConfirmationRequirement,
    AgentOperationStatus Status,
    string? Summary = null,
    string? TargetId = null,
    string? TargetName = null,
    string? PolicyReason = null,
    Guid? PendingOperationId = null,
    object? Payload = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] QueryReadBlock? ReadBlock = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Access = null);

public record AgentExecuteOperationResponse(
    AgentOperationResult Operation,
    PendingAgentOperation? PendingOperation = null,
    AgentPolicyDenial? PolicyDenial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiPlan? Plan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiNextAction? NextAction = null);

public record AgentPolicyDenial(
    string OperationId,
    string SourceName,
    AgentRiskClass RiskClass,
    AgentConfirmationRequirement ConfirmationRequirement,
    string Reason,
    Guid? PendingOperationId = null);

public static class AiBlockKinds
{
    public const string Choice = "choice";
    public const string PickList = "pickList";
    public const string Question = "question";
}

public record AgentClientContext(
    string? Platform = null,
    string? Locale = null,
    string? TimeFormat = null,
    string? CurrentAppArea = null,
    bool? ShowGeneralOnToday = null,
    bool? SupportsHabitListCard = null,
    bool? SupportsGoalListCard = null,
    bool? SupportsMetricsCard = null,
    string? EntryPointIntent = null,
    bool? SupportsPendingOperationChanges = null,
    bool? SupportsToolSteps = null,
    bool? SupportsFollowUps = null,
    string? MessageOrigin = null,
    bool? SupportsPeriodInsightCard = null,
    bool? SupportsDaySummaryCard = null,
    bool? SupportsStreakCard = null,
    bool? SupportsCalendarCard = null,
    bool? SupportsRecordListCard = null,
    bool? SupportsAccountRowsCard = null,
    bool? SupportsHabitListDoneStatus = null,
    bool? SupportsParts = null,
    IReadOnlyList<string>? PartKinds = null,
    bool? SupportsDatedHabitListCard = null,
    bool? SupportsHabitHistoryCard = null,
    bool? SupportsFollowUpContext = null,
    bool? SupportsMessageAllowance = null,
    bool? SupportsPendingOperationPlacement = null,
    bool? SupportsCompletedHabitsMetric = null,
    bool? SupportsSkippedHabitRows = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StartingStep? PreviousStartingStep = null,
    bool? SupportsStartingStepContext = null,
    bool? SupportsProactiveOffers = null,
    Guid? ConversationId = null,
    IReadOnlyList<string>? DismissedOfferKeys = null,
    string? SelectedOfferKey = null,
    bool? SupportsPendingOperationEntityDetail = null);

public record AgentContextSnapshot(
    string Plan,
    string? Language,
    string? TimeZone,
    bool AiSummaryEnabled,
    int WeekStartDay,
    string? ThemePreference,
    bool HasGoogleConnection,
    bool GoogleCalendarAutoSyncEnabled,
    string GoogleCalendarAutoSyncStatus,
    IReadOnlyList<string>? FeatureFlags = null,
    IReadOnlyList<string>? TagNames = null,
    IReadOnlyList<string>? ChecklistTemplateNames = null,
    IReadOnlyList<string>? RecentHabitTitles = null,
    IReadOnlyList<string>? RecentGoalTitles = null,
    AgentClientContext? ClientContext = null,
    bool Uses24HourClock = true);

public record AgentAuditEntry(
    Guid UserId,
    string CapabilityId,
    string SourceName,
    AgentExecutionSurface Surface,
    AgentAuthMethod AuthMethod,
    AgentRiskClass RiskClass,
    AgentPolicyDecisionStatus PolicyDecision,
    AgentOperationStatus OutcomeStatus,
    string? CorrelationId = null,
    string? Summary = null,
    string? TargetId = null,
    string? TargetName = null,
    string? RedactedArguments = null,
    string? Error = null,
    AgentPolicyDecisionStatus? ShadowPolicyDecision = null,
    string? ShadowReason = null);

public static class AgentCapabilityIds
{
    public const string HabitDateInterpret = "habits.date.interpret";
    public const string ChatInteract = "chat.interact";
    public const string CatalogCapabilitiesRead = "catalog.capabilities.read";
    public const string CatalogDataRead = "catalog.data.read";
    public const string CatalogSurfacesRead = "catalog.surfaces.read";
    public const string DescribeFeature = "feature.describe";
    public const string ConfigRead = "config.read";
    public const string HabitsRead = "habits.read";
    public const string HabitsWrite = "habits.write";
    public const string HabitsDelete = "habits.delete";
    public const string HabitsBulkWrite = "habits.bulk.write";
    public const string HabitsBulkDelete = "habits.bulk.delete";
    public const string HabitsInsightsRead = "habits.insights.read";
    public const string HabitMetricsRead = "habits.metrics.read";
    public const string DailySummaryRead = "habits.daily-summary.read";
    public const string RetrospectiveRead = "habits.retrospective.read";
    public const string HabitRankingRead = "habits.ranking.read";
    public const string GoalsRead = "goals.read";
    public const string GoalsWrite = "goals.write";
    public const string GoalsDelete = "goals.delete";
    public const string TagsRead = "tags.read";
    public const string TagsWrite = "tags.write";
    public const string TagsDelete = "tags.delete";
    public const string ProfileReadBasic = "profile.read.basic";
    public const string ProfileReadSensitive = "profile.read.sensitive";
    public const string ProfilePreferencesWrite = "profile.preferences.write";
    public const string ProfileAiSettingsWrite = "profile.ai-settings.write";
    public const string ProfileAiSummaryWrite = "profile.ai-summary.write";
    public const string ProfileProactiveAiWrite = "profile.proactive-astra.write";
    public const string ProactiveItemsRead = "proactive.items.read";
    public const string ProactiveItemsWrite = "proactive.items.write";
    public const string NotificationsRead = "notifications.read";
    public const string NotificationsWrite = "notifications.write";
    public const string NotificationsDelete = "notifications.delete";
    public const string CalendarRead = "calendar.read";
    public const string NotionRead = "notion.read";
    public const string NotionManage = "notion.manage";
    public const string CalendarSyncManage = "calendar.sync.manage";
    public const string GamificationRead = "gamification.read";
    public const string GamificationRepair = "gamification.repair";
    public const string GamificationRepairGap = "gamification.repair_gap";
    public const string ChecklistTemplatesRead = "checklist-templates.read";
    public const string ChecklistTemplatesWrite = "checklist-templates.write";
    public const string ReferralsRead = "referrals.read";
    public const string ReferralsWrite = "referrals.write";
    public const string SubscriptionsRead = "subscriptions.read";
    public const string SubscriptionsManage = "subscriptions.manage";
    public const string ApiKeysRead = "api-keys.read";
    public const string ApiKeysManage = "api-keys.manage";
    public const string SupportWrite = "support.write";
    public const string SyncRead = "sync.read";
    public const string SyncWrite = "sync.write";
    public const string AccountManage = "account.manage";
    public const string AuthManage = "auth.manage";
    public const string MediaUpload = "media.upload";
    public const string MarketingManage = "marketing.manage";
}

public static class AgentScopes
{
    /// <summary>
    /// Required for API-key access to /api/chat, /api/chat/stream, /api/chat/transcribe,
    /// and /api/chat/records/{kind}. Grants access to the owner's chat context and record pages;
    /// individual tools still require their own scopes and honor read-only credentials.
    /// JWT sessions do not require API-key scopes.
    /// </summary>
    public const string ChatInteract = "chat_interact";
    public const string CatalogRead = "catalog_read";
    public const string ReadConfig = "read_config";
    public const string ReadHabits = "read_habits";
    public const string WriteHabits = "write_habits";
    public const string DeleteHabits = "delete_habits";
    public const string ReadGoals = "read_goals";
    public const string WriteGoals = "write_goals";
    public const string DeleteGoals = "delete_goals";
    public const string ReadTags = "read_tags";
    public const string WriteTags = "write_tags";
    public const string DeleteTags = "delete_tags";
    public const string ReadProfileBasic = "read_profile_basic";
    public const string ReadProfileSensitive = "read_profile_sensitive";
    public const string WriteProfilePreferences = "write_profile_preferences";
    public const string WriteAiSettings = "write_ai_settings";
    public const string ReadNotifications = "read_notifications";
    public const string WriteNotifications = "write_notifications";
    public const string DeleteNotifications = "delete_notifications";
    public const string ReadCalendar = "read_calendar";
    public const string ReadNotion = "read_notion";
    public const string ManageNotion = "manage_notion";
    public const string ManageCalendarSync = "manage_calendar_sync";
    public const string ReadGamification = "read_gamification";
    public const string WriteGamification = "write_gamification";
    public const string ReadChecklistTemplates = "read_checklist_templates";
    public const string WriteChecklistTemplates = "write_checklist_templates";
    public const string ReadReferrals = "read_referrals";
    public const string WriteReferrals = "write_referrals";
    public const string ReadSubscriptions = "read_subscriptions";
    public const string ManageSubscriptions = "manage_subscriptions";
    public const string ReadApiKeys = "read_api_keys";
    public const string ManageApiKeys = "manage_api_keys";
    public const string WriteSupport = "write_support";
    public const string ReadSync = "read_sync";
    public const string WriteSync = "write_sync";
    public const string ManageAccount = "manage_account";
    public const string ManageAuth = "manage_auth";
    public const string UploadMedia = "upload_media";
    public const string ManageFeatureFlags = "manage_feature_flags";
    public const string ManageMarketing = "manage_marketing";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ChatInteract,
        CatalogRead,
        ReadConfig,
        ReadHabits,
        WriteHabits,
        DeleteHabits,
        ReadGoals,
        WriteGoals,
        DeleteGoals,
        ReadTags,
        WriteTags,
        DeleteTags,
        ReadProfileBasic,
        ReadProfileSensitive,
        WriteProfilePreferences,
        WriteAiSettings,
        ReadNotifications,
        WriteNotifications,
        DeleteNotifications,
        ReadCalendar,
        ManageCalendarSync,
        ReadNotion,
        ManageNotion,
        ReadGamification,
        WriteGamification,
        ReadChecklistTemplates,
        WriteChecklistTemplates,
        ReadReferrals,
        WriteReferrals,
        ReadSubscriptions,
        ManageSubscriptions,
        ReadApiKeys,
        ManageApiKeys,
        WriteSupport,
        ReadSync,
        WriteSync,
        ManageAccount,
        ManageAuth,
        UploadMedia,
        ManageMarketing,
        ManageFeatureFlags
    };

    public static readonly IReadOnlyList<string> ClaudeDefaultScopes =
    [
        ChatInteract,
        CatalogRead,
        ReadConfig,
        ReadHabits,
        WriteHabits,
        DeleteHabits,
        ReadGoals,
        WriteGoals,
        DeleteGoals,
        ReadTags,
        WriteTags,
        DeleteTags,
        ReadProfileBasic,
        WriteProfilePreferences,
        WriteAiSettings,
        ReadNotifications,
        WriteNotifications,
        DeleteNotifications,
        ReadCalendar,
        ManageCalendarSync,
        ReadGamification,
        ReadChecklistTemplates,
        WriteChecklistTemplates,
        ReadReferrals,
        WriteReferrals,
        ReadSubscriptions
    ];
}

public sealed record PendingHabitCreation(string Title, Guid? ParentHabitId = null,
    Guid? PendingOperationId = null, DateTime? ExpiresAtUtc = null, string? ActionKey = null);
