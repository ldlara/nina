using System.Net;
using Nina.Subscriptions.Receipts;
using Nina.Subscriptions.Tests.Infrastructure;

namespace Nina.Subscriptions.Tests.Tests;

/// <summary><c>GET /me/entitlements</c>: calculado no servidor, bloqueado por padrão, no formato do contrato (RB-009, ADR-0005).</summary>
public sealed class EntitlementTests(PostgresFixture postgres) : SubscriptionsTestBase(postgres)
{
    [Fact]
    public async Task Requires_authentication()
    {
        var response = await Api.GetAsync(Entitlements);
        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
    }

    [Fact]
    public async Task A_user_without_purchase_is_free_with_gated_features_blocked_and_the_response_matches_the_contract()
    {
        var user = await NewSeededUserAsync();

        var response = await GetEntitlementAsync(user);

        Assert.Equal(HttpStatusCode.OK, response.Status);
        OpenApiContract.AssertValid("Entitlement", response.Json);
        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal("NONE", StatusOf(response));
        Assert.Equal("NONE", response.Json!["source"]!.GetValue<string>());
        Assert.Null(response.Json["seats"]);
        Assert.True(Feature(response, "tracking.basic")!["enabled"]!.GetValue<bool>());
        Assert.Equal("PREMIUM_REQUIRED", Feature(response, "charts.month")!["reason"]!.GetValue<string>());
        Assert.Equal("PREMIUM_REQUIRED", Feature(response, "export.pdf")!["reason"]!.GetValue<string>());
        Assert.Equal("FLAG_OFF", Feature(response, "legacy.off")!["reason"]!.GetValue<string>());
        Assert.Null(Feature(response, "tracking.basic")!["reason"]);   // o contrato não admite reason nulo
    }

    [Fact]
    public async Task An_unknown_feature_is_simply_absent_so_the_client_treats_it_as_blocked()
    {
        var user = await NewSeededUserAsync();
        var response = await GetEntitlementAsync(user);
        Assert.Null(Feature(response, "feature.that.does.not.exist"));
    }

    [Fact]
    public async Task The_holder_of_an_active_subscription_gets_premium_features_limits_and_seats()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);

        var response = await GetEntitlementAsync(owner);

        OpenApiContract.AssertValid("Entitlement", response.Json);
        Assert.Equal("PREMIUM", PlanOf(response));
        Assert.Equal("ACTIVE", StatusOf(response));
        Assert.Equal("OWN", response.Json!["source"]!.GetValue<string>());
        Assert.Equal("APPLE", response.Json["store"]!.GetValue<string>());
        Assert.NotNull(response.Json["valid_until"]);
        Assert.True(Feature(response, "charts.month")!["enabled"]!.GetValue<bool>());
        Assert.Equal(5, Feature(response, "charts.month")!["limit"]!.GetValue<int>());
        Assert.False(Feature(response, "export.pdf")!["enabled"]!.GetValue<bool>());   // premium sem plan_feature continua bloqueado
        Assert.Equal("PLAN_LIMIT", Feature(response, "export.pdf")!["reason"]!.GetValue<string>());
        Assert.Equal(2, response.Json["seats"]!["total"]!.GetValue<int>());
        Assert.Equal(1, response.Json["seats"]!["used"]!.GetValue<int>());
        Assert.Null(response.Json["seats"]!["additional"]);
    }

    [Fact]
    public async Task The_offline_cache_never_outlives_the_subscription()
    {
        var owner = await NewSeededUserAsync();
        await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("short-" + Guid.NewGuid().ToString("N"), In(TimeSpan.FromHours(2))));

        var response = await GetEntitlementAsync(owner);

        var cache = response.Json!["cache_expires_at"]!.GetValue<DateTimeOffset>();
        var until = response.Json["valid_until"]!.GetValue<DateTimeOffset>();
        Assert.True(cache <= until, "cache_expires_at não pode passar de valid_until");
        Assert.True(cache - response.Json["fetched_at"]!.GetValue<DateTimeOffset>() < TimeSpan.FromHours(3));
    }

    [Fact]
    public async Task Expiry_is_enforced_by_the_server_clock_even_if_nobody_revalidates_the_receipt()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        await ExpireEntitlementInDbAsync(owner.UserId);

        var response = await GetEntitlementAsync(owner);

        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal("EXPIRED", StatusOf(response));
        Assert.False(Feature(response, "charts.month")!["enabled"]!.GetValue<bool>());
        Assert.Null(response.Json!["seats"]);
        OpenApiContract.AssertValid("Entitlement", response.Json);
    }

    [Fact]
    public async Task Store_state_in_grace_is_reported_as_grace_and_keeps_access_until_the_grace_end()
    {
        var owner = await NewSeededUserAsync();
        var receipt = FakeStoreVerifier.Apple("grace-" + Guid.NewGuid().ToString("N"), In(TimeSpan.FromHours(-1)), state: StoreState.GracePeriod, graceUntil: In(TimeSpan.FromDays(3)));

        var purchase = await SubmitAppleAsync(owner, receipt);

        Assert.Equal(HttpStatusCode.OK, purchase.Status);
        Assert.Equal("GRACE", StatusOf(purchase));
        Assert.Equal("PREMIUM", PlanOf(purchase));
        Assert.True(Feature(purchase, "charts.month")!["enabled"]!.GetValue<bool>());
        Assert.Equal("GRACE", StatusOf(await GetEntitlementAsync(owner)));
    }
}
