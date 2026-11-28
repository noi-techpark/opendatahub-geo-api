// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Npgsql;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>Applies the embedded layer migrations at startup, before anything reads the layer tables.</summary>
public sealed class LayerMigrator(NpgsqlDataSource dataSource, ILogger<LayerMigrator> logger) : IHostedService
{
    private const string ResourcePrefix = "OpenDataHubVectorTileApi.Migrations.";

    // Serialises the migrations of instances starting together; an arbitrary constant of this service.
    private const long MigrationLock = 17304820;

    // A migration that alters a table waits for its ACCESS EXCLUSIVE lock behind running tile reads and, while it
    // waits, blocks every read queued after it. A short lock timeout keeps that wait short; the attempt is rolled
    // back and repeated until the lock is free.
    private const string LockTimeout = "3s";
    private const int Attempts = 40;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    // Each script runs once and is recorded in layer_migration: even an IF NOT EXISTS DDL locks its table (ALTER TABLE
    // in AccessExclusive mode), which a restart must not do to the tables tiles read.
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var migrations = await MigrationsAsync(cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await MigrateAsync(migrations, cancellationToken);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable && attempt < Attempts)
            {
                logger.LogWarning("Layer migration waited {LockTimeout} for a table lock, attempt {Attempt} of {Attempts}",
                    LockTimeout, attempt, Attempts);
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }
    }

    private async Task MigrateAsync(List<(string Name, string Script)> migrations, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SET LOCAL lock_timeout = '{LockTimeout}';
            SELECT pg_advisory_xact_lock({MigrationLock});
            CREATE TABLE IF NOT EXISTS layer_migration (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now());
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        foreach (var (name, script) in migrations)
        {
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM layer_migration WHERE name = @name)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("name", name);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                continue;
            command.CommandText = script + "\nINSERT INTO layer_migration (name) VALUES (@name);";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<List<(string Name, string Script)>> MigrationsAsync(CancellationToken cancellationToken)
    {
        var assembly = typeof(LayerMigrator).Assembly;
        var migrations = new List<(string, string)>();
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith(ResourcePrefix) && n.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            migrations.Add((resource[ResourcePrefix.Length..], await reader.ReadToEndAsync(cancellationToken)));
        }
        return migrations;
    }
}
