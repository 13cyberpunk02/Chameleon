using System.Security.Cryptography;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Chameleon.Tls;

/// <summary>
/// BcTlsCrypto, у которого шифрование TLS-записей AES-GCM делает системный
/// <see cref="AesGcm"/> (AES-NI / ARMv8 Crypto) вместо управляемого AES BouncyCastle.
/// Рукопожатие, ClientHello и отпечаток JA3/JA4 не меняются - подменяется только
/// симметричный шифр записей после рукопожатия. Управляемый GCM BouncyCastle был
/// главным потребителем CPU клиента и выделял массивы на каждую запись.
/// </summary>
public sealed class FastBcTlsCrypto(SecureRandom entropySource) : BcTlsCrypto(entropySource)
{
    protected override TlsAeadCipher CreateCipher_Aes_Gcm(TlsCryptoParameters cryptoParams, int cipherKeySize,
        int macSize)
    {
        if (!AesGcm.IsSupported || macSize != AesGcm.TagByteSizes.MaxSize)
            return base.CreateCipher_Aes_Gcm(cryptoParams, cipherKeySize, macSize);

        return new TlsAeadCipher(cryptoParams, new NativeAesGcmImpl(isEncrypting: true),
            new NativeAesGcmImpl(isEncrypting: false), cipherKeySize, macSize, TlsAeadCipher.AEAD_GCM);
    }
}

/// <summary>Адаптер <see cref="AesGcm"/> к контракту BouncyCastle <see cref="TlsAeadCipherImpl"/>.</summary>
internal sealed class NativeAesGcmImpl(bool isEncrypting) : TlsAeadCipherImpl, IDisposable
{
    private AesGcm? _aes;
    private byte[] _nonce = [];
    private byte[]? _additionalData;
    private int _macSize = 16;

    public void SetKey(byte[] key, int keyOff, int keyLen) => SetKey(key.AsSpan(keyOff, keyLen));

    public void SetKey(ReadOnlySpan<byte> key)
    {
        _aes?.Dispose();
        _aes = new AesGcm(key, AesGcm.TagByteSizes.MaxSize);
    }

    public void Init(byte[] nonce, int macSize, byte[] additionalData)
    {
        _nonce = nonce;
        _macSize = macSize;
        _additionalData = additionalData;
    }

    public int GetOutputSize(int inputLength) => isEncrypting ? inputLength + _macSize : inputLength - _macSize;

    public int DoFinal(byte[] input, int inputOffset, int inputLength, byte[] output, int outputOffset)
        => DoFinal(null, input, inputOffset, inputLength, output, outputOffset);

    public int DoFinal(byte[]? additionalData, byte[] input, int inputOffset, int inputLength, byte[] output,
        int outputOffset)
    {
        AesGcm aes = _aes ?? throw new InvalidOperationException("Ключ AES-GCM не задан");
        ReadOnlySpan<byte> aad = Combine(_additionalData, additionalData);

        // BouncyCastle шифрует на месте (тот же массив, то же смещение) - AesGcm это допускает.
        // Частичное перекрытие допускать нельзя: тогда вход сначала копируется.
        byte[] src = input;
        int srcOff = inputOffset;
        if (ReferenceEquals(input, output) && inputOffset != outputOffset)
        {
            src = input.AsSpan(inputOffset, inputLength).ToArray();
            srcOff = 0;
        }

        if (isEncrypting)
        {
            aes.Encrypt(_nonce, src.AsSpan(srcOff, inputLength), output.AsSpan(outputOffset, inputLength),
                output.AsSpan(outputOffset + inputLength, _macSize), aad);
            return inputLength + _macSize;
        }

        int ciphertextLength = inputLength - _macSize;
        if (ciphertextLength < 0) throw new TlsFatalAlert(AlertDescription.bad_record_mac);
        try
        {
            aes.Decrypt(_nonce, src.AsSpan(srcOff, ciphertextLength), src.AsSpan(srcOff + ciphertextLength, _macSize),
                output.AsSpan(outputOffset, ciphertextLength), aad);
        }
        catch (AuthenticationTagMismatchException e)
        {
            throw new TlsFatalAlert(AlertDescription.bad_record_mac, e);
        }

        return ciphertextLength;
    }

    public void Reset()
    {
    }

    public void Dispose() => _aes?.Dispose();

    private static ReadOnlySpan<byte> Combine(byte[]? first, byte[]? second)
    {
        if (first is null or { Length: 0 }) return second;
        if (second is null or { Length: 0 }) return first;
        byte[] both = new byte[first.Length + second.Length]; // на практике не бывает: AAD передают одним способом
        first.CopyTo(both, 0);
        second.CopyTo(both, first.Length);
        return both;
    }
}
