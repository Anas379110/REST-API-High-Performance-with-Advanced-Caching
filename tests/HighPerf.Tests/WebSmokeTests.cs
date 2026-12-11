using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace HighPerf.Tests;

public class WebSmokeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public WebSmokeTests(WebApplicationFactory<Program> factory) => _factory = factory.WithWebHostBuilder(b => b.UseEnvironment("Testing"));

    [Fact]
    public async Task Metrics_endpoint_responds()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/metrics");
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("l1Hits", body);
    }

    [Fact]
    public async Task Health_reports_degraded_when_db_unreachable()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("degraded", body);
    }
    [Theory]
    [InlineData("/", "<html lang=\"en\">", "href=\"/ar/\"")]
    [InlineData("/ar/", "<html lang=\"ar\" dir=\"rtl\">", "hreflang=\"en\"")]
    public async Task Landing_pages_expose_language_navigation_and_share_image(string path, string language, string alternate)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(language, body);
        Assert.Contains(alternate, body);
        Assert.Contains("property=\"og:image\" content=\"https://rest-cache-api.onrender.com/og.png\"", body);
    }

    [Fact]
    public async Task Share_image_is_served_as_png_with_expected_dimensions()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/og.png");
        response.EnsureSuccessStatusCode();
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        var png = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal(1200, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(630, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
    }
}
