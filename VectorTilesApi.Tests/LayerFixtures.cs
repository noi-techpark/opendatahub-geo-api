// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

public static class LayerFixtures
{
    /// <summary>Loads GeoJSON feature lines as the active version of <paramref name="key"/>, without the HTTP ingest.</summary>
    public static async Task LoadAsync(PostgisApiFactory factory, string key, IEnumerable<string> features)
    {
        var store = factory.Layers;
        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v1", request, [], default);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", features)));
        var parsed = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            parsed.Add(feature);
        Assert.True(await store.AppendAsync(key, "v1", request, parsed, default));
        Assert.True(await store.PublishAsync(key, request, default));
    }
}
