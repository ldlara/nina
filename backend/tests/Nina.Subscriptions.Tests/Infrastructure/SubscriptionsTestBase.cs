using System.Net;
using System.Text.Json.Nodes;
using Nina.Subscriptions.Receipts;
using Npgsql;

namespace Nina.Subscriptions.Tests.Infrastructure;

/// <summary>Cenário comum: usuários reais (cadastro pela API), lojas fake e flags de recurso semeadas como o catálogo de produção (ADR-0005).</summary>
public abstract class SubscriptionsTestBase(PostgresFixture postgres) : FamilyTestBase(postgres)
{
    protected const string Entitlements = "/v1/me/entitlements";
    protected const string Purchases = "/v1/subscriptions/purchases";
    protected const string Restore = "/v1/subscriptions/restore";
    protected const string Seat = "/v1/subscriptions/family-seat";

    protected FakeStoreVerifier Stores => Factory.Stores;

    protected static DateTimeOffset In(TimeSpan span) => DateTimeOffset.UtcNow + span;

    protected static DateTimeOffset Days(int days) => DateTimeOffset.UtcNow.AddDays(days);

    /// <summary>
    /// Flags: <c>tracking.basic</c> OPEN; <c>charts.month</c> GATED liberada ao premium (limite 5); <c>export.pdf</c> GATED sem plano;
    /// <c>legacy.off</c> DISABLED. Edição de catálogo exige ator (auditoria de configuração).
    /// </summary>
    protected Task SeedFlagsAsync(Guid actor) =>
        AdminExecAsync(
            $"""
            SELECT set_config('nina.user_id', '{actor}', false);
            INSERT INTO nina.feature_flag (flag_key, description, status) VALUES
              ('tracking.basic', 'Registro basico', 'OPEN'), ('charts.month', 'Grafico mensal', 'GATED'),
              ('export.pdf', 'Exportar PDF', 'GATED'), ('legacy.off', 'Desligada', 'DISABLED');
            INSERT INTO nina.plan_feature (plan_id, flag_key, enabled, limit_value) VALUES ((SELECT id FROM nina.plan WHERE code = 'premium'), 'charts.month', true, 5);
            """);

    protected async Task<Session> NewSeededUserAsync(string name = "Titular")
    {
        var user = await NewUserAsync(name);
        await SeedFlagsAsync(user.UserId);
        return user;
    }

    protected Task<ApiResponse> GetEntitlementAsync(Session s) => Api.GetAsync(Entitlements, s.AccessToken);

    protected async Task<ApiResponse> SubmitAppleAsync(Session s, StoreReceipt receipt, string? productId = null, string? idempotencyKey = null)
    {
        var credential = Stores.Register("apple-" + Guid.NewGuid().ToString("N"), receipt);
        return await SubmitAsync(s, new JsonObject
        {
            ["store"] = "APPLE",
            ["product_id"] = productId ?? receipt.ProductId,
            ["apple_signed_transaction"] = credential,
        }, idempotencyKey);
    }

    protected async Task<ApiResponse> SubmitGoogleAsync(Session s, StoreReceipt receipt)
    {
        var credential = Stores.Register("google-" + Guid.NewGuid().ToString("N"), receipt);
        return await SubmitAsync(s, new JsonObject
        {
            ["store"] = "GOOGLE",
            ["product_id"] = receipt.ProductId,
            ["google_purchase_token"] = credential,
        });
    }

    protected Task<ApiResponse> SubmitAsync(Session s, JsonObject body, string? idempotencyKey = null) =>
        Api.PostAsync(Purchases, body, s.AccessToken, idempotencyKey is null ? null : ApiClient.Header("Idempotency-Key", idempotencyKey));

    /// <summary>Compra Apple válida e vigente por 30 dias; devolve o recibo para reenvios.</summary>
    protected async Task<StoreReceipt> MakePremiumAsync(Session s, string? original = null)
    {
        var receipt = FakeStoreVerifier.Apple(original ?? "orig-" + Guid.NewGuid().ToString("N"), Days(30));
        var response = await SubmitAppleAsync(s, receipt);
        Assert.Equal(HttpStatusCode.OK, response.Status);
        return receipt;
    }

    protected Task<ApiResponse> AssignByEmailAsync(Session owner, string email) =>
        Api.PutAsync(Seat, new JsonObject { ["email"] = email }, owner.AccessToken);

    protected Task<ApiResponse> AssignByMembershipAsync(Session owner, Guid membershipId) =>
        Api.PutAsync(Seat, new JsonObject { ["membership_id"] = membershipId.ToString() }, owner.AccessToken);

    protected Task<long> CountAsync(string table, string where = "true") => AdminCountAsync($"SELECT count(*) FROM nina.{table} WHERE {where}");

    /// <summary>Encerra o entitlement no banco (relógio do banco) sem passar pela API: cenário de "venceu e ninguém revalidou".</summary>
    protected Task ExpireEntitlementInDbAsync(Guid ownerUserId) =>
        AdminExecAsync(
            $"""
            UPDATE nina.family_entitlement e SET valid_from = now() - interval '2 days', valid_until = now() - interval '1 day'
              FROM nina.family f WHERE f.id = e.family_id AND f.owner_user_id = '{ownerUserId}';
            UPDATE nina.subscription s SET valid_until = now() - interval '1 day'
              FROM nina.family f WHERE f.id = s.family_id AND f.owner_user_id = '{ownerUserId}';
            """);

    protected async Task<NpgsqlConnection> OpenAppAsUserAsync(Guid userId)
    {
        var connection = new NpgsqlConnection(Database.AppConnectionString);
        await connection.OpenAsync();
        await using var set = new NpgsqlCommand("SELECT set_config('nina.user_id', @u, false)", connection);
        set.Parameters.AddWithValue("u", userId.ToString());
        await set.ExecuteNonQueryAsync();
        return connection;
    }

    protected static string PlanOf(ApiResponse r) => r.Json!["plan"]!.GetValue<string>();

    protected static string StatusOf(ApiResponse r) => r.Json!["status"]!.GetValue<string>();

    protected static JsonNode? Feature(ApiResponse r, string key) =>
        r.Json!["features"]!.AsArray().FirstOrDefault(f => f!["key"]!.GetValue<string>() == key);
}
