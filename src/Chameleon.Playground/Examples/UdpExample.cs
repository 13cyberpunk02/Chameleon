using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Chameleon.Core.Protocol;
using Chameleon.Core.Proxy;
using Chameleon.Core.Session;
using Chameleon.Core.Transport;

namespace Chameleon.Playground.Examples;

/// <summary>
/// UDP через сессию: клиент шлёт датаграммы в UDP-поток, сервер (UdpRelayServer)
/// отправляет их настоящему UDP-эхо-серверу и возвращает ответы. Цели - и IP, и домен
/// (путь с DNS-кэшем). Проверяется, что все ответы вернулись целыми.
/// </summary>
public static class UdpExample
{
    public static async Task RunAsync()
    {
        using var echo = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        echo.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        echo.ReceiveBufferSize = 4 << 20; // 2000 датаграмм разом не должны упереться в буфер эха
        int echoPort = ((IPEndPoint)echo.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            byte[] buf = new byte[65535];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var r = await echo.ReceiveFromAsync(buf, SocketFlags.None, any, stop.Token);
                    await echo.SendToAsync(buf.AsMemory(0, r.ReceivedBytes), SocketFlags.None, r.RemoteEndPoint);
                }
                catch
                {
                    break;
                }
            }
        });

        var (c, s) = DuplexStream.CreatePair();
        await using var client = ChameleonSession.Start(new FrameChannel(c), isClient: true);
        await using var server = ChameleonSession.Start(new FrameChannel(s), isClient: false);
        server.StreamAccepted = st => _ = UdpRelayServer.RunAsync(st, stop.Token);

        ChameleonStream udp = await client.OpenStreamAsync("0.0.0.0", 0, StreamKind.Udp);

        const int count = 2000;
        int received = 0, corrupted = 0;
        var done = new TaskCompletionSource();
        _ = UdpDatagram.ReadLoopAsync(udp.Input, (src, payload, _) =>
        {
            int seq = BitConverter.ToInt32(payload);
            if (payload.Length != 64 + seq % 900 || payload[^1] != (byte)seq) corrupted++;
            if (Interlocked.Increment(ref received) == count) done.TrySetResult();
            return ValueTask.CompletedTask;
        }, stop.Token);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            byte[] payload = new byte[64 + i % 900];
            BitConverter.TryWriteBytes(payload, i);
            payload[^1] = (byte)i;
            UdpTarget target = i % 2 == 0
                ? UdpTarget.FromEndPoint(new IPEndPoint(IPAddress.Loopback, echoPort))
                : UdpTarget.FromDomain("localhost", (ushort)echoPort);
            await UdpDatagram.WriteAsync(udp, target, payload, CancellationToken.None);
        }

        await Task.WhenAny(done.Task, Task.Delay(10_000));
        stop.Cancel();

        Console.WriteLine($"отправлено {count} датаграмм (половина на домен localhost), вернулось {received}, " +
                          $"испорчено {corrupted}, {sw.ElapsedMilliseconds} мс");
        Console.WriteLine(received == count && corrupted == 0
            ? "UDP через туннель работает, ответы целы ✓"
            : "ОШИБКА: потерялись или испортились датаграммы");
    }
}
