using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Nina.Bff.Tests;

/// <summary>Superfície pública do módulo Subscriptions no BFF: só as rotas do contrato, encaminhadas sem regra de negócio.</summary>
public sealed class SubscriptionsProxyTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Last = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            response.Headers.Add("Idempotent-Replayed", "true");
            return response;
        }
    }

    private static WebApplicationFactory<Program> Create(RecordingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient<ApiForwarder>().ConfigurePrimaryHttpMessageHandler(() => handler)));

    [Theory]
    [InlineData("GET", "/v1/me/entitlements")]
    [InlineData("POST", "/v1/subscriptions/purchases")]
    [InlineData("POST", "/v1/subscriptions/restore")]
    [InlineData("PUT", "/v1/subscriptions/family-seat")]
    [InlineData("DELETE", "/v1/subscriptions/family-seat")]
    public async Task Subscriptions_routes_are_forwarded_with_method_path_body_and_headers(string method, string path)
    {
        var handler = new RecordingHandler();
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Authorization", "Bearer abc");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "11111111-1111-1111-1111-111111111111");
        if (method is "POST" or "PUT")
        {
            request.Content = new StringContent("""{"store":"APPLE"}""", Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(method, handler.Last!.Method.Method);
        Assert.Equal(path, handler.Last.RequestUri!.PathAndQuery);
        Assert.Equal("Bearer abc", handler.Last.Headers.Authorization!.ToString());
        Assert.Equal("11111111-1111-1111-1111-111111111111", handler.Last.Headers.GetValues("Idempotency-Key").Single());
        Assert.Equal(method is "POST" or "PUT" ? """{"store":"APPLE"}""" : null, handler.LastBody);
        Assert.Equal("true", response.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Theory]
    [InlineData("PATCH", "/v1/me/entitlements")]
    [InlineData("POST", "/v1/subscriptions/webhooks/apple")]
    [InlineData("POST", "/v1/subscriptions/webhooks/google")]
    [InlineData("GET", "/v1/subscriptions/family-seat")]
    public async Task Routes_outside_the_contract_do_not_reach_the_api(string method, string path)
    {
        var handler = new RecordingHandler();
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.Null(handler.Last);
    }
}
