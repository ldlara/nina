using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nina.Subscriptions.Services;
using Nina.Subscriptions.Tests.Infrastructure;
using Npgsql;

namespace Nina.Subscriptions.Tests.Tests;

/// <summary>
/// IDOR/RLS: a assinatura de outra família não aparece nem muda, nem pela API nem pelo banco com o papel da aplicação; e o serviço público
/// <see cref="IEntitlementService"/> só responde "sim" a quem integra a família (sem oráculo sobre terceiros).
/// </summary>
public sealed class IdorTests(PostgresFixture postgres) : SubscriptionsTestBase(postgres)
{
    private IEntitlementService Service => Factory.Services.GetRequiredService<IEntitlementService>();

    [Fact]
    public async Task Another_users_subscription_never_shows_up_in_my_entitlement()
    {
        var holder = await NewSeededUserAsync("Titular");
        await MakePremiumAsync(holder);
        var outsider = await NewUserAsync("Intruso");

        var response = await GetEntitlementAsync(outsider);

        Assert.Equal("FREE", PlanOf(response));
        Assert.Equal("NONE", StatusOf(response));
        Assert.Null(response.Json!["store"]);
        Assert.Null(response.Json["seats"]);
    }

    [Fact]
    public async Task The_application_role_sees_only_its_own_family_rows_and_cannot_write_them()
    {
        var holder = await NewSeededUserAsync();
        await MakePremiumAsync(holder);
        var partner = await NewUserAsync();
        await AssignByEmailAsync(holder, partner.Email);
        var outsider = await NewUserAsync();

        await using var asOutsider = await OpenAppAsUserAsync(outsider.UserId);
        foreach (var table in new[] { "subscription", "family_entitlement", "family_entitlement_member", "family_seat_invite" })
        {
            Assert.Equal(0L, await ScalarAsync(asOutsider, $"SELECT count(*) FROM nina.{table}"));
        }

        await using var asPartner = await OpenAppAsUserAsync(partner.UserId);
        Assert.Equal(0L, await ScalarAsync(asPartner, "SELECT count(*) FROM nina.subscription"));   // o adicional não lê a assinatura do titular
        Assert.Equal(1L, await ScalarAsync(asPartner, "SELECT count(*) FROM nina.family_entitlement"));

        await using var asHolder = await OpenAppAsUserAsync(holder.UserId);
        Assert.Equal(1L, await ScalarAsync(asHolder, "SELECT count(*) FROM nina.subscription"));
        foreach (var write in new[]
                 {
                     "UPDATE nina.subscription SET status = 'ACTIVE'",
                     "INSERT INTO nina.family_entitlement_member (entitlement_id, user_id, member_role) SELECT id, gen_random_uuid(), 'ADDITIONAL' FROM nina.family_entitlement",
                     "UPDATE nina.family_entitlement SET valid_until = now() + interval '10 years'",
                     "DELETE FROM nina.family_seat_invite",
                 })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync(asHolder, write));
            Assert.Equal("42501", ex.SqlState);   // sem DML direto: só pelas funções definer
        }
    }

    [Fact]
    public async Task The_receipt_function_refuses_to_bind_a_transaction_that_belongs_to_another_family_even_called_directly()
    {
        var holder = await NewSeededUserAsync();
        await MakePremiumAsync(holder, "direct-1");
        var attacker = await NewUserAsync();

        await using var asAttacker = await OpenAppAsUserAsync(attacker.UserId);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync(
            asAttacker,
            "SELECT subscription_id FROM nina.apply_subscription_receipt('APPLE', 'nina.premium.monthly', 'direct-1', 'x', 'ACTIVE', now() + interval '30 days', now() + interval '30 days', true, 'premium')"));

        Assert.Equal("NN022", ex.SqlState);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(attacker)));
    }

    [Fact]
    public async Task Seat_assignment_by_membership_of_another_owners_baby_or_an_unknown_id_is_404()
    {
        var holder = await NewSeededUserAsync();
        await MakePremiumAsync(holder);
        var otherOwner = await NewOwnerAsync("Outra");
        var otherBaby = await CreateBabyAsync(otherOwner);
        var foreignCaregiver = await JoinAsync(otherOwner, otherBaby);

        var foreign = await AssignByMembershipAsync(holder, foreignCaregiver.MembershipId);
        var unknown = await AssignByMembershipAsync(holder, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(foreignCaregiver.Session)));
    }

    [Fact]
    public async Task A_caregiver_cannot_assign_a_seat_using_the_holders_family()
    {
        var holder = await NewSeededUserAsync();
        await GrantGuardianConsentAsync(holder.UserId);
        await MakePremiumAsync(holder);
        var baby = await CreateBabyAsync(holder);
        var caregiver = await JoinAsync(holder, baby);
        var friend = await NewUserAsync();

        var response = await AssignByEmailAsync(caregiver.Session, friend.Email);   // o caregiver é titular só da PRÓPRIA família (sem plano)

        Assert.Equal(HttpStatusCode.Conflict, response.Status);
        Assert.Equal("NO_ACTIVE_SUBSCRIPTION", response.Code);
        Assert.Equal("FREE", PlanOf(await GetEntitlementAsync(friend)));
    }

    [Fact]
    public async Task The_public_service_answers_yes_only_to_the_family_and_its_members()
    {
        var holder = await NewSeededUserAsync();
        await GrantGuardianConsentAsync(holder.UserId);
        await MakePremiumAsync(holder);
        var baby = await CreateBabyAsync(holder);
        var caregiver = await JoinAsync(holder, baby);
        var partner = await NewUserAsync();
        await AssignByEmailAsync(holder, partner.Email);
        var outsider = await NewUserAsync();
        var family = await AdminScalarAsync<Guid>($"SELECT id FROM nina.family WHERE owner_user_id = '{holder.UserId}'");
        var ct = CancellationToken.None;

        Assert.True(await Service.UserHasFeatureAsync(holder.UserId, "charts.month", ct));
        Assert.True(await Service.UserHasFeatureAsync(partner.UserId, "charts.month", ct));
        Assert.False(await Service.UserHasFeatureAsync(outsider.UserId, "charts.month", ct));
        Assert.True(await Service.UserHasFeatureAsync(outsider.UserId, "tracking.basic", ct));            // OPEN
        Assert.False(await Service.UserHasFeatureAsync(holder.UserId, "export.pdf", ct));                 // GATED sem plano
        Assert.False(await Service.UserHasFeatureAsync(holder.UserId, "legacy.off", ct));                 // DISABLED
        Assert.False(await Service.UserHasFeatureAsync(holder.UserId, "does.not.exist", ct));
        Assert.False(await Service.UserHasFeatureAsync(holder.UserId, new string('x', 101), ct));

        Assert.True(await Service.FamilyHasFeatureAsync(holder.UserId, family, "charts.month", ct));
        Assert.True(await Service.FamilyHasFeatureAsync(partner.UserId, family, "charts.month", ct));
        Assert.False(await Service.FamilyHasFeatureAsync(outsider.UserId, family, "charts.month", ct));    // sem oráculo sobre família alheia
        Assert.False(await Service.FamilyHasFeatureAsync(caregiver.Session.UserId, family, "charts.month", ct));   // cuidador sem assento não integra o entitlement

        Assert.True(await Service.BabyHasFeatureAsync(holder.UserId, baby, "charts.month", ct));
        Assert.True(await Service.BabyHasFeatureAsync(caregiver.Session.UserId, baby, "charts.month", ct));    // o bebê é da família premium
        Assert.False(await Service.BabyHasFeatureAsync(outsider.UserId, baby, "charts.month", ct));            // sem vínculo com o bebê
        Assert.False(await Service.BabyHasFeatureAsync(holder.UserId, Guid.NewGuid(), "charts.month", ct));
    }

    [Fact]
    public async Task The_service_follows_the_entitlement_when_it_expires()
    {
        var holder = await NewSeededUserAsync();
        await MakePremiumAsync(holder);
        Assert.True(await Service.UserHasFeatureAsync(holder.UserId, "charts.month", CancellationToken.None));

        await ExpireEntitlementInDbAsync(holder.UserId);

        Assert.False(await Service.UserHasFeatureAsync(holder.UserId, "charts.month", CancellationToken.None));
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        var value = await cmd.ExecuteScalarAsync();
        return value is long l ? l : 0L;
    }
}
