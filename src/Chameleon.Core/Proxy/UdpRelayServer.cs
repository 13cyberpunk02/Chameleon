using System.Net;
using System.Net.Sockets;
using Chameleon.Core.Session;

namespace Chameleon.Core.Proxy;

/// <summary>
/// Серверная сторона UDP: поток сессии (StreamKind.Udp) ⇄ реальные UDP-датаграммы.
/// Исходящие датаграммы отправляются сокетом того же семейства, что и адрес
/// назначения (IPv4/IPv6 создаются лениво - работает и там, где IPv6 выключен).
/// Ответы кадрируются обратно с адресом источника.
/// </summary>
public static class UdpRelayServer
{
    public static async Task RunAsync(ChameleonStream stream, CancellationToken ct)
    {
        var sockets = new Dictionary<AddressFamily, Socket>();
        var recvTasks = new List<Task>();
        var writeLock = new SemaphoreSlim(1, 1);

        // Кэш DNS на время жизни UDP-потока. Раньше доменная цель резолвилась на КАЖДУЮ
        // датаграмму: для QUIC/игр/звонков это лишний DNS-запрос и задержка на каждый пакет.
        // Обработчик вызывается последовательно - замок не нужен.
        var dnsCache = new Dictionary<string, (IPAddress Address, long ExpiresTicks)>(StringComparer.Ordinal);

        try
        {
            await UdpDatagram.ReadLoopAsync(stream.Input, async (target, payload, c) =>
            {
                IPEndPoint dst;
                try
                {
                    dst = target.AddressType == UdpTarget.Domain
                        ? await ResolveCachedAsync(dnsCache, target, c).ConfigureAwait(false)
                        : await target.ResolveAsync(c).ConfigureAwait(false);
                }
                catch
                {
                    return;
                }

                Socket? sock = GetOrCreate(sockets, dst.AddressFamily, recvTasks, stream, writeLock, ct);
                if (sock is null) return;
                try
                {
                    await sock.SendToAsync(payload, SocketFlags.None, dst, c).ConfigureAwait(false);
                }
                catch
                {
                    // ignored
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in sockets.Values)
            {
                try
                {
                    s.Close();
                }
                catch
                {
                    // ignored
                }
            }

            try
            {
                await Task.WhenAll(recvTasks).ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            writeLock.Dispose();
        }
    }

    private const int DnsTtlMs = 60_000;
    private const int MaxDnsEntries = 256;

    private static async ValueTask<IPEndPoint> ResolveCachedAsync(
        Dictionary<string, (IPAddress Address, long ExpiresTicks)> cache, UdpTarget target, CancellationToken ct)
    {
        string host = target.HostString;
        long now = Environment.TickCount64;
        if (!cache.TryGetValue(host, out var entry) || entry.ExpiresTicks < now)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            if (cache.Count >= MaxDnsEntries) cache.Clear();

            // IPv4, если есть: первым часто приходит IPv6, а на многих VPS у него нет маршрута -
            // датаграммы уходили в никуда (TCP-путь перебирает адреса сам, UDP - нет).
            IPAddress chosen = addresses[0];
            foreach (IPAddress a in addresses)
                if (a.AddressFamily == AddressFamily.InterNetwork)
                {
                    chosen = a;
                    break;
                }

            entry = (chosen, now + DnsTtlMs);
            cache[host] = entry;
        }

        return new IPEndPoint(entry.Address, target.Port);
    }

    private static Socket? GetOrCreate(
        Dictionary<AddressFamily, Socket> sockets, AddressFamily family, List<Task> recvTasks,
        ChameleonStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        if (sockets.TryGetValue(family, out var existing)) return existing;
        Socket sock;
        try
        {
            sock = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            sock.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            try
            {
                // Буфер по умолчанию (~64 КБ на Windows, ~200 КБ на Linux) переполняется на
                // всплесках (QUIC-загрузка, видео): ядро молча выбрасывает датаграммы.
                sock.ReceiveBufferSize = 1 << 20;
                sock.SendBufferSize = 1 << 20;
            }
            catch
            {
                // ignored: ОС может ограничить размер
            }
        }
        catch
        {
            return null;
        }

        sockets[family] = sock;
        recvTasks.Add(ReceiveLoopAsync(sock, stream, writeLock, ct));
        return sock;
    }

    private static async Task ReceiveLoopAsync(Socket sock, ChameleonStream stream, SemaphoreSlim writeLock,
        CancellationToken ct)
    {
        byte[] buf = new byte[65535];
        var from = new IPEndPoint(
            sock.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await sock.ReceiveFromAsync(buf, SocketFlags.None, from, ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            var src = (IPEndPoint)r.RemoteEndPoint;
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await UdpDatagram.WriteAsync(stream, UdpTarget.FromEndPoint(src), buf.AsMemory(0, r.ReceivedBytes), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
            finally
            {
                writeLock.Release();
            }
        }
    }
}