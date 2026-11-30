using System.Net;
using System.Text.Json.Nodes;
using Nina.Subscriptions.Receipts;
using Nina.Subscriptions.Tests.Infrastructure;

namespace Nina.Subscriptions.Tests.Tests;

/// <summary><c>POST /subscriptions/restore</c>: reaproveita a assinatura sem nova cobrança (INV-26); uma compra não vincula duas contas (RF-042-A6).</summary>
public sealed class RestoreTests(PostgresFixture postgres) : SubscriptionsTestBase(postgres)
{
    private Task<ApiResponse> RestoreAppleAsync(Session s, params StoreReceipt[] receipts)
    {
        var items = new JsonArray();
        foreach (var receipt in receipts)
        {
            items.Add(Stores.Register("restore-" + Guid.NewGuid().ToString("N"), receipt));
        }

        return Api.PostAsync(Restore, new JsonObject { ["store"] = "APPLE", ["apple_signed_transactions"] = items }, s.AccessToken);
    }

    [Fact]
    public async Task Restoring_on_a_new_device_reuses_the_existing_subscription()
    {
        var owner = await NewSeededUserAsync();
        var receipt = await MakePremiumAsync(owner, "rst-1");

        var response = await RestoreAppleAsync(owner, receipt);

        Assert.Equal(HttpStatusCode.OK, response.Status);
        OpenApiContract.AssertValid("Entitlement", response.Json);
        Assert.Equal("PREMIUM", PlanOf(response));
        Assert.Equal(1, await CountAsync("subscription"));
        Assert.Equal(1, await CountAsync("family_entitlement"));
        Assert.Equal(1, await CountAsync("audit_event", "action = 'subscription.restored'"));
    }

    [Fact]
    public async Task Restoring_an_active_subscription_after_a_reinstall_reactivates_the_entitlement()
    {
        var owner = await NewSeededUserAsync();
        var receipt = await MakePremiumAsync(owner, "rst-2");
        await ExpireEntitlementInDbAsync(owner.UserId);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(owner)));

        var response = await RestoreAppleAsync(owner, receipt with { ExpiresAt = Days(30) });

        Assert.Equal("PREMIUM", PlanOf(response));
        Assert.Equal(1, await CountAsync("subscription"));
    }

    [Fact]
    public async Task A_purchase_of_another_account_cannot_be_restored_and_nothing_is_applied()
    {
        var first = await NewSeededUserAsync("Primeira");
        var second = await NewUserAsync("Segunda");
        var receipt = await MakePremiumAsync(first, "rst-3");
        var own = FakeStoreVerifier.Apple("rst-3b", Days(30));

        var response = await RestoreAppleAsync(second, own, receipt);

        Assert.Equal(HttpStatusCode.Conflict, response.Status);
        Assert.Equal("PURCHASE_CONFLICT", response.Code);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(second)));
        Assert.Equal(1, await CountAsync("subscription"));
    }

    [Fact]
    public async Task Restoring_with_nothing_to_restore_returns_the_current_entitlement()
    {
        var owner = await NewSeededUserAsync();

        var response = await Api.PostAsync(Restore, new JsonObject { ["store"] = "GOOGLE" }, owner.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("FREE", PlanOf(response));
    }

    [Fact]
    public async Task An_unknown_receipt_in_the_list_is_rejected()
    {
        var owner = await NewSeededUserAsync();

        var response = await Api.PostAsync(Restore, new JsonObject { ["store"] = "APPLE", ["apple_signed_transactions"] = new JsonArray("forged") }, owner.AccessToken);

        Assert.Equal(HttpStatusCode.Conflict, response.Status);
    }

    [Fact]
    public async Task More_than_fifty_items_or_an_invalid_store_are_rejected()
    {
        var owner = await NewSeededUserAsync();
        var many = new JsonArray();
        for (var i = 0; i < 51; i++)
        {
            many.Add("t" + i);
        }

        var tooMany = await Api.PostAsync(Restore, new JsonObject { ["store"] = "APPLE", ["apple_signed_transactions"] = many }, owner.AccessToken);
        var badStore = await Api.PostAsync(Restore, new JsonObject { ["store"] = "NOPE" }, owner.AccessToken);
        var unauthenticated = await Api.PostAsync(Restore, new JsonObject { ["store"] = "APPLE" });

        Assert.Equal(HttpStatusCode.BadRequest, tooMany.Status);
        Assert.Equal(HttpStatusCode.BadRequest, badStore.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.Status);
    }
}
