using System.Collections;
using System.Numerics;

namespace Hypera.Rendering;

/// <summary>
/// Circular ring buffer of committed <see cref="ConsoleLine"/> entries providing O(1) tail append/removal,
/// O(1) head insertion/removal, O(1) indexed access, and immediate reference clearing for evicted slots.
/// </summary>
internal sealed class ConsoleLineRingBuffer : IReadOnlyList<ConsoleLine>
{
    private ConsoleLine?[] _items = [];
    private int _head;
    private int _count;

    public int Count => _count;

    public ConsoleLine this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[(_head + index) & (_items.Length - 1)]!;
        }
    }

    public void AddLast(ConsoleLine item)
    {
        EnsureCapacity(_count + 1);
        _items[(_head + _count) & (_items.Length - 1)] = item;
        _count++;
    }

    public void AddFirst(ConsoleLine item)
    {
        EnsureCapacity(_count + 1);
        _head = (_head - 1) & (_items.Length - 1);
        _items[_head] = item;
        _count++;
    }

    public ConsoleLine RemoveLast()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("Ring buffer is empty.");
        }

        int tailIndex = (_head + _count - 1) & (_items.Length - 1);
        ConsoleLine removed = _items[tailIndex]!;
        _items[tailIndex] = null;
        _count--;
        if (_count == 0)
        {
            _head = 0;
        }

        return removed;
    }

    public ConsoleLine RemoveFirst()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("Ring buffer is empty.");
        }

        ConsoleLine removed = _items[_head]!;
        _items[_head] = null;
        _head = (_head + 1) & (_items.Length - 1);
        _count--;
        if (_count == 0)
        {
            _head = 0;
        }

        return removed;
    }

    public void Clear()
    {
        if (_count > 0)
        {
            int firstSegment = Math.Min(_count, _items.Length - _head);
            Array.Clear(_items, _head, firstSegment);
            int remaining = _count - firstSegment;
            if (remaining > 0)
            {
                Array.Clear(_items, 0, remaining);
            }

            _head = 0;
            _count = 0;
        }
    }

    public void ReplaceAll(ReadOnlySpan<ConsoleLine> lines)
    {
        Clear();
        if (lines.IsEmpty)
        {
            return;
        }

        EnsureCapacity(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            _items[i] = lines[i];
        }

        _head = 0;
        _count = lines.Length;
    }

    public ConsoleLine[] ToArray()
    {
        if (_count == 0)
        {
            return [];
        }

        var result = new ConsoleLine[_count];
        CopySliceTo(0, _count, result, 0);
        return result;
    }

    public void CopySliceTo(int startIndex, int count, ConsoleLine[] destination, int destinationIndex)
    {
        if (count == 0)
        {
            return;
        }

        if ((uint)startIndex > (uint)_count || count < 0 || startIndex + count > _count)
        {
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        }

        int physStart = (_head + startIndex) & (_items.Length - 1);
        int firstSegment = Math.Min(count, _items.Length - physStart);
        Array.Copy(_items, physStart, destination, destinationIndex, firstSegment);
        int remaining = count - firstSegment;
        if (remaining > 0)
        {
            Array.Copy(_items, 0, destination, destinationIndex + firstSegment, remaining);
        }
    }

    private void EnsureCapacity(int minCapacity)
    {
        if (minCapacity <= _items.Length)
        {
            return;
        }

        int newCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(4, minCapacity));
        var newItems = new ConsoleLine?[newCapacity];
        if (_count > 0)
        {
            int firstSegment = Math.Min(_count, _items.Length - _head);
            Array.Copy(_items, _head, newItems, 0, firstSegment);
            int remaining = _count - firstSegment;
            if (remaining > 0)
            {
                Array.Copy(_items, 0, newItems, firstSegment, remaining);
            }
        }

        _items = newItems;
        _head = 0;
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<ConsoleLine> IEnumerable<ConsoleLine>.GetEnumerator() => new Enumerator(this);

    IEnumerator IEnumerable.GetEnumerator() => new Enumerator(this);

    public struct Enumerator : IEnumerator<ConsoleLine>
    {
        private readonly ConsoleLineRingBuffer _buffer;
        private int _index;

        internal Enumerator(ConsoleLineRingBuffer buffer)
        {
            _buffer = buffer;
            _index = -1;
        }

        public ConsoleLine Current => _buffer[_index];

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            int next = _index + 1;
            if (next < _buffer._count)
            {
                _index = next;
                return true;
            }

            return false;
        }

        public void Reset() => _index = -1;

        public void Dispose()
        {
        }
    }
}
