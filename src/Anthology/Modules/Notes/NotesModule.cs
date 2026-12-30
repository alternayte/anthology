using Microsoft.EntityFrameworkCore;

namespace Anthology.Modules.Notes;

public static class NotesModule
{
    public static IServiceCollection AddNotesModule(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.AddDbContext<NotesDbContext>(options =>
            options
                .UseNpgsql(configuration.GetConnectionString("DefaultConnection"))
                .UseSnakeCaseNamingConvention()
        );

        return services;
    }
}
