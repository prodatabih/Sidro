using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Sidro.Data;

public static class SidroDataServiceExtensions
{
    public static IServiceCollection AddSidroData(this IServiceCollection services, SidroDataOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);

        services.AddSingleton(options);
        services.AddSingleton<BlobStore>();

        var connectionString = $"Data Source={options.DbPath};Cache=Shared;Mode=ReadWriteCreate;Foreign Keys=True;";
        services.AddDbContext<SidroDbContext>(o => o.UseSqlite(connectionString));

        services.AddScoped<ItemRepository>();
        services.AddScoped<ReferenceRepository>();
        return services;
    }
}
