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
    public async Task ALineLongerThanTheLimitFailsBeforeItIsReadWhole()
    {
        var longLine = Feature("2").Replace("Central", new string('x', 5000));
        using var body = new GeneratedThenLongStream(Encoding.UTF8.GetBytes(Feature("1") + "\n"), Encoding.UTF8.GetBytes(longLine));
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in GeoJsonSequenceParser.ReadAsync(body, 1024)) { }
        });
        Assert.Contains("Line 2", error.Message);
        Assert.True(body.Produced < 1024 + Feature("1").Length + 65536, $"{body.Produced} bytes read");
    }

    [Fact]
    public async Task LinesUpToTheLimitAndAByteOrderMarkAreAccepted()
    {
        var line = Encoding.UTF8.GetBytes(Feature("1"));
        using var stream = new MemoryStream([0xef, 0xbb, 0xbf, .. line, (byte)'\r', (byte)'\n', 0x1e, .. line]);
        var features = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream, line.Length + 4))
            features.Add(feature);
        Assert.Equal(2, features.Count);
    }

    /// <summary>A short line, then one line repeated without end; counts the bytes read.</summary>
    private sealed class GeneratedThenLongStream(byte[] head, byte[] repeated) : ReadOnlyStream
    {
        public long Produced { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var size = Math.Min(buffer.Length, 512);
            for (var i = 0; i < size; i++)
            {
                var position = Produced + i;
                buffer.Span[i] = position < head.Length ? head[position] : repeated[(position - head.Length) % repeated.Length];
            }
            Produced += size;
            return ValueTask.FromResult(size);
        }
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
