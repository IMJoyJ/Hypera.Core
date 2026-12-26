namespace Hypera.Rendering;

/// <summary>
/// Incremental turn-level undo delta for <see cref="ConsoleLineRingBuffer"/>.
/// Tracks net head/tail additions and removed pre-turn lines in O(1) per line mutation,
/// falling back to a full pre-turn snapshot only when the buffer is reset (e.g. ClearAll or save-state restore).
/// </summary>
internal sealed class ConsoleLineUndoDelta
{
    private ConsoleLine[]? _fullSnapshot;
    private int _headAddedCount;
    private int _survivingOriginalCount;
    private int _tailAddedCount;
    private List<ConsoleLine>? _headRemoved;
    private List<ConsoleLine>? _tailRemoved;

    public ConsoleLineUndoDelta(int initialLineCount)
    {
        _survivingOriginalCount = initialLineCount;
    }

    internal bool HasFullSnapshot => _fullSnapshot is not null;

    internal bool IsEmpty =>
        _fullSnapshot is null &&
        _headAddedCount == 0 &&
        _tailAddedCount == 0 &&
        (_headRemoved is null || _headRemoved.Count == 0) &&
        (_tailRemoved is null || _tailRemoved.Count == 0);

    public void RecordAddLast()
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        _tailAddedCount++;
    }

    public void RecordAddFirst()
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        _headAddedCount++;
    }

    public void RecordRemoveLast(ConsoleLine removed)
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        if (_tailAddedCount > 0)
        {
            _tailAddedCount--;
        }
        else if (_survivingOriginalCount > 0)
        {
            _survivingOriginalCount--;
            (_tailRemoved ??= []).Add(removed);
        }
        else if (_headAddedCount > 0)
        {
            _headAddedCount--;
        }
    }

    public void RecordRemoveFirst(ConsoleLine removed)
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        if (_headAddedCount > 0)
        {
            _headAddedCount--;
        }
        else if (_survivingOriginalCount > 0)
        {
            _survivingOriginalCount--;
            (_headRemoved ??= []).Add(removed);
        }
        else if (_tailAddedCount > 0)
        {
            _tailAddedCount--;
        }
    }

    public void RecordFullReset(ConsoleLineRingBuffer currentLines)
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        int headRemCount = _headRemoved?.Count ?? 0;
        int tailRemCount = _tailRemoved?.Count ?? 0;
        int originalCount = headRemCount + _survivingOriginalCount + tailRemCount;
        if (originalCount == 0)
        {
            _fullSnapshot = [];
        }
        else
        {
            var full = new ConsoleLine[originalCount];
            int dst = 0;
            if (_headRemoved is not null)
            {
                for (int i = 0; i < headRemCount; i++)
                {
                    full[dst++] = _headRemoved[i];
                }
            }

            if (_survivingOriginalCount > 0)
            {
                currentLines.CopySliceTo(_headAddedCount, _survivingOriginalCount, full, dst);
                dst += _survivingOriginalCount;
            }

            if (_tailRemoved is not null)
            {
                for (int i = tailRemCount - 1; i >= 0; i--)
                {
                    full[dst++] = _tailRemoved[i];
                }
            }

            _fullSnapshot = full;
        }

        _headAddedCount = 0;
        _survivingOriginalCount = 0;
        _tailAddedCount = 0;
        _headRemoved = null;
        _tailRemoved = null;
    }

    private void RecordFullResetFromArray(ConsoleLine[] currentLines)
    {
        if (_fullSnapshot is not null)
        {
            return;
        }

        int headRemCount = _headRemoved?.Count ?? 0;
        int tailRemCount = _tailRemoved?.Count ?? 0;
        int originalCount = headRemCount + _survivingOriginalCount + tailRemCount;
        if (originalCount == 0)
        {
            _fullSnapshot = [];
        }
        else
        {
            var full = new ConsoleLine[originalCount];
            int dst = 0;
            if (_headRemoved is not null)
            {
                for (int i = 0; i < headRemCount; i++)
                {
                    full[dst++] = _headRemoved[i];
                }
            }

            if (_survivingOriginalCount > 0)
            {
                Array.Copy(currentLines, _headAddedCount, full, dst, _survivingOriginalCount);
                dst += _survivingOriginalCount;
            }

            if (_tailRemoved is not null)
            {
                for (int i = tailRemCount - 1; i >= 0; i--)
                {
                    full[dst++] = _tailRemoved[i];
                }
            }

            _fullSnapshot = full;
        }

        _headAddedCount = 0;
        _survivingOriginalCount = 0;
        _tailAddedCount = 0;
        _headRemoved = null;
        _tailRemoved = null;
    }

    public void ApplyUndo(ConsoleLineRingBuffer target)
    {
        if (_fullSnapshot is not null)
        {
            target.ReplaceAll(_fullSnapshot);
            _fullSnapshot = null;
            return;
        }

        for (int i = 0; i < _headAddedCount; i++)
        {
            target.RemoveFirst();
        }

        for (int i = 0; i < _tailAddedCount; i++)
        {
            target.RemoveLast();
        }

        if (_headRemoved is not null)
        {
            for (int i = _headRemoved.Count - 1; i >= 0; i--)
            {
                target.AddFirst(_headRemoved[i]);
            }

            _headRemoved.Clear();
        }

        if (_tailRemoved is not null)
        {
            for (int i = _tailRemoved.Count - 1; i >= 0; i--)
            {
                target.AddLast(_tailRemoved[i]);
            }

            _tailRemoved.Clear();
        }

        _headAddedCount = 0;
        _tailAddedCount = 0;
    }

    public void MergeInto(ConsoleLineUndoDelta previous)
    {
        if (IsEmpty || previous._fullSnapshot is not null)
        {
            return;
        }

        if (_fullSnapshot is not null)
        {
            previous.RecordFullResetFromArray(_fullSnapshot);
            return;
        }

        if (_headRemoved is not null)
        {
            for (int i = 0; i < _headRemoved.Count; i++)
            {
                previous.RecordRemoveFirst(_headRemoved[i]);
            }
        }

        if (_tailRemoved is not null)
        {
            for (int i = 0; i < _tailRemoved.Count; i++)
            {
                previous.RecordRemoveLast(_tailRemoved[i]);
            }
        }

        for (int i = 0; i < _headAddedCount; i++)
        {
            previous.RecordAddFirst();
        }

        for (int i = 0; i < _tailAddedCount; i++)
        {
            previous.RecordAddLast();
        }
    }
}
