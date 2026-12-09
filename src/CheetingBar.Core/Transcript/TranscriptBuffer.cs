using CheetingBar.Core.Models;

namespace CheetingBar.Core.Transcript;

public sealed class TranscriptBuffer
{
    private readonly object _sync = new();
    private readonly LinkedList<TranscriptEntry> _entries = new();
    private readonly int _maxEntries;
    private readonly TimeSpan _maxAge;

    private long _nextId;
    private long _lastSentId;

    public TranscriptBuffer(int maxEntries = 300, TimeSpan? maxAge = null)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Максимальна кількість записів має бути більшою за 0.");
        }

        var resolvedMaxAge = maxAge ?? TimeSpan.FromMinutes(15);
        if (resolvedMaxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "Максимальний вік записів має бути більшим за 0.");
        }

        _maxEntries = maxEntries;
        _maxAge = resolvedMaxAge;
    }

    public bool HasAnyEntries
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count > 0;
            }
        }
    }

    public bool HasUnsentEntries
    {
        get
        {
            lock (_sync)
            {
                return _entries.Last is not null && _entries.Last.Value.Id > _lastSentId;
            }
        }
    }

    public TranscriptEntry Add(SpeakerChannel channel, string text, DateTimeOffset? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Текст репліки не може бути порожнім.", nameof(text));
        }

        var normalizedText = text.Trim();
        var timestamp = timestampUtc ?? DateTimeOffset.UtcNow;

        lock (_sync)
        {
            var entry = new TranscriptEntry(++_nextId, timestamp, channel, normalizedText);
            _entries.AddLast(entry);
            PruneLocked(timestamp);
            return entry;
        }
    }

    public IReadOnlyList<TranscriptEntry> GetPendingSinceLastSend()
    {
        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<TranscriptEntry>();
            }

            var result = new List<TranscriptEntry>();
            for (var node = _entries.First; node is not null; node = node.Next)
            {
                if (node.Value.Id > _lastSentId)
                {
                    result.Add(node.Value);
                }
            }

            return result;
        }
    }

    public IReadOnlyList<TranscriptEntry> GetRecent(int count)
    {
        if (count <= 0)
        {
            return Array.Empty<TranscriptEntry>();
        }

        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<TranscriptEntry>();
            }

            var take = Math.Min(count, _entries.Count);
            var result = new TranscriptEntry[take];
            var index = take - 1;

            for (var node = _entries.Last; node is not null && index >= 0; node = node.Previous)
            {
                result[index--] = node.Value;
            }

            return result;
        }
    }

    public IReadOnlyList<TranscriptEntry> GetRecentByChannel(
        SpeakerChannel channel,
        TimeSpan maxAge,
        DateTimeOffset? nowUtc = null)
    {
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow) - maxAge;

        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<TranscriptEntry>();
            }

            var result = new List<TranscriptEntry>();
            for (var node = _entries.Last; node is not null; node = node.Previous)
            {
                if (node.Value.TimestampUtc < cutoff)
                {
                    break;
                }

                if (node.Value.Channel == channel)
                {
                    result.Add(node.Value);
                }
            }

            result.Reverse();
            return result;
        }
    }

    public int RemoveRecentMatching(
        SpeakerChannel channel,
        TimeSpan maxAge,
        Func<TranscriptEntry, bool> predicate,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow) - maxAge;

        lock (_sync)
        {
            var removed = 0;
            var node = _entries.Last;
            while (node is not null)
            {
                var prev = node.Previous;
                if (node.Value.TimestampUtc < cutoff)
                {
                    break;
                }

                if (node.Value.Channel == channel && predicate(node.Value))
                {
                    _entries.Remove(node);
                    removed++;
                }

                node = prev;
            }

            return removed;
        }
    }

    public void MarkSentUpTo(long entryId)
    {
        if (entryId <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (entryId > _lastSentId)
            {
                _lastSentId = entryId;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _nextId = 0;
            _lastSentId = 0;
        }
    }

    private void PruneLocked(DateTimeOffset referenceTimestampUtc)
    {
        var cutoff = referenceTimestampUtc - _maxAge;

        while (_entries.First is not null && _entries.First.Value.TimestampUtc < cutoff)
        {
            _entries.RemoveFirst();
        }

        while (_entries.Count > _maxEntries)
        {
            _entries.RemoveFirst();
        }
    }
}
