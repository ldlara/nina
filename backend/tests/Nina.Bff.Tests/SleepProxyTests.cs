using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Nina.Bff.Tests;

public sealed class SleepProxyTests
{
    private const string Baby = "7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21";

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Last = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", "\"7\"");
            return response;
        }
    }

    private static WebApplicationFactory<Program> Create(RecordingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddHttpClient<ApiForwarder>().ConfigurePrimaryHttpMessageHandler(() => handler)));

    [Theory]
    [InlineData("GET", "/v1/babies/" + Baby + "/predictions/sleep")]
    [InlineData("GET", "/v1/babies/" + Baby + "/sleep-preferences")]
    [InlineData("PUT", "/v1/babies/" + Baby + "/sleep-preferences")]
    [InlineData("DELETE", "/v1/babies/" + Baby + "/sleep-preferences")]
    [InlineData("GET", "/v1/reference-data")]
    public async Task Sleep_routes_are_forwarded_with_path_body_authorization_if_match_and_return_the_etag(string method, string path)
    {
        var handler = new RecordingHandler();
        using var factory = Create(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Authorization", "Bearer abc");
        if (method == "PUT")
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"3\"");
            request.Content = new StringContent("""{"target_nap_count":3,"bedtime_from":"19:30","bedtime_to":"20:30"}""", Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(path, handler.Last!.RequestUri!.PathAndQuery);
        Assert.Equal(new HttpMethod(method), handler.Last.Method);
        Assert.Equal("Bearer abc", handler.Last.Headers.GetValues("Authorization").Single());
        Assert.Equal("\"7\"", response.Headers.ETag!.Tag);
        if (method == "PUT")
        {
            Assert.Equal("\"3\"", handler.Last.Headers.GetValues("If-Match").Single());
            Assert.Equal("""{"target_nap_count":3,"bedtime_from":"19:30","bedtime_to":"20:30"}""", handler.LastBody);
        }
        else
        {
            Assert.Null(handler.LastBody);
        }
    }

    [Theory]
    [InlineData("POST", "/v1/babies/" + Baby + "/predictions/sleep")]
    [InlineData("PUT", "/v1/babies/" + Baby + "/predictions/sleep")]
    [InlineData("PATCH", "/v1/babies/" + Baby + "/sleep-preferences")]
    [InlineData("POST", "/v1/babies/" + Baby + "/sleep-preferences")]
    [InlineData("DELETE", "/v1/reference-data")]
    [InlineData("PUT", "/v1/reference-data")]
    [InlineData("GET", "/v1/babies/nao-e-uuid/sleep-preferences")]
    [InlineData("GET", "/v1/babies/nao-e-uuid/predictions/sleep")]
    public async Task Routes_outside_the_contract_do_not_exist_in_the_bff(string method, string path)
    {
        var handler = new RecordingHandler();
        using var factory = Create(handler);
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), CancellationToken.None);

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.Null(handler.Last);
    }
}
