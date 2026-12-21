using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.InteropServices;

namespace Chameleon.Tls;

/// <summary>
/// Полнодуплексная обёртка над блокирующим синхронным потоком BouncyCastle TLS.
/// Базовый Stream сериализует ReadAsync/WriteAsync общим семафором, а BC-поток
/// переопределяет только синхронные Read/Write - поэтому одновременные чтение и
/// запись через базовую реализацию встают в тупик. Здесь чтение и запись независимы,
/// записи сериализуются своим замком.
///
/// Чтение: выделенный поток в цикле читает из BC в <see cref="Pipe"/>, ReadAsync берёт
/// из него. Раньше каждое чтение было Task.Run - переход в пул и занятый поток пула
/// на всё время ожидания сети, на каждую TLS-запись.
/// </summary>
public sealed class BcDuplexStream(Stream inner) : Stream
{
    private const int ReadChunk = 32 * 1024;

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly Pipe _inbound = new(new PipeOptions(
        pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19,
        readerScheduler: PipeScheduler.ThreadPool, writerScheduler: PipeScheduler.Inline,
        useSynchronizationContext: false));

    private int _pumpStarted;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _pumpStarted, 1) == 0)
            new Thread(Pump) { IsBackground = true, Name = "bc-tls-read" }.Start();

        PipeReader reader = _inbound.Reader;
        while (true)
        {
            ReadResult result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> data = result.Buffer;
            if (!data.IsEmpty)
            {
                int n = (int)Math.Min(buffer.Length, data.Length);
                data.Slice(0, n).CopyTo(buffer.Span);
                reader.AdvanceTo(data.GetPosition(n));
                return n;
            }

            reader.AdvanceTo(data.End);
            if (result.IsCompleted) return 0;
        }
    }

    /// <summary>Блокирующее чтение BC на своём потоке; backpressure - через порог Pipe.</summary>
    private void Pump()
    {
        PipeWriter writer = _inbound.Writer;
        try
        {
            while (true)
            {
                Memory<byte> memory = writer.GetMemory(ReadChunk);
                if (!MemoryMarshal.TryGetArray<byte>(memory, out var seg))
                    throw new InvalidOperationException("Pipe выдал память без массива");

                int n = inner.Read(seg.Array!, seg.Offset, seg.Count);
                if (n <= 0) break;
                writer.Advance(n);

                FlushResult flush = writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                if (flush.IsCompleted || flush.IsCanceled) break;
            }

            writer.Complete();
        }
        catch (Exception ex)
        {
            writer.Complete(ex);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                if (MemoryMarshal.TryGetArray(buffer, out var seg))
                {
                    inner.Write(seg.Array!, seg.Offset, seg.Count);
                }
                else
                {
                    byte[] tmp = buffer.ToArray();
                    inner.Write(tmp, 0, tmp.Length);
                }

                inner.Flush();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() => inner.Flush();
    // Тоже через Pipe: после запуска потока чтения прямой inner.Read украл бы данные.
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] b, int o, int c)
    {
        inner.Write(b, o, c);
        inner.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose(); // рвёт блокирующий Read - поток чтения завершится сам
            _inbound.Reader.Complete();
            _writeLock.Dispose();
        }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
}