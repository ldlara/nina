using System.Net;
using System.Text.Json.Nodes;
using Nina.Subscriptions.Receipts;
using Nina.Subscriptions.Tests.Infrastructure;

namespace Nina.Subscriptions.Tests.Tests;

/// <summary><c>POST /subscriptions/purchases</c>: validação junto à loja, idempotência por transação e rejeição sem conceder nada (RF-041/042).</summary>
public sealed class PurchaseTests(PostgresFixture postgres) : SubscriptionsTestBase(postgres)
{
    [Fact]
    public async Task A_valid_apple_receipt_activates_premium_and_the_response_matches_the_contract()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("o1", Days(30)));

        Assert.Equal(HttpStatusCode.OK, response.Status);
        OpenApiContract.AssertValid("Entitlement", response.Json);
        Assert.Equal("PREMIUM", PlanOf(response));
        Assert.Equal("ACTIVE", StatusOf(response));
        Assert.Equal(1, await CountAsync("subscription", "store = 'APPLE' AND original_transaction_ref = 'o1'"));
        Assert.Equal(1, await CountAsync("family_entitlement", "status = 'ACTIVE' AND source = 'SUBSCRIPTION'"));
        Assert.Equal(1, await CountAsync("family_entitlement_member", "member_role = 'HOLDER'"));
    }

    [Fact]
    public async Task A_valid_google_token_activates_premium()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitGoogleAsync(owner, FakeStoreVerifier.Google("g1", Days(30)));

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("PREMIUM", PlanOf(response));
        Assert.Equal("GOOGLE", response.Json!["store"]!.GetValue<string>());
    }

    [Fact]
    public async Task Resubmitting_the_same_receipt_does_not_duplicate_the_subscription_or_the_entitlement()
    {
        var owner = await NewSeededUserAsync();
        var receipt = FakeStoreVerifier.Apple("dup-1", Days(30));
        await SubmitAppleAsync(owner, receipt);

        var again = await SubmitAppleAsync(owner, receipt);

        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal("PREMIUM", PlanOf(again));
        Assert.Equal(1, await CountAsync("subscription"));
        Assert.Equal(1, await CountAsync("family_entitlement"));
        Assert.Equal(1, await CountAsync("family_entitlement_member"));
    }

    [Fact]
    public async Task The_same_idempotency_key_replays_the_response_and_a_different_body_is_rejected()
    {
        var owner = await NewSeededUserAsync();
        var key = Guid.NewGuid().ToString();
        var receipt = FakeStoreVerifier.Apple("idem-1", Days(30));
        var credential = Stores.Register("idem-credential", receipt);
        var body = new JsonObject { ["store"] = "APPLE", ["product_id"] = receipt.ProductId, ["apple_signed_transaction"] = credential };

        var first = await SubmitAsync(owner, body, key);
        var callsAfterFirst = Stores.Calls;
        var replay = await SubmitAsync(owner, body, key);
        var other = await SubmitAsync(owner, new JsonObject { ["store"] = "APPLE", ["product_id"] = "other.product", ["apple_signed_transaction"] = credential }, key);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal("false", first.Header("Idempotent-Replayed"));
        Assert.Equal("true", replay.Header("Idempotent-Replayed"));
        Assert.Equal(callsAfterFirst, Stores.Calls);   // o replay nem chega à loja
        Assert.Equal((HttpStatusCode)422, other.Status);
        Assert.Equal("IDEMPOTENCY_KEY_REUSE", other.Code);
        Assert.Equal(1, await CountAsync("subscription"));
    }

    [Fact]
    public async Task A_forged_or_unknown_receipt_is_rejected_with_409_and_grants_nothing()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitAsync(owner, new JsonObject { ["store"] = "APPLE", ["product_id"] = "nina.premium.monthly", ["apple_signed_transaction"] = "forged" });

        Assert.Equal(HttpStatusCode.Conflict, response.Status);
        Assert.Equal("PURCHASE_CONFLICT", response.Code);
        Assert.Equal(0, await CountAsync("subscription"));
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(owner)));
        Assert.Equal(1, await CountAsync("audit_event", "action = 'subscription.rejected' AND result = 'DENIED'"));
    }

    [Fact]
    public async Task A_receipt_already_bound_to_another_family_is_rejected_and_the_first_family_keeps_its_plan()
    {
        var first = await NewSeededUserAsync("Primeira");
        var second = await NewUserAsync("Segunda");
        var receipt = FakeStoreVerifier.Apple("shared-original", Days(30));
        await SubmitAppleAsync(first, receipt);

        var stolen = await SubmitAppleAsync(second, receipt);

        Assert.Equal(HttpStatusCode.Conflict, stolen.Status);
        Assert.Equal("PURCHASE_CONFLICT", stolen.Code);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(second)));
        Assert.Equal("PREMIUM", PlanOf(await GetEntitlementAsync(first)));
        Assert.Equal(1, await CountAsync("subscription"));
        Assert.Equal(1, await CountAsync("audit_event", "action = 'subscription.rejected'"));
    }

    [Fact]
    public async Task A_store_account_binding_to_a_different_user_is_rejected_and_to_the_same_user_is_accepted()
    {
        var owner = await NewSeededUserAsync();

        var foreign = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("bind-1", Days(30), binding: Guid.NewGuid()));
        var own = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("bind-2", Days(30), binding: owner.UserId));

        Assert.Equal(HttpStatusCode.Conflict, foreign.Status);
        Assert.Equal(HttpStatusCode.OK, own.Status);
        Assert.Equal(1, await CountAsync("subscription"));
    }

    [Fact]
    public async Task A_product_that_does_not_match_the_receipt_or_the_catalog_is_rejected()
    {
        var owner = await NewSeededUserAsync();

        var mismatch = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("p1", Days(30)), productId: "nina.premium.yearly");
        var unknown = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("p2", Days(30), product: "com.other.product"));

        Assert.Equal(HttpStatusCode.Conflict, mismatch.Status);
        Assert.Equal(HttpStatusCode.Conflict, unknown.Status);
        Assert.Equal(0, await CountAsync("subscription"));
    }

    [Fact]
    public async Task An_expired_receipt_records_the_subscription_but_grants_nothing()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("exp-1", Days(-3), state: StoreState.Expired));

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal("EXPIRED", StatusOf(response));
        Assert.Equal(1, await CountAsync("subscription", "status = 'EXPIRED'"));
        Assert.Equal(0, await CountAsync("family_entitlement"));
    }

    [Fact]
    public async Task The_server_clock_overrides_an_active_state_whose_expiry_has_passed()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("late-1", Days(-1), state: StoreState.Active));

        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal("EXPIRED", StatusOf(response));
    }

    [Fact]
    public async Task A_revoked_purchase_removes_the_access_that_was_granted()
    {
        var owner = await NewSeededUserAsync();
        await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("rev-1", Days(30)));

        var revoked = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("rev-1", Days(30), state: StoreState.Revoked));

        Assert.Equal("FREE", PlanOf(revoked));
        Assert.Equal("REVOKED", StatusOf(revoked));
        Assert.False(Feature(revoked, "charts.month")!["enabled"]!.GetValue<bool>());
        Assert.Equal(1, await CountAsync("family_entitlement", "status = 'REVOKED'"));
    }

    [Fact]
    public async Task A_renewal_extends_the_access_and_an_older_receipt_never_shortens_it()
    {
        var owner = await NewSeededUserAsync();
        await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("ren-1", Days(30)));
        var renewed = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("ren-1", Days(60), transaction: "ren-1-tx2"));
        var stale = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("ren-1", Days(30)));

        var validUntil = DateTimeOffset.Parse(renewed.Json!["valid_until"]!.GetValue<string>());
        Assert.True(validUntil > Days(59));
        Assert.Equal(validUntil, DateTimeOffset.Parse(stale.Json!["valid_until"]!.GetValue<string>()));
        Assert.Equal(1, await CountAsync("subscription"));
        Assert.Equal(1, await CountAsync("family_entitlement"));
    }

    [Fact]
    public async Task A_pending_purchase_answers_202_and_grants_nothing_yet()
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitGoogleAsync(owner, FakeStoreVerifier.Google("pend-1", Days(30), state: StoreState.Pending));

        Assert.Equal(HttpStatusCode.Accepted, response.Status);
        OpenApiContract.AssertValid("Entitlement", response.Json);
        Assert.Equal("PENDING", StatusOf(response));
        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal(0, await CountAsync("subscription"));
    }

    [Fact]
    public async Task When_the_store_cannot_be_reached_nothing_is_granted_and_the_client_may_retry()
    {
        var owner = await NewSeededUserAsync();
        Stores.Unavailable = true;

        var response = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("down-1", Days(30)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.Status);
        Assert.Equal("STORE_UNAVAILABLE", response.Code);
        Assert.NotNull(response.Header("Retry-After"));
        Assert.Equal(0, await CountAsync("subscription"));
    }

    [Fact]
    public async Task The_client_cannot_decide_the_state_unknown_fields_are_rejected()
    {
        var owner = await NewSeededUserAsync();
        var credential = Stores.Register("c1", FakeStoreVerifier.Apple("o-x", Days(30)));

        var response = await SubmitAsync(owner, new JsonObject
        {
            ["store"] = "APPLE",
            ["product_id"] = "nina.premium.monthly",
            ["apple_signed_transaction"] = credential,
            ["status"] = "ACTIVE",
            ["valid_until"] = "2099-01-01T00:00:00Z",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal(0, await CountAsync("subscription"));
    }

    [Theory]
    [InlineData("""{"product_id":"x","apple_signed_transaction":"t"}""", "store")]
    [InlineData("""{"store":"BANANA","product_id":"x","apple_signed_transaction":"t"}""", "store")]
    [InlineData("""{"store":"APPLE","apple_signed_transaction":"t"}""", "product_id")]
    [InlineData("""{"store":"APPLE","product_id":"x"}""", "apple_signed_transaction")]
    [InlineData("""{"store":"GOOGLE","product_id":"x"}""", "google_purchase_token")]
    [InlineData("""{"store":"GOOGLE","product_id":"x","google_purchase_token":"t","apple_signed_transaction":"t"}""", "apple_signed_transaction")]
    public async Task Invalid_requests_are_rejected_with_a_field_error(string json, string field)
    {
        var owner = await NewSeededUserAsync();

        var response = await SubmitAsync(owner, (JsonObject)JsonNode.Parse(json)!);

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.NotNull(response.FieldErrorCode(field));
    }

    [Fact]
    public async Task Requires_authentication()
    {
        var response = await Api.PostAsync(Purchases, new JsonObject { ["store"] = "APPLE", ["product_id"] = "x", ["apple_signed_transaction"] = "t" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
    }

    [Fact]
    public async Task Calls_to_the_store_are_rate_limited_per_user()
    {
        var owner = await NewSeededUserAsync();
        ApiResponse? last = null;

        for (var i = 0; i < 40; i++)
        {
            last = await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("rl-" + i, Days(30)));
            if (last.Status == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last!.Status);
        Assert.NotNull(last.Header("Retry-After"));
    }

    [Fact]
    public async Task Every_accepted_purchase_is_audited_without_receipt_content()
    {
        var owner = await NewSeededUserAsync();
        await SubmitAppleAsync(owner, FakeStoreVerifier.Apple("aud-1", Days(30)));

        Assert.Equal(1, await CountAsync("audit_event", $"action = 'subscription.validated' AND actor_user_id = '{owner.UserId}' AND result = 'SUCCESS'"));
        Assert.Equal(0, await CountAsync("audit_event", "action = 'subscription.validated' AND metadata_safe::text LIKE '%aud-1%'"));
    }
}
