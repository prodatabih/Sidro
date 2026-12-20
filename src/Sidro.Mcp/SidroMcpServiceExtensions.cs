using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;

namespace Sidro.Mcp;

public static class SidroMcpServiceExtensions
{
    public static IServiceCollection AddSidroMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<AiVisibilityRepository>();
        services.AddScoped<ProposalService>();
        services.AddScoped<AiConnectionService>();

        services.AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "Sidro",
                    Version = "3.0.0"
                };
            })
            .WithHttpTransport(http =>
            {
                http.Stateless = true;
            })
            .WithTools<SidroMcpTools>();

        return services;
    }
}
