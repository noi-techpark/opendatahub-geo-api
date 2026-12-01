// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using OpenDataHubVectorTileApi.Models;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerListIntegrationTests(PostgisApiFactory factory)
{
    private const string Point = """{"type":"Feature","id":"a","properties":{"layer":"stops"},"geometry":{"type":"Point","coordinates":[11.35,46.5]}}""";

    private HttpClient Client(string? token = PostgisApiFactory.Token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task ClearLayersAsync()
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM layer", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task IngestReadyAsync(HttpClient client, string key, string version)
    {
        using var body = new StringContent(Point, Encoding.UTF8, "application/geo+json-seq");
        using var response = await client.PostAsync($"/api/layers/{key}?version={version}", body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await TestWait.UntilAsync(async () =>
        {
            var status = (await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}"))!;
            Assert.NotEqual(LayerState.failed, status.Status);
            return status.Status == LayerState.ready && status.Version == version;
        }, $"{key} {version} to be ready");
    }

    private static async Task<string[]> KeysAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/layers");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["keys"], body.EnumerateObject().Select(property => property.Name));
        return body.GetProperty("keys").EnumerateArray().Select(key => key.GetString()!).ToArray();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token")]
    public async Task ListRequiresBearerToken(string? token)
    {
        using var client = Client(token);
        using var response = await client.GetAsync("/api/layers");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task NoLayersListsAnEmptyArray()
    {
        await ClearLayersAsync();
        using var client = Client();
        using var response = await client.GetAsync("/api/layers");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"keys":[]}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LayersAreListedOnceEachInAscendingOrder()
    {
        await ClearLayersAsync();
        using var client = Client();
        string[] keys = ["b-parking.bolzano.static", "a-parking.bolzano.static", "a-parking.merano.static", "a-parking-x.static"];
        foreach (var key in keys)
            await IngestReadyAsync(client, key, "v1");
        await IngestReadyAsync(client, "a-parking.bolzano.static", "v2");

        Assert.Equal(keys.Order(StringComparer.Ordinal), await KeysAsync(client));
    }

    [Fact]
    public async Task ADeletedLayerLeavesTheList()
    {
        await ClearLayersAsync();
        using var client = Client();
        await IngestReadyAsync(client, "kept.static", "v1");
        await IngestReadyAsync(client, "gone.static", "v1");
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/layers/gone.static")).StatusCode);

        Assert.Equal(["kept.static"], await KeysAsync(client));
    }
}
