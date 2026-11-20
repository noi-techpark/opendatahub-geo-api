// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

public sealed class LayerSpoolTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "geo-spool-test-" + Guid.NewGuid().ToString("N"));

    private LayerSpool Spool(long? maxBodyBytes = null) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GEO_INGEST_SPOOL_DIR"] = _directory,
            ["GEO_INGEST_MAX_BODY_BYTES"] = maxBodyBytes?.ToString()
        }).Build(), NullLogger<LayerSpool>.Instance);

    private string[] Files() => Directory.Exists(_directory) ? Directory.GetFiles(_directory) : [];

    [Fact]
    public async Task MultiMegabyteBodyIsCopiedExactly()
    {
        var spool = Spool();
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var body = new GeneratedSequenceStream(100_000);
        var (path, length) = await spool.WriteAsync(new HashingStream(body, expected), default);
        Assert.True(length > 10 * 1024 * 1024);
        Assert.Equal(body.Produced, length);
        Assert.Equal(length, new FileInfo(path).Length);
        await using (var file = spool.Open(path))
            Assert.Equal(expected.GetHashAndReset(), await SHA256.HashDataAsync(file));
        spool.Delete(path);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task BodyOverTheLimitStopsReadingAndLeavesNoFile()
    {
        const long limit = 1024 * 1024;
        using var body = new GeneratedSequenceStream(1_000_000);
        var error = await Assert.ThrowsAsync<BodyTooLargeException>(() => Spool(limit).WriteAsync(body, default));
        Assert.Equal(limit, error.Limit);
        Assert.True(body.Produced < limit + 256 * 1024);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task CancelledUploadLeavesNoFile()
    {
        using var body = new GeneratedSequenceStream(100_000, 64 * 1024);
        using var cancellation = new CancellationTokenSource();
        var write = Spool().WriteAsync(body, cancellation.Token);
        await body.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(Files());
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task EmptyBodyHasZeroLength()
    {
        var (path, length) = await Spool().WriteAsync(new MemoryStream(), default);
        Assert.Equal(0, length);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ResetRemovesLeftoverSpoolFiles()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "stale.geojsonseq"), "{}");
        Spool().Reset();
        Assert.Empty(Files());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void NonPositiveLimitIsRejected(string limit)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GEO_INGEST_MAX_BODY_BYTES"] = limit }).Build();
        Assert.Throws<InvalidOperationException>(() => new LayerSpool(configuration, NullLogger<LayerSpool>.Instance));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private sealed class HashingStream(Stream inner, IncrementalHash hash) : ReadOnlyStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            hash.AppendData(buffer.Span[..read]);
            return read;
        }
    }
}
