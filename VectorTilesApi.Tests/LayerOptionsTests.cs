// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

public class LayerOptionsTests
{
    private static LayerOptions Read(Dictionary<string, string?> settings)
    {
        var options = new LayerOptions();
        LayerOptions.Bind(options, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return options;
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["PG_CONNECTION"] = "Host=db;Database=geo;Username=geo",
        ["GEO_INGEST_TOKEN"] = "secret"
    };

    private static IEnumerable<string> Failures(LayerOptions options) =>
        new LayerOptionsValidator().Validate(null, options).Failures ?? [];

    [Fact]
    public void DefaultsNeedOnlyTheDatabaseAndTheToken()
    {
        var options = Read(Valid());

        Assert.Empty(Failures(options));
        Assert.Equal(TimeSpan.FromHours(1), options.LoadTimeout);
        Assert.Equal(2, options.MaxLoads);
        Assert.Equal(8, options.MaxQueued);
        Assert.Equal(TimeSpan.FromSeconds(30), options.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), options.TileCacheTtl);
        Assert.Equal(new LayerFilterLimits(64, 256), options.FilterLimits);
    }

    [Fact]
    public void EveryVariableIsRead()
    {
        var settings = Valid();
        settings["GEO_INGEST_LOAD_TIMEOUT_SECONDS"] = "600";
        settings["GEO_INGEST_MAX_LOADS"] = "3";
        settings["GEO_INGEST_MAX_QUEUED"] = "0";
        settings["GEO_INGEST_STALE_SECONDS"] = "40";
        settings["GEO_INGEST_MAX_BODY_BYTES"] = "1024";
        settings["GEO_INGEST_SPOOL_DIR"] = "/spool";
        settings["GEO_TILE_CACHE_SECONDS"] = "0";
        settings["GEO_TILE_CACHE_MAX_BYTES"] = "4096";
        settings["GEO_TILE_RENDER_CONCURRENCY"] = "4";
        settings["GEO_INGEST_SET_MAX_ELEMENTS"] = "8";
        settings["GEO_INGEST_SET_MAX_ELEMENT_LENGTH"] = "32";

        var options = Read(settings);

        Assert.Empty(Failures(options));
        Assert.Equal((TimeSpan.FromMinutes(10), 3, 0, TimeSpan.FromSeconds(10), 1024L, "/spool"),
            (options.LoadTimeout, options.MaxLoads, options.MaxQueued, options.HeartbeatInterval, options.MaxBodyBytes, options.SpoolDirectory));
        Assert.Equal((TimeSpan.Zero, 4096L, 4), (options.TileCacheTtl, options.TileCacheMaxBytes, options.RenderConcurrency));
        Assert.Equal(new LayerFilterLimits(8, 32), options.FilterLimits);
    }

    [Fact]
    public void TheConnectionStringFallsBackToConnectionStrings()
    {
        var options = Read(new() { ["ConnectionStrings:PostgreSQL"] = "Host=fallback", ["GEO_INGEST_ENABLED"] = "false" });
        Assert.Equal("Host=fallback", options.ConnectionString);
        Assert.Empty(Failures(options));
    }

    [Theory]
    [InlineData("GEO_INGEST_TOKEN", "", "GEO_INGEST_TOKEN")]
    [InlineData("PG_CONNECTION", "", "PG_CONNECTION")]
    [InlineData("GEO_INGEST_MAX_BODY_BYTES", "0", "GEO_INGEST_MAX_BODY_BYTES")]
    [InlineData("GEO_INGEST_MAX_LOADS", "0", "GEO_INGEST_MAX_LOADS")]
    [InlineData("GEO_INGEST_MAX_QUEUED", "-1", "GEO_INGEST_MAX_QUEUED")]
    [InlineData("GEO_INGEST_LOAD_TIMEOUT_SECONDS", "0", "GEO_INGEST_LOAD_TIMEOUT_SECONDS")]
    [InlineData("GEO_INGEST_STALE_SECONDS", "1", "GEO_INGEST_STALE_SECONDS")]
    [InlineData("GEO_TILE_CACHE_SECONDS", "-1", "GEO_TILE_CACHE_SECONDS")]
    [InlineData("GEO_TILE_CACHE_MAX_BYTES", "0", "GEO_TILE_CACHE_MAX_BYTES")]
    [InlineData("GEO_TILE_RENDER_CONCURRENCY", "0", "GEO_TILE_RENDER_CONCURRENCY")]
    [InlineData("GEO_INGEST_SET_MAX_ELEMENTS", "0", "GEO_INGEST_SET_MAX_ELEMENTS")]
    [InlineData("GEO_INGEST_SET_MAX_ELEMENT_LENGTH", "0", "GEO_INGEST_SET_MAX_ELEMENT_LENGTH")]
    [InlineData("GEO_INGEST_SET_MAX_ELEMENT_LENGTH", "257", "GEO_INGEST_SET_MAX_ELEMENT_LENGTH")]
    public void InvalidValuesAreReportedByName(string name, string value, string reported)
    {
        var settings = Valid();
        settings[name] = value;
        if (name == "PG_CONNECTION")
            settings.Remove(name);
        Assert.Contains(Failures(Read(settings)), f => f.Contains(reported));
    }

    [Theory]
    [InlineData("GEO_INGEST_MAX_LOADS", "two")]
    [InlineData("GEO_INGEST_ENABLED", "maybe")]
    [InlineData("GEO_TILE_CACHE_MAX_BYTES", "99999999999999999999999")]
    public void UnparsableValuesAreReportedByName(string name, string value)
    {
        var settings = Valid();
        settings[name] = value;
        var error = Assert.Throws<OptionsValidationException>(() => Read(settings));
        Assert.Contains(name, error.Message);
    }

    [Fact]
    public void WithIngestDisabledNoTokenIsRequired()
    {
        var settings = Valid();
        settings["GEO_INGEST_TOKEN"] = null;
        settings["GEO_INGEST_ENABLED"] = "false";
        Assert.Empty(Failures(Read(settings)));
    }

    [Fact]
    public void TheRenderCapLeavesConnectionsToReadsAndIngest()
    {
        Assert.Equal(8, new RenderGate(8, 100).Concurrency);
        Assert.Equal(3, new RenderGate(8, 5).Concurrency);
        Assert.Equal(1, new RenderGate(8, 2).Concurrency);
    }
}
