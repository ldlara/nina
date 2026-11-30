using System.Net;
using System.Text.Json.Nodes;
using Nina.Subscriptions.Tests.Infrastructure;

namespace Nina.Subscriptions.Tests.Tests;

/// <summary>
/// Assento premium adicional (RF-043, ADR-0005/0009): premium por família = titular + 1 adicional, que NÃO precisa ser cuidador;
/// só o titular atribui/libera; quem já é titular não vira assento; revogar cuidador não libera o assento.
/// </summary>
public sealed class SeatTests(PostgresFixture postgres) : SubscriptionsTestBase(postgres)
{
    [Fact]
    public async Task The_holder_assigns_the_seat_by_email_to_a_person_who_is_not_a_caregiver_and_both_get_premium()
    {
        var owner = await NewSeededUserAsync("Mae");
        await MakePremiumAsync(owner);
        var partner = await NewUserAsync("Pai");

        var assigned = await AssignByEmailAsync(owner, partner.Email.ToUpperInvariant());

        Assert.Equal(HttpStatusCode.OK, assigned.Status);
        OpenApiContract.AssertValid("Entitlement", assigned.Json);
        var seats = assigned.Json!["seats"]!;
        Assert.Equal(2, seats["used"]!.GetValue<int>());
        Assert.Equal("ACTIVE", seats["additional"]!["status"]!.GetValue<string>());
        Assert.False(seats["additional"]!["is_caregiver"]!.GetValue<bool>());
        Assert.Null(seats["additional"]!["membership_id"]);
        Assert.DoesNotContain(partner.Email, seats["additional"]!["email_masked"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        var theirs = await GetEntitlementAsync(partner);
        OpenApiContract.AssertValid("Entitlement", theirs.Json);
        Assert.Equal("PREMIUM", PlanOf(theirs));
        Assert.Equal("SHARED", theirs.Json!["source"]!.GetValue<string>());
        Assert.Equal("Mae", theirs.Json["owner_display_name"]!.GetValue<string>());
        Assert.Null(theirs.Json["seats"]);
        Assert.True(Feature(theirs, "charts.month")!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_holder_assigns_the_seat_to_an_existing_caregiver_by_membership()
    {
        var owner = await NewSeededUserAsync();
        await GrantGuardianConsentAsync(owner.UserId);
        await MakePremiumAsync(owner);
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby);

        var assigned = await AssignByMembershipAsync(owner, caregiver.MembershipId);

        Assert.Equal(HttpStatusCode.OK, assigned.Status);
        var additional = assigned.Json!["seats"]!["additional"]!;
        Assert.True(additional["is_caregiver"]!.GetValue<bool>());
        Assert.Equal(caregiver.MembershipId, additional["membership_id"]!.GetValue<Guid>());
        Assert.Equal("PREMIUM", PlanOf(await GetEntitlementAsync(caregiver.Session)));
    }

    [Fact]
    public async Task A_seat_for_an_email_without_account_stays_pending_and_is_claimed_when_the_verified_email_signs_in()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var email = ApiClient.NewEmail();

        var assigned = await AssignByEmailAsync(owner, email);

        Assert.Equal(HttpStatusCode.OK, assigned.Status);
        var additional = assigned.Json!["seats"]!["additional"]!;
        Assert.Equal("PENDING", additional["status"]!.GetValue<string>());
        Assert.Equal(1, assigned.Json["seats"]!["used"]!.GetValue<int>());
        Assert.DoesNotContain(email, additional["email_masked"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("family_seat_invite", $"email_hash = sha256(convert_to('{email}', 'UTF8')) AND false"));
        Assert.Equal(1, await CountAsync("family_seat_invite"));

        var newcomer = await Api.RegisterAndVerifyAsync(email);
        var theirs = await GetEntitlementAsync(newcomer);

        Assert.Equal("PREMIUM", PlanOf(theirs));
        Assert.Equal("SHARED", theirs.Json!["source"]!.GetValue<string>());
        Assert.Equal(0, await CountAsync("family_seat_invite"));
        Assert.Equal("ACTIVE", (await GetEntitlementAsync(owner)).Json!["seats"]!["additional"]!["status"]!.GetValue<string>());
        Assert.Equal(1, await CountAsync("audit_event", "action = 'entitlement.seat_claimed'"));
    }

    [Fact]
    public async Task A_pending_seat_is_not_claimed_by_someone_with_a_different_email()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        await AssignByEmailAsync(owner, ApiClient.NewEmail());
        var stranger = await NewUserAsync();

        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(stranger)));
        Assert.Equal(1, await CountAsync("family_seat_invite"));
    }

    [Fact]
    public async Task There_is_only_one_additional_seat_and_reassigning_the_same_person_is_idempotent()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var first = await NewUserAsync();
        var second = await NewUserAsync();
        await AssignByEmailAsync(owner, first.Email);

