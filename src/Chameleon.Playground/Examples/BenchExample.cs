using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Chameleon.Core.Session;
using Chameleon.Core.Transport;

namespace Chameleon.Playground.Examples;

/// <summary>
/// Нагрузочный тест сессии поверх настоящих TCP+TLS сокетов на loopback.
/// Меряет пропускную способность, задержку ping-pong и аллокации на мегабайт
/// (обе стороны в одном процессе - аллокации клиента и сервера суммируются).
/// Данные сверяются с эталонным шаблоном: порча или перестановка байт = ошибка.
/// Запуск в Release: dotnet run -c Release --project src/Chameleon.Playground -- bench
/// </summary>
public static class BenchExample
{
    private const int PatternSize = 1 << 20;
    private static readonly byte[] Pattern = MakePattern();

    public static async Task RunAsync()
    {
        using X509Certificate2 cert = ExampleHelpers.MakeSelfSignedCert("localhost");
        long mb = long.TryParse(Environment.GetEnvironmentVariable("BENCH_MB"), out long v) ? v : 512;

        Console.WriteLine($".NET {Environment.Version}, ядер: {Environment.ProcessorCount}, объём: {mb} МБ\n");

        // Прогрев JIT/PGO, чтобы первый сценарий не мерил компиляцию.
        await BulkAsync(cert, "прогрев", 64, carriers: 1, streams: 1, upload: true, shaper: null, print: false);

        await BulkAsync(cert, "upload, 1 несущая, 1 поток", mb, 1, 1, upload: true, shaper: null);
        await BulkAsync(cert, "download, 1 несущая, 1 поток", mb, 1, 1, upload: false, shaper: null);
        await BulkAsync(cert, "upload, 1 несущая, 4 потока", mb, 1, 4, upload: true, shaper: null);
        await BulkAsync(cert, "upload, 2 несущие, 1 поток", mb, 2, 1, upload: true, shaper: null);
        await BulkAsync(cert, "upload, шейпер streaming", mb, 1, 1, upload: true,
            shaper: () => new TrafficShaper(new TrafficModel("bench",
                TrafficModel.Streaming.SizeLadder, [])));
        await BulkAsync(cert, "upload, клиент BouncyCastle", mb / 4, 1, 1, upload: true, shaper: null, bc: true);
        await BulkAsync(cert, "download, клиент BouncyCastle", mb / 4, 1, 1, upload: false, shaper: null, bc: true);
        await PingPongAsync(cert, 5000);
    }

    private static readonly string? Only = Environment.GetEnvironmentVariable("BENCH_ONLY");

