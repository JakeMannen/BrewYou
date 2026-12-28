using BrewYou.ApiService.Common;
using System.Reflection;

namespace BrewYou.ApiService.Endpoints;

public record SystemInfoDto(
    string Version
);

public static class SystemEndpoints
{
    public static RouteGroupBuilder MapSystemEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/system")
            .WithTags("System")
            .AllowAnonymous();

        group.MapGet("/info", (IConfiguration configuration) =>
        {
            var version = ResolveInstalledVersion(configuration, typeof(Program).Assembly);
            return Results.Ok(ApiResponse<SystemInfoDto>.Ok(new SystemInfoDto(version)));
        })
        .WithName("GetSystemInfo")
        .Produces<ApiResponse<SystemInfoDto>>(StatusCodes.Status200OK);

        return group;
    }

    public static string ResolveInstalledVersion(IConfiguration configuration, Assembly assembly)
    {
        var configured = configuration["App:Version"] ?? configuration["APP_VERSION"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return NormalizeVersion(configured);
        }

        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var normalized = NormalizeVersion(informational);
            if (!string.Equals(normalized, "1.0.0", StringComparison.Ordinal))
            {
                return normalized;
            }
        }

        return "dev";
    }

    private static string NormalizeVersion(string rawVersion)
    {
        var trimmed = rawVersion.Trim();
        var plusIndex = trimmed.IndexOf('+', StringComparison.Ordinal);
        return plusIndex > 0 ? trimmed[..plusIndex] : trimmed;
    }
}