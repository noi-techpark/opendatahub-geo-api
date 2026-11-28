// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace OpenDataHubVectorTileApi.Services;

public record LayerFeature(string Layer, string Fid, JsonElement Geometry, JsonElement Props);

public static class GeoJsonSequenceParser
{
    public const int DefaultMaxLineBytes = 64 * 1024 * 1024;

    private const byte NewLine = (byte)'\n';
    private const byte RecordSeparator = 0x1e;
    private static readonly byte[] ByteOrderMark = [0xef, 0xbb, 0xbf];

    public static IAsyncEnumerable<LayerFeature> ReadAsync(Stream stream, CancellationToken cancellationToken = default) =>
        ReadAsync(stream, DefaultMaxLineBytes, cancellationToken);

    /// <summary>
    /// Reads one feature per line. A line is never held beyond <paramref name="maxLineBytes"/>: a longer one fails the
    /// sequence with <see cref="InvalidDataException"/> as soon as it crosses the limit.
    /// </summary>
    public static async IAsyncEnumerable<LayerFeature> ReadAsync(Stream stream, int maxLineBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = new byte[65536];
        var line = new ArrayBufferWriter<byte>();
        long lineNumber = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            var start = 0;
            while (start < read)
            {
                var newLine = Array.IndexOf(buffer, NewLine, start, read - start);
                var end = newLine < 0 ? read : newLine;
                if (line.WrittenCount + (end - start) > maxLineBytes)
                    throw new InvalidDataException($"Line {lineNumber + 1} is longer than {maxLineBytes} bytes.");
                line.Write(buffer.AsSpan(start, end - start));
                if (newLine < 0)
                    break;
                start = newLine + 1;
                var feature = ParseLine(line.WrittenMemory, ++lineNumber);
                line.ResetWrittenCount();
                if (feature != null)
                    yield return feature;
            }
        }
        if (line.WrittenCount > 0 && ParseLine(line.WrittenMemory, ++lineNumber) is { } last)
            yield return last;
    }

    // Blank lines and RFC 8142 record separators are skipped; a byte order mark may open the sequence.
    private static LayerFeature? ParseLine(ReadOnlyMemory<byte> line, long lineNumber)
    {
        var span = line.Span;
        if (lineNumber == 1 && span.StartsWith(ByteOrderMark))
            line = line[ByteOrderMark.Length..];
        line = Trim(line);
        if (line.IsEmpty)
            return null;
        try
        {
            return Parse(line);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidDataException($"Invalid GeoJSON feature on line {lineNumber}: {ex.Message}", ex);
        }
    }

    private static ReadOnlyMemory<byte> Trim(ReadOnlyMemory<byte> line)
    {
        static bool Blank(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or RecordSeparator;
        var span = line.Span;
        var start = 0;
        var end = span.Length;
        while (start < end && Blank(span[start]))
            start++;
        while (end > start && Blank(span[end - 1]))
            end--;
        return line[start..end];
    }

    private static LayerFeature Parse(ReadOnlyMemory<byte> line)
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
