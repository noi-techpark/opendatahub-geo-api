// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace VectorTilesApi.Tests;

[CollectionDefinition("PostGIS")]
public class PostgisCollection : ICollectionFixture<PostgisApiFactory> { }

public class PostgisApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Token = "local-test-ingest-token";
    private readonly string _database = "geo_test_" + Guid.NewGuid().ToString("N");
    private string _adminConnection = "";
    public string ConnectionString { get; private set; } = "";
    public ConcurrentDictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> Sources { get; } = new();

    public async Task InitializeAsync()
    {
        _adminConnection = Environment.GetEnvironmentVariable("GEO_TEST_CONNECTION")
            ?? throw new InvalidOperationException("GEO_TEST_CONNECTION must point to a disposable local PostGIS container.");
        await using var admin = new NpgsqlConnection(_adminConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {_database}", admin);
        await create.ExecuteNonQueryAsync();
        ConnectionString = new NpgsqlConnectionStringBuilder(_adminConnection) { Database = _database }.ConnectionString;
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var seed = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "legacy.sql")), connection);
        await seed.ExecuteNonQueryAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PG_CONNECTION"] = ConnectionString,
            ["GEO_INGEST_TOKEN"] = Token
        }));
        builder.ConfigureServices(services => services.AddHttpClient("layer-ingest")
            .ConfigurePrimaryHttpMessageHandler(() => new SourceHandler(Sources)));
    }

    public string Source(string content)
    {
        var path = "/" + Guid.NewGuid().ToString("N");
        Sources[path] = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        return "http://source.test" + path;
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(_adminConnection);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private sealed class SourceHandler(ConcurrentDictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> sources) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            sources.TryGetValue(request.RequestUri!.AbsolutePath, out var source)
                ? source(cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
