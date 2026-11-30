using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Nina.Bff.Tests;

/// <summary>Superfície pública do módulo Privacy no BFF: só as rotas do contrato (e a do link de download), encaminhadas sem regra de negócio.</summary>
public sealed class PrivacyProxyTests
{
    private const string Id = "7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21";

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(respond(request));
        }
    }

    private static WebApplicationFactory<Program> Create(RecordingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient<ApiForwarder>().ConfigurePrimaryHttpMessageHandler(() => handler)));

    [Theory]
    [InlineData("GET", "/v1/me/data-exports?limit=10&page_token=abc")]
    [InlineData("POST", "/v1/me/data-exports")]
    [InlineData("GET", "/v1/me/data-exports/" + Id)]
    [InlineData("POST", "/v1/me/data-exports/" + Id + "/download-links")]
    [InlineData("GET", "/v1/me/deletion-request")]
    [InlineData("POST", "/v1/me/deletion-request")]
    [InlineData("DELETE", "/v1/me/deletion-request")]
    [InlineData("GET", "/v1/me/privacy-requests")]
    [InlineData("POST", "/v1/me/privacy-requests")]
    [InlineData("GET", "/v1/me/privacy-requests/" + Id)]
    [InlineData("DELETE", "/v1/me/privacy-requests/" + Id)]
    [InlineData("GET", "/v1/me/audit-events")]
    [InlineData("GET", "/v1/babies/" + Id + "/audit-events?limit=5")]
    [InlineData("GET", "/v1/downloads/data-exports/" + Id + "?link=" + Id + "&sig=abc")]
    public async Task Every_privacy_route_reaches_the_api_with_the_same_method_path_and_query(string method, string path)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(method, handler.Last!.Method.Method);
        Assert.Equal(path, handler.Last.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task Reauth_and_idempotency_headers_go_up_and_location_and_disposition_come_back()
    {
        var handler = new RecordingHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("""{"id":"x"}""", Encoding.UTF8, "application/json") };
            r.Headers.Location = new Uri("/v1/me/data-exports/" + Id, UriKind.Relative);
            r.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileName = "x.json" };
            return r;
        });
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/me/privacy-requests") { Content = new StringContent("""{"type":"ACCESS"}""", Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("X-Reauth-Token", "reauth-token-value-0123456789");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "11111111-1111-1111-1111-111111111111");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer abc");

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal("/v1/me/data-exports/" + Id, response.Headers.Location!.OriginalString);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("reauth-token-value-0123456789", handler.Last!.Headers.GetValues("X-Reauth-Token").Single());
        Assert.Equal("Bearer abc", handler.Last.Headers.GetValues("Authorization").Single());
    }

    [Theory]
    [InlineData("GET", "/v1/me/data-exports/not-a-guid")]
    [InlineData("PUT", "/v1/me/deletion-request")]
    [InlineData("PATCH", "/v1/me/privacy-requests/" + Id)]
    [InlineData("POST", "/v1/me/audit-events")]
    [InlineData("POST", "/v1/babies/" + Id + "/audit-events")]
    [InlineData("DELETE", "/v1/me/data-exports/" + Id)]
    [InlineData("POST", "/v1/downloads/data-exports/" + Id)]
    [InlineData("GET", "/v1/me/data-exports/" + Id + "/file")]
    public async Task Privacy_routes_outside_the_contract_do_not_exist_on_the_bff(string method, string path)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.Null(handler.Last);
    }
}
