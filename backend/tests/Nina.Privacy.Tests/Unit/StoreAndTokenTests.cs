using Microsoft.Extensions.Options;
using Nina.Privacy.Export;
using Nina.Privacy.Services;
using Nina.SharedKernel.Http;
using Nina.SharedKernel.Security;

namespace Nina.Privacy.Tests.Unit;

public sealed class StoreAndTokenTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nina-export-test-").FullName;

    private static SecretKeys Keys() =>
        new(Options.Create(new SecurityOptions { MasterKey = Convert.ToBase64String(new byte[48]) }), new TestEnv());

    private FileSystemExportStore Store() =>
        new(Options.Create(new PrivacyOptions { Export = new PrivacyExportOptions { Directory = _dir } }), Keys());

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task File_store_encrypts_at_rest_round_trips_and_deletes_idempotently()
    {
        var store = Store();
        var key = ExportKeys.For(Guid.NewGuid());
        await store.SaveAsync(key, "{\"segredo\":\"valor-em-claro\"}"u8.ToArray(), CancellationToken.None);
        var onDisk = await File.ReadAllBytesAsync(Directory.GetFiles(_dir, "*.json", SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("valor-em-claro", System.Text.Encoding.UTF8.GetString(onDisk), StringComparison.Ordinal);
        Assert.Equal("{\"segredo\":\"valor-em-claro\"}", System.Text.Encoding.UTF8.GetString((await store.ReadAsync(key, CancellationToken.None))!));

        onDisk[^1] ^= 0xFF;   // adulteração: a leitura falha fechada
        await File.WriteAllBytesAsync(Directory.GetFiles(_dir, "*.json", SearchOption.AllDirectories).Single(), onDisk);
        Assert.Null(await store.ReadAsync(key, CancellationToken.None));
        await store.DeleteAsync(key, CancellationToken.None);
        await store.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await store.ReadAsync(key, CancellationToken.None));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("exports/../x.json")]
    [InlineData("/etc/passwd")]
    [InlineData("exports/zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz.json")]
    public async Task File_store_rejects_keys_that_are_not_generated_references(string key)
    {
        var store = Store();
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(key, new byte[1], CancellationToken.None));
        Assert.False(ExportKeys.IsValid(key));
    }

    [Fact]
    public void Page_tokens_are_bound_to_kind_owner_and_scope_and_reject_tampering()
    {
        var tokens = new PageTokens(Keys());
        var owner = Guid.NewGuid();
        var token = tokens.Seal(new PageTokens.Cursor("k", owner, Guid.Empty, 42, Guid.Empty));
        Assert.Equal(42, tokens.Open(token, "k", owner, Guid.Empty)!.Number);
        Assert.Null(tokens.Open(null, "k", owner, Guid.Empty));
        Assert.Throws<ProblemException>(() => tokens.Open(token, "other", owner, Guid.Empty));
        Assert.Throws<ProblemException>(() => tokens.Open(token, "k", Guid.NewGuid(), Guid.Empty));
        Assert.Throws<ProblemException>(() => tokens.Open(token, "k", owner, Guid.NewGuid()));
        Assert.Throws<ProblemException>(() => tokens.Open(token + "A", "k", owner, Guid.Empty));
        Assert.Throws<ProblemException>(() => tokens.Open(new string('a', 600), "k", owner, Guid.Empty));
    }

    [Fact]
    public void Download_link_signature_binds_export_and_link_ids()
    {
        var links = new DownloadLinks(Keys(), Options.Create(new PrivacyOptions()));
        var (e, l) = (Guid.NewGuid(), Guid.NewGuid());
        var sig = links.Sign(e, l);
        Assert.True(links.Verify(e, l, sig));
        Assert.False(links.Verify(Guid.NewGuid(), l, sig));
        Assert.False(links.Verify(e, Guid.NewGuid(), sig));
        Assert.False(links.Verify(e, l, null));
        Assert.False(links.Verify(e, l, sig + "x"));
    }

    private sealed class TestEnv : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";

        public string ApplicationName { get; set; } = "t";

        public string ContentRootPath { get; set; } = ".";

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
