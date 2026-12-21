using System.Runtime.CompilerServices;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;

namespace Chameleon.Core.Transport;

/// <summary>
/// Несущая БЕЗ собственного шифрования: конфиденциальность и целостность даёт
/// TLS снаружи. На проводе внутри TLS: len(2, BE) ‖ packet(len). Это убирает
/// двойное шифрование (TLS-in-TLS) - главный оверхед по CPU.
///
/// Запись - конвейер: <see cref="WriteRecordAsync"/> лишь кладёт кадр в исходящий
/// буфер (под коротким замком, без ожидания сети), а отдельный цикл отправки
/// забирает всё накопленное и пишет в TLS крупными кусками. Раньше каждый пакет
/// держал замок на всё время шифрования и send(): отправители выстраивались в
/// очередь, мелкие пакеты (ACK) шли отдельными TLS-записями и syscall'ами.
/// Буфер ограничен (<see cref="OutboundPause"/>) - это и есть backpressure.
///
/// Контракт - <see cref="ICarrierChannel"/>, формат на проводе прежний.
/// </summary>
public sealed class FrameChannel : ICarrierChannel
{
    public const int HeaderSize = 2;
    public const int MaxPacket = 65535;

    /// <summary>Сколько байт может ждать отправки, прежде чем запись начнёт ждать сеть.</summary>
    private const int OutboundPause = 1 << 20;

    private static readonly TimeSpan DrainOnDispose = TimeSpan.FromSeconds(2);

    private readonly Stream _stream;

    // По умолчанию PipeReader читает по 4 КБ: кадр 16 КБ собирался за 4+ чтения, а для
    // BouncyCastle-несущей каждое чтение - это ещё и переход в поток. Читаем крупно.
    private readonly PipeReader _reader;

    // Сегменты по 64 КБ: цикл отправки пишет в TLS кусками, кратными полной записи (16 КБ).
    private readonly Pipe _outbound = new(new PipeOptions(
        pauseWriterThreshold: OutboundPause,
        resumeWriterThreshold: OutboundPause / 2,
        minimumSegmentSize: 64 * 1024,
        readerScheduler: PipeScheduler.ThreadPool,
        writerScheduler: PipeScheduler.Inline,
        useSynchronizationContext: false));

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _sendLoop;
    private volatile Exception? _sendError;
    private long _queued;

    public long QueuedBytes => Volatile.Read(ref _queued);
    private volatile bool _closed;
    private int _disposed;

    public FrameChannel(Stream stream)
    {
        _stream = stream;
        _reader = PipeReader.Create(stream,
            new StreamPipeReaderOptions(bufferSize: 128 * 1024, minimumReadSize: 32 * 1024, leaveOpen: true));
        _sendLoop = SendLoopAsync();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReadRecordAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            ReadResult result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (TryReadFrame(ref buffer, destination.Span, out int written))
            {
                _reader.AdvanceTo(buffer.Start);
                return written;
            }

            if (result.IsCompleted)
            {
                bool clean = buffer.IsEmpty;
                _reader.AdvanceTo(buffer.Start, buffer.End);
                return clean ? -1 : throw new ChameleonProtocolException("Поток оборван посреди кадра");
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    /// <summary>
    /// Ставит кадр в очередь отправки. Завершается, как только кадр скопирован в
    /// исходящий буфер (ждёт сеть только при переполнении буфера). Бросает
    /// исключение, если несущая уже мертва.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask WriteRecordAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (packet.Length > MaxPacket)
            throw new ArgumentException("Пакет больше максимума кадра", nameof(packet));

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDead();

            PipeWriter writer = _outbound.Writer;
            Span<byte> span = writer.GetSpan(HeaderSize + packet.Length);
            BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)packet.Length);
            packet.Span.CopyTo(span[HeaderSize..]);
            writer.Advance(HeaderSize + packet.Length);
            Interlocked.Add(ref _queued, HeaderSize + packet.Length);

            FlushResult flush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (flush.IsCompleted) ThrowIfDead(force: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ThrowIfDead(bool force = false)
    {
        if (_sendError is { } error) throw new IOException("Несущая закрыта", error);
        if (_closed || force) throw new IOException("Несущая закрыта");
    }

    /// <summary>Единственный писатель в поток: забирает всё накопленное и пишет без лишних копий.</summary>
    private async Task SendLoopAsync()
    {
        await Task.Yield(); // не выполнять начало цикла синхронно в конструкторе
        PipeReader reader = _outbound.Reader;
        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync().ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                if (!buffer.IsEmpty)
                {
                    foreach (ReadOnlyMemory<byte> segment in buffer)
                    {
                        await _stream.WriteAsync(segment).ConfigureAwait(false);
                        Interlocked.Add(ref _queued, -segment.Length);
                    }

                    await _stream.FlushAsync().ConfigureAwait(false);
                }

                reader.AdvanceTo(buffer.End);
                if (result.IsCompleted) break;
            }

            await reader.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Несущая умерла на записи: будим ждущих писателей и рвём поток, чтобы
            // упало и чтение - сессия пометит несущую мёртвой и перешлёт её пакеты.
            _sendError = ex;
            await reader.CompleteAsync(ex).ConfigureAwait(false);
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }
    }

    private static bool TryReadFrame(ref ReadOnlySequence<byte> buffer, Span<byte> destination, out int written)
    {
        written = 0;
        if (buffer.Length < HeaderSize) return false;

        Span<byte> header = stackalloc byte[HeaderSize];
        buffer.Slice(0, HeaderSize).CopyTo(header);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header);

        if (buffer.Length < HeaderSize + length) return false;
        if (length > destination.Length)
            throw new ChameleonProtocolException("Кадр больше буфера получателя");

        buffer.Slice(HeaderSize, length).CopyTo(destination);
        written = length;
        buffer = buffer.Slice(HeaderSize + length);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Уже принятые кадры (FIN/RESET перед закрытием) должны уйти, как и раньше,
        // когда запись была синхронной. Но мёртвая сеть не должна задерживать закрытие.
        if (await _writeLock.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false))
        {
            _closed = true;
            await _outbound.Writer.CompleteAsync().ConfigureAwait(false);
            _writeLock.Release();
            await Task.WhenAny(_sendLoop, Task.Delay(DrainOnDispose)).ConfigureAwait(false);
        }
        else
        {
            _closed = true;
        }

        await _reader.CompleteAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);

        try
        {
            await _sendLoop.ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }
}