    private static async Task BulkAsync(X509Certificate2 cert, string name, long totalMb, int carriers, int streams,
        bool upload, Func<TrafficShaper>? shaper, bool print = true, bool bc = false)
    {
        if (print && Only is not null && !name.Contains(Only, StringComparison.OrdinalIgnoreCase)) return;
        var (client, server) = await ConnectAsync(cert, carriers, shaper, bc);
        await using (client)
        await using (server)
        {
            ChameleonSession sender = upload ? client : server;
            ChameleonSession receiver = upload ? server : client;

            long perStream = totalMb * 1024 * 1024 / streams;
            var accepted = new List<Task<long>>();
            var allAccepted = new TaskCompletionSource();
            receiver.StreamAccepted = st =>
            {
                lock (accepted)
                {
                    accepted.Add(Task.Run(() => DrainAndVerifyAsync(st)));
                    if (accepted.Count == streams) allAccepted.TrySetResult();
                }
            };

            // Для download поток открывает клиент (как в жизни), а данные шлёт сервер.
            var opened = new List<ChameleonStream>();
            var serverSide = new List<ChameleonStream>();
            if (!upload)
            {
                var gotStreams = new TaskCompletionSource();
                server.StreamAccepted = st =>
                {
                    lock (serverSide)
                    {
                        serverSide.Add(st);
                        if (serverSide.Count == streams) gotStreams.TrySetResult();
                    }
                };
                for (int i = 0; i < streams; i++) opened.Add(await client.OpenStreamAsync("bench", 1));
                await gotStreams.Task;
                lock (accepted)
                {
                    foreach (var st in opened) accepted.Add(Task.Run(() => DrainAndVerifyAsync(st)));
                    allAccepted.TrySetResult();
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            using AllocListener? allocs = Environment.GetEnvironmentVariable("BENCH_ALLOC") == "1" && print ? new AllocListener() : null;
            var sw = Stopwatch.StartNew();

            var writers = new List<Task>();
            for (int i = 0; i < streams; i++)
            {
                int idx = i;
                writers.Add(Task.Run(async () =>
                {
                    ChameleonStream st = upload
                        ? await sender.OpenStreamAsync("bench", 1)
                        : serverSide[idx];
                    await WritePatternAsync(st, perStream);
                }));
            }

            using var watchdog = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!watchdog.IsCancellationRequested)
                {
                    await Task.Delay(3000);
                    if (watchdog.IsCancellationRequested) break;
                    Console.WriteLine($"  [watchdog] {name}: sent={sender.BytesSent} recv={receiver.BytesReceived} " +
                                      $"carriers={sender.CarrierCount}/{receiver.CarrierCount} rtt={sender.RttMs} writersDone={writers.Count(w => w.IsCompleted)}");
                }
            });
            await Task.WhenAll(writers);
            await allAccepted.Task;
            long[] got = await Task.WhenAll(accepted);
            watchdog.Cancel();
            sw.Stop();

            long alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            long bytes = got.Sum();
            if (bytes != perStream * streams)
                throw new InvalidOperationException($"{name}: принято {bytes} из {perStream * streams}");

            if (!print) return;
            double mbs = bytes / 1048576.0 / sw.Elapsed.TotalSeconds;
            Console.WriteLine(
                $"{name,-32} {mbs,8:F0} МБ/с ({mbs * 8 / 1024,5:F2} Гбит/с)  " +
                $"аллок: {alloc / (double)(bytes / 1048576),8:F0} Б/МБ  " +
                $"GC0/1/2: {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2}");
            allocs?.Print();
        }
    }

    private static async Task PingPongAsync(X509Certificate2 cert, int rounds)
    {
        var (client, server) = await ConnectAsync(cert, 1, null, false);
        await using (client)
        await using (server)
        {
            server.StreamAccepted = st => _ = Task.Run(async () =>
            {
                while (true)
                {
                    var r = await st.Input.ReadAsync();
                    if (r.Buffer.Length > 0)
                    {
                        byte[] echo = System.Buffers.BuffersExtensions.ToArray(r.Buffer);
                        st.Input.AdvanceTo(r.Buffer.End);
                        await st.WriteAsync(echo);
                    }
                    else st.Input.AdvanceTo(r.Buffer.End);

                    if (r.IsCompleted) break;
                }
            });

            ChameleonStream s = await client.OpenStreamAsync("bench", 1);
            byte[] msg = new byte[64];
            var lat = new double[rounds];
            for (int i = -200; i < rounds; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                await s.WriteAsync(msg);
                int need = msg.Length;
                while (need > 0)
                {
                    var r = await s.Input.ReadAsync();
                    need -= (int)r.Buffer.Length;
                    s.Input.AdvanceTo(r.Buffer.End);
                }

                if (i >= 0) lat[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            }

            Array.Sort(lat);
            Console.WriteLine($"{"ping-pong 64 Б",-32} p50 {lat[rounds / 2],6:F0} мкс   p99 {lat[rounds * 99 / 100],6:F0} мкс");
        }
    }

    private static async Task WritePatternAsync(ChameleonStream st, long total)
    {
        long sent = 0;
        const int chunk = 64 * 1024; // как Relay: читает из сокета по 64 КБ
        while (sent < total)
        {
            int off = (int)(sent % PatternSize);
            int n = (int)Math.Min(Math.Min(chunk, PatternSize - off), total - sent);
            await st.WriteAsync(Pattern.AsMemory(off, n));
            sent += n;
        }

        await st.CompleteOutputAsync();
    }

    private static async Task<long> DrainAndVerifyAsync(ChameleonStream st)
    {
        long pos = 0;
        while (true)
        {
            var r = await st.Input.ReadAsync();
            foreach (var seg in r.Buffer)
            {
                ReadOnlySpan<byte> span = seg.Span;
                while (!span.IsEmpty)
                {
                    int off = (int)(pos % PatternSize);
                    int n = Math.Min(span.Length, PatternSize - off);
                    if (!span[..n].SequenceEqual(Pattern.AsSpan(off, n)))
                        throw new InvalidOperationException($"Порча данных на смещении {pos}");
                    span = span[n..];
                    pos += n;
                }
            }

            st.Input.AdvanceTo(r.Buffer.End);
            if (r.IsCompleted) return pos;
        }
    }

    private static async Task<(ChameleonSession Client, ChameleonSession Server)> ConnectAsync(
        X509Certificate2 cert, int carriers, Func<TrafficShaper>? shaper, bool bc)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var ep = (IPEndPoint)listener.LocalEndpoint;

        ChameleonSession? client = null, server = null;
        for (int i = 0; i < carriers; i++)
        {
            var cs = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Tune(cs);
            Task connect = cs.ConnectAsync(ep);
            Socket ss = await listener.AcceptSocketAsync();
            Tune(ss);
            await connect;

            Task<Stream> serverTls = TlsCarrier.Server(cert)(ss, CancellationToken.None);
            Stream clientTls = await (bc ? Chameleon.Tls.BcTlsCarrier.Client("localhost") : TlsCarrier.Client("localhost"))(cs, CancellationToken.None);
            var cch = new FrameChannel(clientTls);
            var sch = new FrameChannel(await serverTls);

            if (client is null)
            {
                client = ChameleonSession.Start(cch, isClient: true, shaper?.Invoke());
                server = ChameleonSession.Start(sch, isClient: false, shaper?.Invoke());
            }
            else
            {
                client.AddCarrier(cch);
                server!.AddCarrier(sch);
            }
        }

        return (client!, server!);
    }

    private static void Tune(Socket s)
    {
        s.NoDelay = true;
        s.ReceiveBufferSize = 1 << 22;
        s.SendBufferSize = 1 << 22;
    }

    private static byte[] MakePattern()
    {
        var p = new byte[PatternSize];
        new Random(42).NextBytes(p);
        return p;
    }
}
