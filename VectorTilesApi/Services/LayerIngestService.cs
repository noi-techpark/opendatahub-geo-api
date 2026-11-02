// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Threading.Channels;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services;

public sealed class LayerIngestService(LayerStore store, IHttpClientFactory httpClientFactory,
    ILogger<LayerIngestService> logger) : BackgroundService
{
    private record Load(string Key, string Version, string Source, Guid Id, CancellationTokenSource Cancellation);

    private readonly Channel<Load> _queue = Channel.CreateUnbounded<Load>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, Load> _active = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _accepting = true;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await store.InitializeAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    public async Task<LayerStatus> IngestAsync(string key, LayerIngestRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_accepting)
                throw new InvalidOperationException("Layer ingest is shutting down.");
            var load = new Load(key, request.Version, request.Source, Guid.NewGuid(), new CancellationTokenSource());
            LayerStatus status;
            try
            {
                status = await store.BeginAsync(key, request.Version, load.Id, cancellationToken);
            }
            catch
            {
                load.Cancellation.Dispose();
                throw;
            }
            if (_active.TryGetValue(key, out var previous))
                previous.Cancellation.Cancel();
            _active[key] = load;
            _queue.Writer.TryWrite(load);
            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await store.DeleteAsync(key, cancellationToken);
            if (_active.Remove(key, out var load))
                load.Cancellation.Cancel();
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tasks = new List<Task>();
        try
        {
            // Drain queued requests on shutdown too, so they receive failure status and dispose their tokens.
            await foreach (var load in _queue.Reader.ReadAllAsync())
            {
                tasks.RemoveAll(t => t.IsCompleted);
                tasks.Add(RunAsync(load, stoppingToken));
            }
        }
        finally
        {
            await Task.WhenAll(tasks);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _accepting = false;
            _queue.Writer.TryComplete();
        }
        finally
        {
            _gate.Release();
        }
        await base.StopAsync(cancellationToken);
    }

    private async Task RunAsync(Load load, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(load.Cancellation.Token, stoppingToken);
        // Includes response-body streaming, which HttpClient.Timeout does not cover with ResponseHeadersRead.
        cancellation.CancelAfter(TimeSpan.FromHours(1));
        var token = cancellation.Token;
        try
        {
            using var client = httpClientFactory.CreateClient("layer-ingest");
            using var response = await client.GetAsync(load.Source, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var batch = new List<LayerFeature>(256);
            var batchSize = 0;
            await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream, token))
            {
                batch.Add(feature);
                batchSize += feature.Geometry.GetRawText().Length + feature.Props.GetRawText().Length;
                if (batch.Count < 256 && batchSize < 1024 * 1024)
                    continue;
                if (!await store.AppendAsync(load.Key, load.Version, load.Id, batch, token))
                    throw new OperationCanceledException("Ingest superseded.");
                batch.Clear();
                batchSize = 0;
            }
            if (batch.Count > 0 && !await store.AppendAsync(load.Key, load.Version, load.Id, batch, token))
                throw new OperationCanceledException("Ingest superseded.");
            if (!await store.PublishAsync(load.Key, load.Id, token))
                throw new OperationCanceledException("Ingest superseded.");
        }
        catch (Exception ex)
        {
            var error = ex switch
            {
                OperationCanceledException => "Ingest cancelled or timed out.",
                InvalidDataException => ex.Message,
                HttpRequestException => "Source download failed.",
                _ => "Layer ingest failed."
            };
            logger.LogWarning(ex, "Layer ingest {Key}/{RequestId} failed: {Error}", load.Key, load.Id, error);
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await store.FailAsync(load.Key, load.Id, error, cleanup.Token);
            }
            catch (Exception cleanupError)
            {
                logger.LogError(cleanupError, "Could not clean up layer ingest {Key}/{RequestId}", load.Key, load.Id);
            }
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                if (_active.TryGetValue(load.Key, out var current) && current.Id == load.Id)
                    _active.Remove(load.Key);
                load.Cancellation.Dispose();
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
