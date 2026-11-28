// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Options;
using Npgsql;

namespace OpenDataHubVectorTileApi.Services.Layers;

public static class LayerServiceCollectionExtensions
{
    /// <summary>Registers the layer ingest and the layer tiles; their configuration is validated when the host starts.</summary>
    public static IServiceCollection AddLayers(this IServiceCollection services)
    {
        services.AddOptions<LayerOptions>().Configure<IConfiguration>(LayerOptions.Bind).ValidateOnStart();
        services.AddSingleton<IValidateOptions<LayerOptions>, LayerOptionsValidator>();
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<LayerOptions>>().Value);
        services.AddSingleton(provider => CreateDataSource(provider.GetRequiredService<LayerOptions>()));
        services.AddSingleton<LayerFilterStore>();
        services.AddSingleton<LayerRepository>();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<LayerOptions>();
            return new TileCache(options.TileCacheTtl, options.TileCacheMaxBytes);
        });
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<LayerOptions>();
            return new RenderGate(options.RenderConcurrency, options.MaxPoolSize);
        });
        services.AddSingleton<LayerTileRenderer>();
        services.AddSingleton<LayerTiles>();
        services.AddSingleton<LayerSpool>();
        services.AddSingleton<LayerIngestService>();
        // Hosted services start in this order: the tables exist before ingest cleans or loads.
        services.AddHostedService<LayerMigrator>();
        services.AddHostedService(provider => provider.GetRequiredService<LayerIngestService>());
        return services;
    }

    // Tile queries are short, and their row estimates are rough enough to trigger JIT compilation that costs more than
    // the query and cannot be cancelled while it runs.
    public static NpgsqlDataSource CreateDataSource(LayerOptions options)
    {
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString);
        builder.Options = $"{builder.Options} -c jit=off".Trim();
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }
}
