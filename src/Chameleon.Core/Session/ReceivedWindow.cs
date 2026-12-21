using Chameleon.Core.Protocol;

namespace Chameleon.Core.Session;

/// <summary>
/// Окно принятых номеров пакетов: битовая маска на <see cref="Size"/> последних номеров
/// (кольцо по pn mod Size). Заменяет SortedSet: добавление O(1) без аллокаций, а ACK
/// собирается проходом по словам маски, а не перебором 4096 узлов дерева.
/// Не потокобезопасно - вызывающий держит замок.
/// </summary>
internal sealed class ReceivedWindow
{
    public const int Size = 4096;
    private const ulong Mask = Size - 1;

    private readonly ulong[] _bits = new ulong[Size / 64];
    private ulong _base;    // самый старый отслеживаемый номер
    private ulong _largest; // самый большой принятый номер
    private bool _any;

    public bool IsEmpty => !_any;

    /// <summary>
    /// Отмечает пакет. true - пакет новый. Номер старше окна тоже считается новым
    /// (как и раньше: помнить его нечем, а дубли данных отсекает пересборка по offset).
    /// </summary>
    public bool Add(ulong pn)
    {
        if (!_any)
        {
            _any = true;
            _largest = pn;
            _base = pn >= Size - 1 ? pn - (Size - 1) : 0;
            return Set(pn);
        }

        if (pn < _base) return true;

        if (pn > _largest)
        {
            ulong newBase = pn >= Size - 1 ? pn - (Size - 1) : 0;
            if (newBase > _base)
            {
                // Освободившиеся ячейки кольца станут ячейками будущих номеров - чистим.
                if (newBase - _base >= Size) Array.Clear(_bits);
                else
                    for (ulong p = _base; p < newBase; p++)
                        _bits[(int)((p & Mask) >> 6)] &= ~(1UL << (int)(p & 63));
                _base = newBase;
            }

            _largest = pn;
        }

        return Set(pn);
    }

    /// <summary>
    /// Заполняет диапазоны ACK сверху вниз (как ждёт <see cref="PacketWriter.WriteAck"/>).
    /// Диапазонов не больше длины <paramref name="ranges"/>: самые старые «дыры» не попадут
    /// в этот ACK, но и пакет не разрастётся за пределы буфера.
    /// </summary>
    public int BuildAck(Span<AckRange> ranges, out ulong largest, out ulong firstRange)
    {
        largest = _largest;
        ulong runLo = Descend(_largest, set: true);
        firstRange = _largest - runLo;

        int count = 0;
        ulong prevLo = runLo;
        while (count < ranges.Length && prevLo > _base)
        {
            ulong gapLo = Descend(prevLo - 1, set: false);
            if (gapLo == _base) break; // ниже только нули
            ulong setHi = gapLo - 1;
            ulong setLo = Descend(setHi, set: true);
            ranges[count++] = new AckRange(prevLo - setHi - 2, setHi - setLo);
            prevLo = setLo;
        }

        return count;
    }

    /// <summary>Наименьший p в [base, start], такой что все биты [p, start] равны <paramref name="set"/>.</summary>
    private ulong Descend(ulong start, bool set)
    {
        ulong full = set ? ulong.MaxValue : 0;
        ulong p = start;
        while (p > _base)
        {
            // p кратен 64 => p-1 - старший бит предыдущего слова: проверяем слово целиком.
            if ((p & 63) == 0 && p - 64 >= _base && _bits[(int)(((p - 1) & Mask) >> 6)] == full)
            {
                p -= 64;
                continue;
            }

            if (IsSet(p - 1) != set) break;
            p--;
        }

        return p;
    }

    private bool IsSet(ulong pn) => (_bits[(int)((pn & Mask) >> 6)] & (1UL << (int)(pn & 63))) != 0;

    private bool Set(ulong pn)
    {
        ref ulong word = ref _bits[(int)((pn & Mask) >> 6)];
        ulong bit = 1UL << (int)(pn & 63);
        if ((word & bit) != 0) return false;
        word |= bit;
        return true;
    }
}
