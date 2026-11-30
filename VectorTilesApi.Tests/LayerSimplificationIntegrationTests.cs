// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Text;
using System.Text.Json;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerSimplificationIntegrationTests(PostgisApiFactory factory)
{
    private const int Routes = 120;
    private const int VerticesPerRoute = 400;
    private const double StepDegrees = 0.00005;
    private const double JitterDegrees = 0.00001;
    private const double CentreLon = 11.35;
    private const double CentreLat = 46.5;
    private static readonly (double Lon, double Lat) Origin = CentreOfTile(CentreLon, CentreLat, 13);
    private const string Query = "operationmode=tracks&displaytracksonzoomlevel=0";

    private static string Key() => "simplify." + Guid.NewGuid().ToString("N");

    private static (int X, int Y) TileOf(double lon, double lat, int z)
    {
        var n = Math.Pow(2, z);
        var latRad = lat * Math.PI / 180;
        return ((int)((lon + 180) / 360 * n), (int)((1 - Math.Log(Math.Tan(latRad) + 1 / Math.Cos(latRad)) / Math.PI) / 2 * n));
    }

    private static (double Lon, double Lat) CentreOfTile(double lon, double lat, int z)
    {
        var (x, y) = TileOf(lon, lat, z);
        var n = Math.Pow(2, z);
        return ((x + 0.5) / n * 360 - 180, Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (y + 0.5) / n))) * 180 / Math.PI);
    }

    private static string Feature(string id, string type, object coordinates) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer = "shapes", name = id }, geometry = new { type, coordinates }
    });

    // Long wavy lines of closely spaced vertices, as a transit shape is, all leaving the centre of the zoom 13 tile the test reads.
    private static IEnumerable<string> Dense(int seed)
    {
        var random = new Random(seed);
        for (var route = 0; route < Routes; route++)
        {
            var lon = Origin.Lon + (random.NextDouble() - 0.5) * 0.002;
            var lat = Origin.Lat + (random.NextDouble() - 0.5) * 0.002;
            var heading = random.NextDouble() * 2 * Math.PI;
            var coordinates = new double[VerticesPerRoute][];
            for (var i = 0; i < VerticesPerRoute; i++)
            {
                heading += (random.NextDouble() - 0.5) * 0.05;
                lon += StepDegrees * Math.Cos(heading) + (random.NextDouble() - 0.5) * JitterDegrees;
                lat += StepDegrees * Math.Sin(heading) + (random.NextDouble() - 0.5) * JitterDegrees;
                coordinates[i] = [Math.Round(lon, 6), Math.Round(lat, 6)];
            }
            yield return Feature($"route-{route}", "LineString", coordinates);
        }
    }

    private Task LoadAsync(string key, IEnumerable<string> features) => LayerFixtures.LoadAsync(factory, key, features);

    private async Task<byte[]> TileAsync(string key, int z, double lon = CentreLon, double lat = CentreLat)
    {
        var (x, y) = TileOf(lon, lat, z);
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layer/{key}/{z}/{x}/{y}.pbf?{Query}");
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent, response.StatusCode.ToString());
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static long Geometry(IEnumerable<Dictionary<string, object?>> features) =>
        features.Sum(f => Convert.ToInt64(f["$geometryLength"]));

    [Fact]
    public async Task LowZoomTilesOfDenseLinesStaySmallWhileHighZoomTilesKeepTheirDetail()
    {
        var key = Key();
        await LoadAsync(key, Dense(7));

        var low = await TileAsync(key, 6);
        var detailed = await TileAsync(key, 13);

        var lowLines = MvtReader.ReadLayers(low)["shapes"];
        var detailedLines = MvtReader.ReadLayers(detailed)["shapes"];
        Assert.Equal(Routes, lowLines.Count);
        Assert.InRange(low.Length, 1, 12_000);
        Assert.InRange(Geometry(lowLines), 1, 10 * Routes);
        Assert.True(Geometry(detailedLines) > 3 * Geometry(lowLines),
            $"zoom 13 ({Geometry(detailedLines)} integers) should keep the detail zoom 6 ({Geometry(lowLines)}) drops");
    }

    [Fact]
    public async Task ShapesSmallerThanTheToleranceDropOutAtLowZoomAndReturnAtHighZoom()
    {
        var key = Key();
        const double size = 0.0004;
        double[][] ring =
        [
            [CentreLon, CentreLat], [CentreLon + size, CentreLat], [CentreLon + size, CentreLat + size],
            [CentreLon, CentreLat + size], [CentreLon, CentreLat]
        ];
        var tiny = Feature("tiny", "Polygon", new[] { ring });
        await LoadAsync(key, [tiny]);

        Assert.Empty(await TileAsync(key, 5));
        Assert.Single(MvtReader.ReadLayers(await TileAsync(key, 16))["shapes"]);
    }

    [Fact]
    public async Task AreasAreSimplifiedAtLowZoomAndStayRings()
    {
        var key = Key();
        const int vertices = 3000;
        var random = new Random(3);
        var ring = Enumerable.Range(0, vertices + 1).Select(i =>
        {
            var angle = 2 * Math.PI * (i % vertices) / vertices;
            var radius = 0.01 + (i % vertices == 0 ? 0 : (random.NextDouble() - 0.5) * 0.0001);
            return new[] { Math.Round(Origin.Lon + radius * Math.Cos(angle), 6), Math.Round(Origin.Lat + radius * Math.Sin(angle), 6) };
        }).ToArray();
        ring[vertices] = ring[0];
        await LoadAsync(key, [Feature("lake", "Polygon", new[] { ring })]);

        var low = Assert.Single(MvtReader.ReadLayers(await TileAsync(key, 8))["shapes"]);
        var high = Assert.Single(MvtReader.ReadLayers(await TileAsync(key, 13))["shapes"]);

        Assert.InRange(Convert.ToInt64(low["$geometryLength"]), 1, 40);
        Assert.True(Convert.ToInt64(high["$geometryLength"]) > 10 * Convert.ToInt64(low["$geometryLength"]));
    }
}
