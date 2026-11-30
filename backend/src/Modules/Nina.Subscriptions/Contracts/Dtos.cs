using System.Text.Json.Serialization;

namespace Nina.Subscriptions.Contracts;

// DTOs do contrato OpenAPI v1.0.1 (snake_case aplicado pela política JSON global). Campos nulos na entrada = ausentes.

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PurchaseRequest(string? Store, string? ProductId, string? AppleSignedTransaction, string? GooglePurchaseToken);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RestoreRequest(string? Store, List<string>? AppleSignedTransactions, List<string>? GooglePurchaseTokens);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FamilySeatRequest(Guid? MembershipId, string? Email);

/// <summary><c>reason</c> só existe quando <c>enabled=false</c> (o contrato não admite nulo).</summary>
public sealed record FeatureDto(string Key, bool Enabled, int? Limit, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

public sealed record AdditionalSeatDto(Guid? MembershipId, string? EmailMasked, string Status, bool IsCaregiver);

public sealed record SeatsDto(int Total, int Used, AdditionalSeatDto? Additional);

public sealed record EntitlementDto(
    string Plan,
    string Status,
    string Source,
    string? OwnerDisplayName,
    string? Store,
    DateTimeOffset? ValidUntil,
    bool? AutoRenews,
    DateTimeOffset FetchedAt,
    DateTimeOffset CacheExpiresAt,
    IReadOnlyList<FeatureDto> Features,
    SeatsDto? Seats);
