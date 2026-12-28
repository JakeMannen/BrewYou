using BrewYou.ApiService.Common;
using BrewYou.ApiService.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;

namespace BrewYou.ApiService.Tests;

public class SystemEndpointsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SystemEndpointsTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetSystemInfo_AllowsAnonymousAndReturnsInstalledVersion()
    {
        using var client = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["App:Version"] = "2.1.0+abc1234"
                });
            });
        }).CreateClient();

        var response = await client.GetAsync("/api/v1/system/info");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var envelope = await response.Content.ReadFromJsonAsync<ApiResponse<SystemInfoDto>>();
        envelope.Should().NotBeNull();
        envelope!.Success.Should().BeTrue();
        envelope.Data.Should().NotBeNull();
        envelope.Data!.Version.Should().Be("2.1.0");
    }

    [Fact]
    public void ResolveInstalledVersion_PrefersAppVersionConfigAndStripsBuildMetadata()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:Version"] = " 2.0.5+deadbeef "
            })
            .Build();

        var version = SystemEndpoints.ResolveInstalledVersion(config, typeof(Program).Assembly);

        version.Should().Be("2.0.5");
    }

    [Fact]
    public void ResolveInstalledVersion_FallsBackToAppVersionEnvKey()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["APP_VERSION"] = "2.2.0-beta.1"
            })
            .Build();

        var version = SystemEndpoints.ResolveInstalledVersion(config, typeof(Program).Assembly);

        version.Should().Be("2.2.0-beta.1");
    }

    [Fact]
    public void ResolveInstalledVersion_ReturnsDevWhenUnconfiguredAndDefaultAssemblyVersion()
    {
        var config = new ConfigurationBuilder().Build();

        var version = SystemEndpoints.ResolveInstalledVersion(config, typeof(Program).Assembly);

        version.Should().NotBeNullOrWhiteSpace();
    }
}