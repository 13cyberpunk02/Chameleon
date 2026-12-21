using System.Security.Cryptography.X509Certificates;
using Chameleon.Core.Transport;

namespace Chameleon.Server;

/// <summary>
/// Текущий сертификат сервера. Если заданы PEM-файлы (например, от Let's Encrypt), раз в минуту
/// проверяет их и подменяет сертификат после выпуска или продления, без перезапуска сервера.
/// Пока файлов нет, отдаёт самоподписанный. PEM на другое имя, чем SNI (остался от прежнего
/// домена после перехода на IP или смены домена), не берётся: он выдал бы старый домен.
/// </summary>
internal sealed class CertificateSource : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly string? _certPem;
    private readonly string? _keyPem;
    private readonly string _sni;
    private readonly Timer? _timer;
    private volatile X509Certificate2 _current;
    private X509Certificate2? _previous; // ещё может участвовать в рукопожатии, начатом до подмены
    private DateTime _loadedStamp;
    private DateTime _rejectedStamp; // чтобы не писать в журнал про тот же чужой файл каждую минуту

    public CertificateSource(string? certPem, string? keyPem, string? pfx, string? pfxPass, string sni)
    {
        _certPem = certPem is { Length: > 0 } ? certPem : null;
        _keyPem = keyPem is { Length: > 0 } ? keyPem : null;
        _sni = sni;

        if (_certPem is not null && _keyPem is not null && TryLoadPem(out var fromPem, out _loadedStamp))
        {
            _current = fromPem;
            IsOwn = true;
        }
        else if (pfx is { Length: > 0 } && File.Exists(pfx))
        {
            _current = LoadPfxBytes(File.ReadAllBytes(pfx), pfxPass);
            IsOwn = true;
        }
        else
        {
            _current = TlsCarrier.CreateSelfSignedCertificate(sni);
        }

        if (_certPem is not null && _keyPem is not null)
            _timer = new Timer(_ => Refresh(), null, CheckInterval, CheckInterval);
    }

    /// <summary>Сертификат настоящий (PEM или PFX), а не самоподписанный.</summary>
    public bool IsOwn { get; private set; }

    public X509Certificate2 Current => _current;

    public string Describe() =>
        $"{_current.GetNameInfo(X509NameType.SimpleName, false)}, " +
        $"{(IsOwn ? "свой" : "самоподписанный")}, до {_current.NotAfter:yyyy-MM-dd}";

    private void Refresh()
    {
        try
        {
            if (!File.Exists(_certPem) || !File.Exists(_keyPem)) return;
            var stamp = Stamp();
            if (stamp == _loadedStamp || stamp == _rejectedStamp) return;
            if (!TryLoadPem(out var fresh, out stamp)) return;

            var old = _previous;
            _previous = _current;
            _current = fresh;
            _loadedStamp = stamp;
            IsOwn = true;
            old?.Dispose();
            Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  [cert] загружен новый сертификат: {Describe()}");
        }
        catch (Exception e)
        {
            // Файлы могут быть записаны наполовину: попробуем в следующий раз.
            Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  [cert] не удалось загрузить сертификат: {e.Message}");
        }
    }

    // Let's Encrypt кладёт в live/ символические ссылки: время берём у настоящих файлов.
    private DateTime Stamp()
    {
        static DateTime Of(string path)
        {
            var info = new FileInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? info;
            return target.LastWriteTimeUtc;
        }

        var a = Of(_certPem!);
        var b = Of(_keyPem!);
        return a > b ? a : b;
    }

    private bool TryLoadPem(out X509Certificate2 certificate, out DateTime stamp)
    {
        certificate = null!;
        stamp = default;
        if (!File.Exists(_certPem) || !File.Exists(_keyPem)) return false;
        stamp = Stamp();
        using var fromPem = X509Certificate2.CreateFromPemFile(_certPem!, _keyPem);
        if (!fromPem.MatchesHostname(_sni))
        {
            _rejectedStamp = stamp;
            Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  [cert] {_certPem} выписан на " +
                              $"{fromPem.GetNameInfo(X509NameType.DnsName, false)}, а SNI сервера {_sni}: " +
                              "не использую, пока не появится сертификат на нужное имя");
            return false;
        }
        // SslStream на Linux требует экспортируемый ключ, загруженный из PKCS#12.
        certificate = LoadPfxBytes(fromPem.Export(X509ContentType.Pfx), null);
        return true;
    }

    private static X509Certificate2 LoadPfxBytes(byte[] pfx, string? pass) =>
        X509CertificateLoader.LoadPkcs12(pfx, pass, X509KeyStorageFlags.Exportable);

    public void Dispose()
    {
        _timer?.Dispose();
        _previous?.Dispose();
        _current.Dispose();
    }
}
