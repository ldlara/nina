using Nina.SharedKernel.Data;
using Nina.Subscriptions.Receipts;
using Npgsql;

namespace Nina.Subscriptions.Persistence;

public sealed record EntitlementRow(
    string PlanCode,
    string Status,
    string MemberRole,
    string? OwnerDisplayName,
    DateTimeOffset? ValidUntil,
    string? Store,
    DateTimeOffset? SubscriptionValidUntil,
    bool? AutoRenews);

public sealed record SeatRow(int Total, int Used, Guid? AdditionalUser, Guid? AdditionalMembership, string? EmailMasked, string? Status, bool? IsCaregiver);

public sealed record FeatureRow(string Key, string FlagStatus, bool Enabled, int? Limit);

public sealed record AppliedReceipt(Guid SubscriptionId, Guid? EntitlementId, string Outcome);

/// <summary>
/// SQL do módulo Subscriptions. O app (<c>nina_app</c>) só LÊ assinatura/entitlement por RLS; toda escrita passa pelas funções definer
/// da migração 0001 (seção 7), que impõem as regras de plano, titularidade e unicidade. Nada aqui contorna a RLS.
/// </summary>
internal static class SubscriptionStore
{
    public static Task<EntitlementRow?> GetEntitlementAsync(DbTx tx) =>
        tx.QueryFirstAsync(
            "SELECT plan_code, status, member_role, owner_display_name, valid_until, store, subscription_valid_until, auto_renews FROM nina.my_entitlement()",
            r => new EntitlementRow(
                r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), Instant(r, 4),
                r.IsDBNull(5) ? null : r.GetString(5), Instant(r, 6), r.IsDBNull(7) ? null : r.GetBoolean(7)));

    public static Task<SeatRow?> GetSeatsAsync(DbTx tx) =>
        tx.QueryFirstAsync(
            "SELECT total, used, additional_user, additional_membership, email_masked, status, is_caregiver FROM nina.my_family_seats()",
            r => new SeatRow(
                r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetGuid(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetBoolean(6)));

    /// <summary>Catálogo de flags com o veredito do servidor (<c>my_has_feature</c>) e o limite do plano vigente do chamador.</summary>
    public static Task<List<FeatureRow>> GetFeaturesAsync(DbTx tx) =>
        tx.QueryAsync(
            """
            SELECT f.flag_key, f.status, nina.my_has_feature(f.flag_key), pf.limit_value
              FROM nina.feature_flag f
              LEFT JOIN nina.plan_feature pf ON pf.flag_key = f.flag_key AND pf.plan_id = (SELECT p.id FROM nina.plan p WHERE p.code = nina.my_plan_code())
             ORDER BY f.flag_key
            """,
            r => new FeatureRow(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetInt32(3)));

    public static async Task<AppliedReceipt> ApplyReceiptAsync(DbTx tx, StoreReceipt receipt, EvaluatedReceipt evaluated, string planCode)
    {
        var row = await tx.QueryFirstAsync(
            "SELECT subscription_id, entitlement_id, outcome FROM nina.apply_subscription_receipt(@store, @product, @original, @tx, @status, @expires, @access, @renews, @plan)",
            r => new AppliedReceipt(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2)),
            Db.Text("store", receipt.Store), Db.Text("product", receipt.ProductId), Db.Text("original", receipt.OriginalTransactionRef),
            Db.Text("tx", receipt.TransactionRef), Db.Text("status", evaluated.Status), Db.Timestamp("expires", evaluated.ExpiresAt),
            Db.Timestamp("access", evaluated.AccessUntil), Db.P("renews", receipt.AutoRenews, NpgsqlTypes.NpgsqlDbType.Boolean), Db.Text("plan", planCode));
        return row ?? throw new InvalidOperationException("apply_subscription_receipt não devolveu linha");
    }

    public static Task<string?> AssignSeatAsync(DbTx tx, Guid? membershipId, string? email) =>
        tx.ScalarAsync<string>("SELECT nina.assign_family_seat(@m, @e)", Db.Uuid("m", membershipId), Db.Text("e", email));

    public static Task<bool> ReleaseSeatAsync(DbTx tx) => tx.ScalarAsync<bool>("SELECT nina.release_family_seat()");

    public static Task<Guid?> ClaimSeatAsync(DbTx tx) => tx.ScalarAsync<Guid?>("SELECT nina.claim_family_seat()");

    public static Task<bool> UserHasFeatureAsync(DbTx tx, string feature) =>
        tx.ScalarAsync<bool>("SELECT nina.my_has_feature(@f)", Db.Text("f", feature));

    public static Task<bool> FamilyHasFeatureAsync(DbTx tx, Guid familyId, string feature) =>
        tx.ScalarAsync<bool>("SELECT nina.family_has_feature(@fam, @f)", Db.Uuid("fam", familyId), Db.Text("f", feature));

    public static Task<bool> BabyHasFeatureAsync(DbTx tx, Guid babyId, string feature) =>
        tx.ScalarAsync<bool>("SELECT nina.baby_has_feature(@b, @f)", Db.Uuid("b", babyId), Db.Text("f", feature));

    private static DateTimeOffset? Instant(NpgsqlDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? null : new DateTimeOffset(r.GetFieldValue<DateTime>(ordinal), TimeSpan.Zero);
}
