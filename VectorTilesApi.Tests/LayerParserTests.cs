// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

public class LayerParserTests
{
    [Theory]
    [InlineData("sta-public-transport.gtfs-static", true)]
    [InlineData("0.-", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("STA.gtfs", false)]
    [InlineData("a_b", false)]
    [InlineData("a/b", false)]
    [InlineData("a\n", false)]
    [InlineData("a'--", false)]
    public void KeyValidation(string? key, bool valid) => Assert.Equal(valid, LayerKey.IsValid(key));

    [Fact]
    public async Task ParserAcceptsSequenceWithAndWithoutRecordSeparators()
    {
        var input = "\u001e" + Feature("\"stop-1\"") + "\n\n" + Feature("42");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        var features = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            features.Add(feature);
        Assert.Equal(new[] { "stop-1", "42" }, features.Select(f => f.Fid));
        Assert.All(features, f =>
        {
            Assert.Equal("stops", f.Layer);
            Assert.False(f.Props.TryGetProperty("layer", out _));
            Assert.Equal("Central", f.Props.GetProperty("name").GetString());
            Assert.Equal("Point", f.Geometry.GetProperty("type").GetString());
        });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":\"FeatureCollection\",\"features\":[]}")]
    [InlineData("{\"type\":\"Feature\",\"id\":true}")]
    [InlineData("not-json")]
    [InlineData("{\"type\":\"Feature\",\"id\":1,\"properties\":{\"layer\":\"\"},\"geometry\":{}}")]
    [InlineData("{\"type\":\"Feature\",\"id\":1,\"properties\":{\"layer\":\"stops\"},\"geometry\":null}")]
    public async Task ParserReportsInvalidFeatureAndLine(string invalid)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Feature("1") + "\n" + invalid));
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in GeoJsonSequenceParser.ReadAsync(stream)) { }
        });
        Assert.Contains("line 2", error.Message);
    }

    [Fact]
    public async Task ParserHonorsCancellation()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Feature("1")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in GeoJsonSequenceParser.ReadAsync(stream, cancellation.Token)) { }
        });
    }

    private static string Feature(string id) => $$$"""
        {"type":"Feature","id":{{{id}}},"properties":{"layer":"stops","name":"Central"},"geometry":{"type":"Point","coordinates":[11.35,46.5]}}
        """;
}
