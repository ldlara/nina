using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nina.Privacy.Contracts;

// DTOs do contrato OpenAPI v1.0.1 (snake_case aplicado pela política JSON global). Campos nulos na entrada = ausentes.

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataExportRequestDto(string? Scope, IReadOnlyList<Guid>? BabyIds, string? Format);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BabyDecisionDto(Guid? BabyId, string? Action, Guid? NewOwnerMembershipId, bool? AcknowledgeOtherCaregivers);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AccountDeletionRequestDto(
    bool? Confirm, bool? AcknowledgeStoreSubscription, bool? AcknowledgeOtherCaregivers, IReadOnlyList<BabyDecisionDto>? BabyDecisions);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PrivacyRequestCreateDto(string? Type, bool? Confirm, string? Format, string? Note);

public sealed record PageInfoDto(bool HasMore, string? NextPageToken);

public sealed record DataExportDto(
    Guid Id,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? ReadyAt,
    DateTimeOffset? ExpiresAt,
    string? SchemaVersion,
    string Format,
    string Scope);

public sealed record DataExportPageDto(IReadOnlyList<DataExportDto> Items, PageInfoDto Page);

public sealed record DownloadLinkDto(string Url, DateTimeOffset ExpiresAt);

public sealed record CaregiversNotificationDto(
    DateTimeOffset? NotifiedAt, DateTimeOffset? CompletionNotifiedAt, int RecipientsCount, IReadOnlyList<string> EventTypes);

public sealed record AccountDeletionDto(
    Guid Id,
    string Status,
    string Policy,
    DateTimeOffset RequestedAt,
    int GraceDays,
    DateTimeOffset? ScheduledFor,
    DateTimeOffset? CompletedAt,
    CaregiversNotificationDto? CaregiversNotification);

public sealed record PrivacyRequestDto(
    Guid Id,
    string Type,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? AcknowledgedAt,
    DateTimeOffset DueAt,
    DateTimeOffset? ScheduledFor,
    DateTimeOffset? CompletedAt,
    Guid? DataExportId,
    string? RejectionCode);

public sealed record PrivacyRequestPageDto(IReadOnlyList<PrivacyRequestDto> Items, PageInfoDto Page);

public sealed record UserRefDto(Guid Id, string DisplayName);

public sealed record AuditEventDto(
    Guid Id,
    UserRefDto? Actor,
    string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntityType,
    Guid? EntityId,
    DateTimeOffset Timestamp,
    JsonObject MetadataSafe);

public sealed record AuditEventPageDto(IReadOnlyList<AuditEventDto> Items, PageInfoDto Page);
