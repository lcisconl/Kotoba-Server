using Kotoba.Data.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kotoba.Data;

public static class DataServiceCollectionExtensions
{
    /// <summary>Registers the app-role data source, KotobaDb (with the RLS interceptor), the job queue and the migrator.</summary>
    public static IServiceCollection AddKotobaData(this IServiceCollection services, DataOptions options)
    {
        services.AddSingleton(options);
        var builder = new NpgsqlDataSourceBuilder(options.AppConnectionString);
        builder.EnableDynamicJson();
        var dataSource = builder.Build();
        services.AddSingleton(dataSource);
        services.AddDbContext<KotobaDb>(o => KotobaDb.Configure(o, dataSource));
        services.AddSingleton<JobQueue>();
        services.AddSingleton<Migrator>();
        return services;
    }

    /// <summary>Adds the background queue runner for the given queues.</summary>
    public static IServiceCollection AddQueueWorker(this IServiceCollection services, Action<QueueWorkerOptions> configure)
    {
        var o = new QueueWorkerOptions();
        configure(o);
        services.AddSingleton(o);
        services.AddHostedService<QueueWorker>();
        return services;
    }
}
