using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace MacExplorer.Services.Search;

public sealed partial class CompactNameIndex
{
    // Sparse, sorted row numbers. The next offset (or blob length) gives each key's end.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct KeySlot(int Row, int Offset);

    internal sealed class KeyTable
    {
        private readonly List<KeySlot> _slots = [];
        private readonly ArrayBufferWriter<byte> _blob = new();
        private Dictionary<int, byte[]>? _changes;
        private long _offset;
        private int _count;
        private int _length;

        // A contiguous range needs only its first row. For interleaved names a 64-row
        // bitmap and its starting slot avoid a binary search for every character key.
        private int _firstRow;
        private int[]? _starts;
        private ulong[]? _present;

        internal long HeapBytes => _slots.Capacity * 8L + _blob.Capacity +
            (_starts?.LongLength ?? 0) * 12 +
            (_changes?.Sum(x => 56L + x.Value.Length) ?? 0);

        internal void Add(int row, string key)
        {
            if (key.Length == 0) return;
            _slots.Add(new(row, _blob.WrittenCount));
            _blob.Advance(Encoding.UTF8.GetBytes(key, _blob.GetSpan(Encoding.UTF8.GetMaxByteCount(key.Length))));
        }

        internal void AddBytes(int row, ReadOnlySpan<byte> utf8Key)
        {
            if (utf8Key.IsEmpty) return;
            _slots.Add(new(row, _blob.WrittenCount));
            var dest = _blob.GetSpan(utf8Key.Length);
            utf8Key.CopyTo(dest);
            _blob.Advance(utf8Key.Length);
        }

        internal void Replace(int row, string key) => (_changes ??= [])[row] = Encoding.UTF8.GetBytes(key);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> Get(MappedBacking? map, int row)
        {
            if (_changes != null && _changes.TryGetValue(row, out var changed)) return changed;
            var slots = map == null ? CollectionsMarshal.AsSpan(_slots) :
                MemoryMarshal.Cast<byte, KeySlot>(map.Slice(_offset, _count * 8));
            int index;
            if (_firstRow != 0)
            {
                index = row - _firstRow;
                if ((uint)index >= (uint)_count) return default;
            }
            else if (_present is { } present)
            {
                var word = row >> 6;
                if ((uint)word >= (uint)present.Length) return default;
                ulong bits = present[word], bit = 1UL << (row & 63);
                if ((bits & bit) == 0) return default;
                index = _starts![word] + BitOperations.PopCount(bits & (bit - 1));
            }
            else
            {
                index = FindSlot(slots, row);
                if (index < 0) return default;
            }
            var start = slots[index].Offset;
            var end = index + 1 < slots.Length ? slots[index + 1].Offset : map == null ? _blob.WrittenCount : _length;
            return map == null ? _blob.WrittenSpan[start..end]
                : map.Slice(_offset + _count * 8L + start, end - start);
        }

        private static int FindSlot(ReadOnlySpan<KeySlot> slots, int row)
        {
            if (slots.IsEmpty) return -1;
            var lo = 0;
            var hi = slots.Length - 1;
            if (slots[hi].Row - slots[0].Row == hi)
            {
                int index = row - slots[0].Row;
                return (uint)index < (uint)slots.Length ? index : -1;
            }
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                if (slots[mid].Row < row) lo = mid + 1;
                else if (slots[mid].Row > row) hi = mid - 1;
                else return mid;
            }
            return -1;
        }

        internal void Write(BinaryWriter writer, Snapshot snapshot, CancellationToken ct)
        {
            if (_changes == null)
            {
                if (snapshot.Mapped is { } map)
                {
                    writer.Write(_count);
                    writer.Write(_length);
                    WriteMappedBytes(writer, map, _offset, _count * 8L + _length, ct);
                }
                else
                {
                    writer.Write(_slots.Count);
                    writer.Write(_blob.WrittenCount);
                    writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_slots)));
                    writer.Write(_blob.WrittenSpan);
                }
                return;
            }

            var start = writer.BaseStream.Position;
            writer.Write(0L);
            int count = 0, length = 0;
            for (int i = 1; i < snapshot.Count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                if ((snapshot.GetFlag(i) & (FlagNonAscii | FlagDeleted)) != FlagNonAscii) continue;
                var key = Get(snapshot.Mapped, i);
                if (key.IsEmpty) continue;
                writer.Write(i);
                writer.Write(length);
                length = checked(length + key.Length);
                count++;
            }
            writer.BaseStream.Position = start;
            writer.Write(count);
            writer.Write(length);
            writer.BaseStream.Position += count * 8L;
            for (int i = 1; i < snapshot.Count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                if ((snapshot.GetFlag(i) & (FlagNonAscii | FlagDeleted)) == FlagNonAscii)
                    writer.Write(Get(snapshot.Mapped, i));
            }
        }

        internal static KeyTable Read(BinaryReader reader, int rows)
        {
            var table = new KeyTable { _count = reader.ReadInt32(), _length = reader.ReadInt32() };
            var stream = reader.BaseStream;
            table._offset = stream.Position;
            if ((uint)table._count > rows || (uint)table._length > MaxBlobBytes ||
                table._count * 8L + table._length > stream.Length - stream.Position)
                throw new InvalidDataException();
            stream.Position += table._count * 8L + table._length;
            return table;
        }

        internal void Validate(MappedBacking map, CancellationToken ct)
        {
            var row = 0;
            var offset = -1;
            int seen = 0;
            var slots = MemoryMarshal.Cast<byte, KeySlot>(map.Slice(_offset, _count * 8));
            foreach (var slot in slots)
            {
                if ((seen++ & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (slot.Row <= row || slot.Row >= map.BaseCount || slot.Offset <= offset ||
                    slot.Offset >= _length || (row == 0 && slot.Offset != 0))
                    throw new InvalidDataException();
                row = slot.Row;
                offset = slot.Offset;
            }
            if (_count == 0)
            {
                if (_length != 0) throw new InvalidDataException();
                return;
            }
            if (slots[^1].Row - slots[0].Row == _count - 1)
            {
                _firstRow = slots[0].Row;
                return;
            }
            int words = (slots[^1].Row >> 6) + 1;
            if (words > _count) return; // Rare keys stay sparse, even in a very large index.
            _starts = new int[words];
            _present = new ulong[words];
            for (int i = 0; i < slots.Length; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                int key = slots[i].Row, word = key >> 6;
                if (_present[word] == 0) _starts[word] = i;
                _present[word] |= 1UL << (key & 63);
            }
        }
    }
}
