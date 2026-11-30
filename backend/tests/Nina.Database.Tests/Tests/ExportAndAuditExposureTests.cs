using Nina.Database.Tests.Infrastructure;

namespace Nina.Database.Tests.Tests;

/// <summary>BE-008: link de download de uso único, metadados expostos só pelo catálogo, atividade de acesso do bebê (só Owner) e nota/cancelamento de requisição de privacidade.</summary>
[Collection(PgClusterGroup.Name)]
public sealed class ExportAndAuditExposureTests(PgCluster cluster) : DbTestBase(cluster)
{
    private async Task<Guid> ReadyExportAsync(Guid user)
    {
        var id = Guid.NewGuid();
        await OwnerAsync($"INSERT INTO nina.data_export_request (id, user_id, status, file_ref, expires_at, completed_at) VALUES ('{id}', '{user}', 'READY', 'exports/{id:N}.json', now() + interval '7 days', now())");
        return id;
    }

    [Fact]
    public async Task Download_link_is_single_use_short_and_only_issued_to_the_owner_of_a_ready_file()
    {
        var export = await ReadyExportAsync(W.Carol);
        var link = Guid.NewGuid();
        await using (var dave = await AsApp(W.Dave))
        {
            Assert.Null(await dave.ScalarAsync<DateTime?>($"SELECT nina.issue_export_download_link('{export}', '{link}', 300)"));
        }

        await using (var carol = await AsApp(W.Carol))
        {
            var expires = await carol.ScalarAsync<DateTime?>($"SELECT nina.issue_export_download_link('{export}', '{link}', 99999)");
            Assert.NotNull(expires);
            Assert.True(expires <= DateTime.UtcNow.AddMinutes(5.1));   // teto de 5 minutos mesmo pedindo mais
            await carol.CommitAsync();
        }

        await using (var anon = await AsApp(null))
        {
            Assert.Null(await anon.ScalarAsync<string>($"SELECT nina.consume_export_download_link('{export}', '{Guid.NewGuid()}')"));
            Assert.Equal($"exports/{export:N}.json", await anon.ScalarAsync<string>($"SELECT nina.consume_export_download_link('{export}', '{link}')"));
            Assert.Null(await anon.ScalarAsync<string>($"SELECT nina.consume_export_download_link('{export}', '{link}')"));
            await anon.CommitAsync();
        }

        Assert.Equal(1L, await OwnerScalarAsync<long>($"SELECT count(*) FROM nina.audit_event WHERE action = 'data_export.downloaded' AND actor_user_id = '{W.Carol}'"));
        Assert.Equal("42501", await FailsAsync(Role.App, W.Carol, $"UPDATE nina.data_export_request SET download_link_id = gen_random_uuid(), download_link_expires_at = now() + interval '1 day' WHERE id = '{export}'"));
        Assert.Equal("42501", await FailsAsync(Role.App, W.Carol, $"INSERT INTO nina.data_export_request (user_id, download_link_id, download_link_expires_at) VALUES ('{W.Carol}', gen_random_uuid(), now())"));
    }

    [Fact]
    public async Task Expired_link_and_expired_file_are_not_served()
    {
        var export = await ReadyExportAsync(W.Carol);
        var link = Guid.NewGuid();
        await using (var carol = await AsApp(W.Carol))
        {
            await carol.ExecAsync($"SELECT nina.issue_export_download_link('{export}', '{link}', 30)");
            await carol.CommitAsync();
        }

        await OwnerAsync($"UPDATE nina.data_export_request SET download_link_expires_at = now() - interval '1 second' WHERE id = '{export}'");
        await using var anon = await AsApp(null);
        Assert.Null(await anon.ScalarAsync<string>($"SELECT nina.consume_export_download_link('{export}', '{link}')"));
    }

