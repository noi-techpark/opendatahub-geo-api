// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// The configuration of the layer ingest and the layer tiles, read once from the environment and validated at
/// startup (<see cref="LayerOptionsValidator"/>). Each property names its variable.
/// </summary>
public sealed class LayerOptions
{
    /// <summary><c>PG_CONNECTION</c>, or <c>ConnectionStrings:PostgreSQL</c>: geo-api's own PostGIS database.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary><c>GEO_INGEST_ENABLED</c> (default true): whether this instance accepts and runs ingests.</summary>
    public bool IngestEnabled { get; set; } = true;

    /// <summary><c>GEO_INGEST_TOKEN</c>: the bearer token of ingest and delete; required when ingest is enabled.</summary>
    public string IngestToken { get; set; } = "";

    /// <summary>
    /// <c>GEO_INGEST_SPOOL_DIR</c>: where request bodies wait for their load. An instance claims it with a lock file
    /// and refuses to start on a directory another instance holds.
    /// </summary>
    public string SpoolDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "geo-api-ingest");

    /// <summary><c>GEO_INGEST_MAX_BODY_BYTES</c> (default 2 GiB).</summary>
    public long MaxBodyBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// <c>GEO_INGEST_MAX_LINE_BYTES</c> (default 64 MiB): longest line, so longest feature, of a GeoJSONSeq body; a
    /// longer one fails the load.
    /// </summary>
    public int MaxLineBytes { get; set; } = GeoJsonSequenceParser.DefaultMaxLineBytes;

    /// <summary><c>GEO_INGEST_MAX_LOADS</c> (default 2): loads of this instance writing to the database at once.</summary>
    public int MaxLoads { get; set; } = 2;

    /// <summary>
    /// <c>GEO_INGEST_MAX_QUEUED</c> (default 8): accepted loads waiting for a slot. An ingest beyond them waits
    /// before its body is read, so spooled bodies never exceed (loads + queued) times the body limit.
    /// </summary>
    public int MaxQueued { get; set; } = 8;

    /// <summary><c>GEO_INGEST_LOAD_TIMEOUT_SECONDS</c> (default 3600): longest load, from its start to its swap.</summary>
    public TimeSpan LoadTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// <c>GEO_INGEST_STALE_SECONDS</c> (default 120): a load whose instance has not renewed it for this long is
    /// taken as interrupted and cleaned by any instance. Instances renew theirs every quarter of it.
    /// </summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// <c>GEO_INGEST_SET_MAX_ELEMENTS</c> (default 64): most elements a feature's property declared <c>set</c> may
    /// hold; a feature with more fails the load.
    /// </summary>
    public int MaxSetElements { get; set; } = LayerFilterLimits.Default.MaxSetElements;

    /// <summary>
    /// <c>GEO_INGEST_SET_MAX_ELEMENT_LENGTH</c> (default and maximum 256, the longest value a filter lists): longest
    /// element, in UTF-16 code units, of a property declared <c>set</c>; a longer one fails the load.
    /// </summary>
    public int MaxSetElementLength { get; set; } = LayerFilterLimits.Default.MaxSetElementLength;

    /// <summary><c>GEO_TILE_CACHE_SECONDS</c> (default 60; 0 switches the cache off).</summary>
    public TimeSpan TileCacheTtl { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary><c>GEO_TILE_CACHE_MAX_BYTES</c> (default 64 MiB).</summary>
    public long TileCacheMaxBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary><c>GEO_TILE_RENDER_CONCURRENCY</c> (default 8): tile renders running in the database at once.</summary>
    public int RenderConcurrency { get; set; } = 8;

    /// <summary>
    /// Connections that tile renders always leave to status reads and ingest: the render cap is clamped to the
    /// pool size minus these.
    /// </summary>
    public const int ReservedConnections = 2;

    public int MaxPoolSize => new NpgsqlConnectionStringBuilder(ConnectionString).MaxPoolSize;

    public TimeSpan HeartbeatInterval => StaleAfter / 4;

    public LayerFilterLimits FilterLimits => new(MaxSetElements, MaxSetElementLength);

    /// <summary>Reads every variable; an unparsable value leaves its property invalid for the validator to report.</summary>
    public static void Bind(LayerOptions options, IConfiguration configuration)
    {
        options.ConnectionString = configuration["PG_CONNECTION"] is { Length: > 0 } connection
            ? connection
            : configuration.GetConnectionString("PostgreSQL") ?? "";
        options.IngestEnabled = Read(configuration, "GEO_INGEST_ENABLED", options.IngestEnabled, bool.Parse);
        options.IngestToken = configuration["GEO_INGEST_TOKEN"] ?? "";
        if (configuration["GEO_INGEST_SPOOL_DIR"] is { Length: > 0 } directory)
            options.SpoolDirectory = directory;
        options.MaxBodyBytes = Read(configuration, "GEO_INGEST_MAX_BODY_BYTES", options.MaxBodyBytes, ParseLong);
        options.MaxLineBytes = Read(configuration, "GEO_INGEST_MAX_LINE_BYTES", options.MaxLineBytes, ParseInt);
        options.MaxLoads = Read(configuration, "GEO_INGEST_MAX_LOADS", options.MaxLoads, ParseInt);
        options.MaxQueued = Read(configuration, "GEO_INGEST_MAX_QUEUED", options.MaxQueued, ParseInt);
        options.LoadTimeout = Read(configuration, "GEO_INGEST_LOAD_TIMEOUT_SECONDS", options.LoadTimeout, ParseSeconds);
        options.StaleAfter = Read(configuration, "GEO_INGEST_STALE_SECONDS", options.StaleAfter, ParseSeconds);
        options.MaxSetElements = Read(configuration, "GEO_INGEST_SET_MAX_ELEMENTS", options.MaxSetElements, ParseInt);
        options.MaxSetElementLength = Read(configuration, "GEO_INGEST_SET_MAX_ELEMENT_LENGTH", options.MaxSetElementLength, ParseInt);
        options.TileCacheTtl = Read(configuration, "GEO_TILE_CACHE_SECONDS", options.TileCacheTtl, ParseSeconds);
        options.TileCacheMaxBytes = Read(configuration, "GEO_TILE_CACHE_MAX_BYTES", options.TileCacheMaxBytes, ParseLong);
        options.RenderConcurrency = Read(configuration, "GEO_TILE_RENDER_CONCURRENCY", options.RenderConcurrency, ParseInt);
    }

    private static T Read<T>(IConfiguration configuration, string name, T fallback, Func<string, T> parse)
    {
        if (configuration[name] is not { Length: > 0 } value)
            return fallback;
        try
        {
            return parse(value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new OptionsValidationException(name, typeof(LayerOptions), [$"{name} is not valid: {ex.Message}"]);
        }
    }

    private static int ParseInt(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    private static long ParseLong(string value) => long.Parse(value, CultureInfo.InvariantCulture);
    private static TimeSpan ParseSeconds(string value) => TimeSpan.FromSeconds(ParseLong(value));
}

public sealed class LayerOptionsValidator : IValidateOptions<LayerOptions>
{
    public ValidateOptionsResult Validate(string? name, LayerOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(options.ConnectionString))
            errors.Add("PG_CONNECTION or ConnectionStrings:PostgreSQL is required.");
        else if (!IsConnectionString(options.ConnectionString))
            errors.Add("PG_CONNECTION is not a valid connection string.");
        if (options.IngestEnabled && string.IsNullOrWhiteSpace(options.IngestToken))
            errors.Add("GEO_INGEST_TOKEN is required while GEO_INGEST_ENABLED is true.");
        if (options.MaxBodyBytes <= 0)
            errors.Add("GEO_INGEST_MAX_BODY_BYTES must be positive.");
        if (options.MaxLineBytes <= 0)
            errors.Add("GEO_INGEST_MAX_LINE_BYTES must be positive.");
        if (options.MaxLoads < 1)
            errors.Add("GEO_INGEST_MAX_LOADS must be at least 1.");
        if (options.MaxQueued < 0)
            errors.Add("GEO_INGEST_MAX_QUEUED must not be negative.");
        if (options.LoadTimeout <= TimeSpan.Zero)
            errors.Add("GEO_INGEST_LOAD_TIMEOUT_SECONDS must be positive.");
        if (options.StaleAfter < TimeSpan.FromSeconds(4))
            errors.Add("GEO_INGEST_STALE_SECONDS must be at least 4.");
        if (options.MaxSetElements < 1)
            errors.Add("GEO_INGEST_SET_MAX_ELEMENTS must be at least 1.");
        if (options.MaxSetElementLength < 1 || options.MaxSetElementLength > LayerFilterDeclarations.MaxValueLength)
            errors.Add($"GEO_INGEST_SET_MAX_ELEMENT_LENGTH must be between 1 and {LayerFilterDeclarations.MaxValueLength}, " +
                "the longest value a filter lists.");
        if (options.TileCacheTtl < TimeSpan.Zero)
            errors.Add("GEO_TILE_CACHE_SECONDS must not be negative.");
        if (options.TileCacheMaxBytes <= 0)
            errors.Add("GEO_TILE_CACHE_MAX_BYTES must be positive.");
        if (options.RenderConcurrency < 1)
            errors.Add("GEO_TILE_RENDER_CONCURRENCY must be at least 1.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static bool IsConnectionString(string value)
    {
        try
        {
            _ = new NpgsqlConnectionStringBuilder(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
