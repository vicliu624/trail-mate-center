using System.Net;
using TrailMateCenter.Services;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Tests;

public sealed class HostLinkWorkspaceTests
{
    [Fact]
    public async Task PackagedToolsServeScriptsMapsAndWorkerOnlyOnLoopback()
    {
        using var host = new HostLinkWorkspace(48739);
        Assert.True(host.Origin.IsLoopback);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = host.Origin };
        foreach (var (tool, bundle) in new[] { ("device", "device"), ("tracks", "tracks"), ("geocaching", "page") })
        {
            var html = await client.GetStringAsync($"{tool}/?lang=zh-Hans");
            Assert.Contains($"./dist/{bundle}.js", html);
            foreach (var ext in new[] { "js", "css" })
            {
                using var response = await client.GetAsync($"{tool}/dist/{bundle}.{ext}");
                response.EnsureSuccessStatusCode();
                Assert.True(response.Content.Headers.ContentLength > 1000);
                Assert.Equal(ext == "js" ? "text/javascript" : "text/css", response.Content.Headers.ContentType?.MediaType);
            }
        }
        foreach (var path in new[] { "geocaching/dist/reticulum-worker.js", "geocaching/data/countries.json",
            "geocaching/data/seas.json", "geocaching/network.json" })
            Assert.NotEmpty(await client.GetStringAsync(path));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("device/src/device.jsx")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("device/", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public void ManagementWireValuesMatchFirmware()
    {
        Assert.Equal(0x20, (int)HostLinkFrameType.ManagementRequest);
        Assert.Equal(0x21, (int)HostLinkFrameType.ManagementResponse);
        Assert.Equal(0x87, (int)HostLinkFrameType.ManagementEvent);
        Assert.Equal(1u << 10, (uint)HostLinkCapabilities.CapManagement);
        Assert.Equal(1u << 15, (uint)HostLinkCapabilities.CapIntegratedLoRaIfac);
    }
}