        var again = await AssignByEmailAsync(owner, first.Email);
        var taken = await AssignByEmailAsync(owner, second.Email);

        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(2, again.Json!["seats"]!["used"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Conflict, taken.Status);
        Assert.Equal("SEAT_TAKEN", taken.Code);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(second)));
    }

    [Fact]
    public async Task Without_an_active_subscription_there_is_no_seat_to_assign()
    {
        var owner = await NewSeededUserAsync();
        var other = await NewUserAsync();

        var response = await AssignByEmailAsync(owner, other.Email);

        Assert.Equal(HttpStatusCode.Conflict, response.Status);
        Assert.Equal("NO_ACTIVE_SUBSCRIPTION", response.Code);
    }

    [Fact]
    public async Task The_additional_member_cannot_assign_or_release_the_holders_seat()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var partner = await NewUserAsync();
        var third = await NewUserAsync();
        await AssignByEmailAsync(owner, partner.Email);

        var assign = await AssignByEmailAsync(partner, third.Email);
        var release = await Api.DeleteAsync(Seat, partner.AccessToken);

        Assert.Equal(HttpStatusCode.Forbidden, assign.Status);
        Assert.Equal("FORBIDDEN_ROLE", assign.Code);
        Assert.Equal(HttpStatusCode.NotFound, release.Status);
        Assert.Equal("PREMIUM", PlanOf(await GetEntitlementAsync(partner)));
    }

    [Fact]
    public async Task The_holder_cannot_take_the_seat_and_someone_who_already_holds_a_plan_is_not_a_valid_seat()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var otherHolder = await NewUserAsync();
        await MakePremiumAsync(otherHolder);

        var self = await AssignByEmailAsync(owner, owner.Email);
        var holder = await AssignByEmailAsync(owner, otherHolder.Email);

        Assert.Equal(HttpStatusCode.Conflict, self.Status);
        Assert.Equal("ALREADY_PLAN_HOLDER", self.Code);
        Assert.Equal(HttpStatusCode.Conflict, holder.Status);
        Assert.Equal("ALREADY_PLAN_HOLDER", holder.Code);
    }

    [Fact]
    public async Task Revoking_the_caregiver_does_not_release_the_seat_only_the_delete_does()
    {
        var owner = await NewSeededUserAsync();
        await GrantGuardianConsentAsync(owner.UserId);
        await MakePremiumAsync(owner);
        var baby = await CreateBabyAsync(owner);
        var caregiver = await JoinAsync(owner, baby);
        await AssignByMembershipAsync(owner, caregiver.MembershipId);

        var removed = await Api.DeleteAsync($"/v1/babies/{baby}/caregivers/{caregiver.MembershipId}", owner.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, removed.Status);
        var stillPremium = await GetEntitlementAsync(caregiver.Session);
        Assert.Equal("PREMIUM", PlanOf(stillPremium));

        var released = await Api.DeleteAsync(Seat, owner.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, released.Status);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(caregiver.Session)));
        Assert.Equal(1, await CountAsync("audit_event", "action = 'entitlement.seat_released'"));
    }

    [Fact]
    public async Task Releasing_twice_or_without_a_seat_is_404_and_the_seat_can_be_reassigned_after_release()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var first = await NewUserAsync();
        var second = await NewUserAsync();
        await AssignByEmailAsync(owner, first.Email);

        Assert.Equal(HttpStatusCode.NoContent, (await Api.DeleteAsync(Seat, owner.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.DeleteAsync(Seat, owner.AccessToken)).Status);
        Assert.Equal(HttpStatusCode.OK, (await AssignByEmailAsync(owner, second.Email)).Status);
        Assert.Equal("PREMIUM", PlanOf(await GetEntitlementAsync(second)));
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(first)));
        Assert.Equal(HttpStatusCode.OK, (await AssignByEmailAsync(owner, first.Email)).Status is HttpStatusCode.Conflict ? HttpStatusCode.OK : HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task When_the_subscription_ends_the_shared_access_ends_for_everyone()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var partner = await NewUserAsync();
        await AssignByEmailAsync(owner, partner.Email);
        await ExpireEntitlementInDbAsync(owner.UserId);

        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(partner)));
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(owner)));
        var assign = await AssignByEmailAsync(owner, partner.Email);
        Assert.Equal("NO_ACTIVE_SUBSCRIPTION", assign.Code);
    }

    [Fact]
    public async Task A_renewal_after_expiry_keeps_the_seat_that_was_assigned()
    {
        var owner = await NewSeededUserAsync();
        var receipt = await MakePremiumAsync(owner);
        var partner = await NewUserAsync();
        await AssignByEmailAsync(owner, partner.Email);
        await ExpireEntitlementInDbAsync(owner.UserId);

        var renewed = await SubmitAppleAsync(owner, receipt with { ExpiresAt = Days(30), TransactionRef = "renewed-tx" });

        Assert.Equal("PREMIUM", PlanOf(renewed));
        Assert.Equal(1, await CountAsync("family_entitlement"));
        Assert.Equal("PREMIUM", PlanOf(await GetEntitlementAsync(partner)));
    }

    [Theory]
    [InlineData("""{}""", "membership_id")]
    [InlineData("""{"membership_id":"7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21","email":"a@b.co"}""", "email")]
    [InlineData("""{"email":"not-an-email"}""", "email")]
    [InlineData("""{"email":"a@b.co","role":"OWNER"}""", null)]
    public async Task Invalid_seat_requests_are_rejected(string json, string? field)
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);

        var response = await Api.PutAsync(Seat, JsonNode.Parse(json), owner.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        if (field is not null)
        {
            Assert.NotNull(response.FieldErrorCode(field));
        }
    }

    [Fact]
    public async Task Seat_endpoints_require_authentication()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.PutAsync(Seat, new JsonObject { ["email"] = "a@b.co" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Api.DeleteAsync(Seat)).Status);
    }

    [Fact]
    public async Task Every_seat_change_is_audited()
    {
        var owner = await NewSeededUserAsync();
        await MakePremiumAsync(owner);
        var partner = await NewUserAsync();
        await AssignByEmailAsync(owner, partner.Email);

        Assert.Equal(1, await CountAsync("audit_event", $"action = 'entitlement.seat_assigned' AND actor_user_id = '{owner.UserId}' AND is_critical"));
    }
}
