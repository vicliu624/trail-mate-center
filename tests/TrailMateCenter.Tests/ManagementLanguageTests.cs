using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class ManagementLanguageTests
{
    [Fact]
    public async Task DynamicLanguageRuntimeLoadsFromPackagedOrigin()
    {
        using var host = new HostLinkWorkspace(48740);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = host.Origin };
        using var runtime = await client.GetAsync("i18n/management-runtime.js");
        runtime.EnsureSuccessStatusCode();
        Assert.Equal("text/javascript", runtime.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await client.GetStringAsync("i18n/zh-Hans.js"));
        Assert.NotEmpty(await client.GetStringAsync("i18n/en.js"));
    }
}
