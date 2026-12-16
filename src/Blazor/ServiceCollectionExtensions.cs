using Microsoft.Extensions.DependencyInjection;

namespace MCEPatcher.Blazor;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMcePatcher(this IServiceCollection services)
    {
        services.AddScoped<McePatcherJsInterop>();
        services.AddScoped<IMcePatcherWasmService, McePatcherWasmService>();
        return services;
    }
}
