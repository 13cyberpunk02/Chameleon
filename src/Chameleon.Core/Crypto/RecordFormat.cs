namespace Chameleon.Core.Crypto;

/// <summary>
/// Размерные константы протокола. (Ранее здесь жил AEAD record-слой; после отказа
/// от TLS-in-TLS шифрование потока делает TLS, а данные кадрируются FrameChannel.)
/// </summary>
public static class RecordFormat
{
    /// <summary>Максимальный размер одного сессионного пакета (открытого текста).</summary>
    public const int MaxPlaintext = 16 * 1024;

    /// <summary>
    /// Максимум, до которого шейпер добивает пакет: вместе с заголовком кадра
    /// (<see cref="Transport.FrameChannel.HeaderSize"/>) это ровно одна полная TLS-запись
    /// (16384). Пакет в 16384 давал запись 16384 + отдельную двухбайтовую - лишнее
    /// шифрование, лишний send() и заметный на проводе хвост.
    /// </summary>
    public const int MaxPadded = MaxPlaintext - Transport.FrameChannel.HeaderSize;
}