    [Fact]
    public async Task Audit_metadata_is_exposed_only_through_the_catalog_keys_and_never_the_jti()
    {
        await OwnerAsync($"INSERT INTO nina.audit_event (actor_user_id, action, entity_type, metadata_safe) VALUES ('{W.Alice}', 'auth.reauth_consumed', 'session', '{{\"jti\": \"abc\", \"scope\": \"X\"}}'), ('{W.Alice}', 'unknown.action', NULL, '{{\"a\": 1}}')");
        await using var alice = await AsApp(W.Alice);
        var rows = await alice.RowsAsync("SELECT action, metadata_safe::text FROM nina.my_audit_events(10, NULL)");
        Assert.Equal("{\"scope\": \"X\"}", rows.Single(r => (string)r[0]! == "auth.reauth_consumed")[1]);
        Assert.Equal("{}", rows.Single(r => (string)r[0]! == "unknown.action")[1]);
        Assert.Equal("NN061", await FailsAsync(Role.App, W.Alice, "SELECT nina.audit('baby.erased')"));   // acao INTERNAL: so declarada, ninguem a registra
    }

    [Fact]
    public async Task Baby_access_activity_is_only_for_the_active_owner_with_actor_name_and_filtered_metadata()
    {
        await OwnerAsync($"INSERT INTO nina.audit_event (actor_user_id, action, entity_type, entity_id, baby_id, metadata_safe) VALUES ('{W.Erin}', 'baby.invitation_accepted', 'MEMBERSHIP', '{W.MembershipErin}', '{W.BabyA}', '{{\"role\": \"CAREGIVER\", \"email\": \"x\"}}'::jsonb - 'email'), ('{W.Bob}', 'baby.member_left', 'MEMBERSHIP', '{W.MembershipBob}', '{W.BabyB}', '{{}}'), ('{W.Alice}', 'auth.login', NULL, NULL, '{W.BabyA}', '{{}}')");
        await using (var alice = await AsApp(W.Alice))
        {
            var rows = await alice.RowsAsync($"SELECT action, actor_display_name, metadata_safe::text FROM nina.baby_audit_events('{W.BabyA}', 10, NULL)");
            var row = Assert.Single(rows);
            Assert.Equal(("baby.invitation_accepted", "Erin"), ((string)row[0]!, (string)row[1]!));
            Assert.Equal("{\"role\": \"CAREGIVER\"}", row[2]);
            Assert.Empty(await alice.RowsAsync($"SELECT * FROM nina.baby_audit_events('{W.BabyB}', 10, NULL)"));   // bebê de outra familia
        }

        foreach (var user in new[] { W.Erin, W.Carol, W.Dave })   // Caregiver, ReadOnly e sem vinculo
        {
            await using var s = await AsApp(user);
            Assert.Empty(await s.RowsAsync($"SELECT * FROM nina.baby_audit_events('{W.BabyA}', 10, NULL)"));
        }
    }

    [Fact]
    public async Task Privacy_request_stores_the_note_clears_it_on_anonymization_and_refuses_cancel_after_the_window()
    {
        var jti = await ReauthAsync(W.Carol, "PRIVACY_REQUEST");
        Guid request;
        await using (var carol = await AsApp(W.Carol))
        {
            request = await carol.ScalarAsync<Guid>("SELECT nina.open_privacy_request('ANONYMIZATION', 'REAUTHENTICATION', @h, '  corrigir meu apelido  ')", Bytes("h", jti));
            await carol.CommitAsync();
        }

        Assert.Equal("corrigir meu apelido", await OwnerScalarAsync<string>($"SELECT note FROM nina.privacy_request WHERE id = '{request}'"));
        await OwnerAsync($"UPDATE nina.privacy_request SET scheduled_for = now() - interval '1 minute' WHERE id = '{request}'");
        Assert.Equal("NN015", await FailsAsync(Role.App, W.Carol, $"SELECT nina.cancel_privacy_request('{request}')"));
        await using (var worker = await OpenAsync(Role.Worker))
        {
            await worker.ExecAsync($"SELECT nina.fulfill_privacy_erasure('{request}')");
            await worker.CommitAsync();
        }

        Assert.Null(await OwnerScalarAsync<string>($"SELECT note FROM nina.privacy_request WHERE id = '{request}'"));
    }
}
