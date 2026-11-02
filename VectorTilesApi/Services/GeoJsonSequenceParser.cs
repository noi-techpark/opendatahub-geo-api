// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace OpenDataHubVectorTileApi.Services;

public record LayerFeature(string Layer, string Fid, JsonElement Geometry, JsonElement Props);

public static class GeoJsonSequenceParser
{
    public static async IAsyncEnumerable<LayerFeature> ReadAsync(Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true, 65536, leaveOpen: true);
        long lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lineNumber++;
            line = line.Trim().TrimStart('\u001e').Trim();
            if (line.Length == 0)
                continue;

            LayerFeature feature;
            try
            {
                feature = Parse(line);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
            {
                throw new InvalidDataException($"Invalid GeoJSON feature on line {lineNumber}: {ex.Message}", ex);
            }
            yield return feature;
        }
    }

    private static LayerFeature Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var type) || type.GetString() != "Feature" ||
            !root.TryGetProperty("id", out var id) || id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
            !root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object ||
            !props.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(layer.GetString()) ||
            !root.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a Feature with an id, properties.layer and geometry.");

        var properties = props.EnumerateObject().Where(p => p.Name != "layer")
            .ToDictionary(p => p.Name, p => p.Value);
        return new LayerFeature(layer.GetString()!, id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText(),
            geometry.Clone(), JsonSerializer.SerializeToElement(properties));
    }
}
