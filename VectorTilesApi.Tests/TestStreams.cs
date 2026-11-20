// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Text;

namespace VectorTilesApi.Tests;

public abstract class ReadOnlyStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Produces GeoJSONSeq point features on demand, so a multi-MB body never exists in memory as a whole.
/// With <paramref name="holdAfterBytes"/>, it stops after that many bytes until <see cref="Release"/> is called.
/// </summary>
public sealed class GeneratedSequenceStream(int features, long holdAfterBytes = long.MaxValue) : ReadOnlyStream
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[] _line = [];
    private int _lineOffset;
    private int _next;

    public long Produced { get; private set; }
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static string Feature(int i) => string.Create(CultureInfo.InvariantCulture,
        $$$"""{"type":"Feature","id":"f-{{{i}}}","properties":{"layer":"stops","name":"Generated stop {{{i}}}"},"geometry":{"type":"Point","coordinates":[{{{11 + i % 1000 * 0.001}}},{{{46 + i / 1000 * 0.001}}}]}}""") + "\n";

    public void Release() => _release.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Produced >= holdAfterBytes && !_release.Task.IsCompleted)
        {
            Held.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }
        if (_lineOffset == _line.Length)
        {
            if (_next == features)
                return 0;
            _line = Encoding.UTF8.GetBytes(Feature(_next++));
            _lineOffset = 0;
        }
        var size = Math.Min(buffer.Length, _line.Length - _lineOffset);
        _line.AsMemory(_lineOffset, size).CopyTo(buffer);
        _lineOffset += size;
        Produced += size;
        return size;
    }
}

/// <summary>Passes the inner stream through, then holds at its end until the reader cancels.</summary>
public sealed class HeldAtEndStream(Stream inner) : ReadOnlyStream
{
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        if (read > 0)
            return read;
        Held.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        finally
        {
            Cancelled.TrySetResult();
        }
        return 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }
}
