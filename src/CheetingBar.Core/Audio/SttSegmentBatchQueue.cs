using CheetingBar.Core.Models;

namespace CheetingBar.Core.Audio;

/// <summary>
/// Coalesces consecutive speech segments from the same speaker channel into fewer, longer
/// WAV clips (up to ~28 s, fitting inside Whisper's 30 s window) while strictly preserving
/// channel boundaries between [Викладач] and [Я].
/// </summary>
public sealed class SttSegmentBatchQueue
{
    public const int DefaultSilenceGapSamples = 2_400; // 150 ms at 16 kHz
    public const int DefaultMaxBatchedSamples = 448_000; // 28 s at 16 kHz

    private readonly int _silenceGapSamples;
    private readonly int _maxBatchedSamples;
    private readonly LinkedList<PendingBatch> _batches = new();

    public SttSegmentBatchQueue(
        int silenceGapSamples = DefaultSilenceGapSamples,
        int maxBatchedSamples = DefaultMaxBatchedSamples)
    {
        if (silenceGapSamples < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(silenceGapSamples));
        }

        if (maxBatchedSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchedSamples));
        }

        _silenceGapSamples = silenceGapSamples;
        _maxBatchedSamples = maxBatchedSamples;
    }

    public bool HasPending => _batches.Count > 0;

    public int PendingBatchCount => _batches.Count;

    public int Enqueue(SpeakerChannel channel, float[] audio) =>
        Enqueue(channel, audio, Environment.TickCount64);

    public int Enqueue(SpeakerChannel channel, float[] audio, long enqueuedAtTicks)
    {
        ArgumentNullException.ThrowIfNull(audio);
        if (audio.Length == 0)
        {
            return 0;
        }

        if (_batches.Last is not null)
        {
            var tail = _batches.Last.Value;
            if (tail.Channel == channel &&
                tail.TotalSamples + _silenceGapSamples + audio.Length <= _maxBatchedSamples)
            {
                tail.Chunks.Add(audio);
                tail.TotalSamples += _silenceGapSamples + audio.Length;
                return _batches.Count;
            }
        }

        var batch = new PendingBatch(channel, audio, enqueuedAtTicks);
        _batches.AddLast(batch);
        return _batches.Count;
    }

    public bool TryPeekHead(out SpeakerChannel channel, out int totalSamples, out long firstEnqueuedTicks)
    {
        if (_batches.First is null)
        {
            channel = default;
            totalSamples = 0;
            firstEnqueuedTicks = 0;
            return false;
        }

        var first = _batches.First.Value;
        channel = first.Channel;
        totalSamples = first.TotalSamples;
        firstEnqueuedTicks = first.EnqueuedAtTicks;
        return true;
    }

    public bool TryDequeue(out SttSegmentBatch batch)
    {
        if (_batches.First is null)
        {
            batch = default;
            return false;
        }

        var first = _batches.First.Value;
        _batches.RemoveFirst();

        float[] merged = MergeChunks(first.Chunks, first.TotalSamples, _silenceGapSamples);
        batch = new SttSegmentBatch(first.Channel, merged, first.Chunks.Count);
        return true;
    }

    public int Clear()
    {
        int droppedSegments = 0;
        foreach (var batch in _batches)
        {
            droppedSegments += batch.Chunks.Count;
        }

        _batches.Clear();
        return droppedSegments;
    }

    private static float[] MergeChunks(List<float[]> chunks, int totalSamples, int silenceGapSamples)
    {
        if (chunks.Count == 1)
        {
            return chunks[0];
        }

        var combined = new float[totalSamples];
        int offset = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i > 0 && silenceGapSamples > 0)
            {
                // Array is zero-initialized, so advancing offset inserts clean silence.
                offset += silenceGapSamples;
            }

            float[] chunk = chunks[i];
            Array.Copy(chunk, 0, combined, offset, chunk.Length);
            offset += chunk.Length;
        }

        return combined;
    }

    private sealed class PendingBatch
    {
        public PendingBatch(SpeakerChannel channel, float[] firstChunk, long enqueuedAtTicks)
        {
            Channel = channel;
            Chunks = new List<float[]>(2) { firstChunk };
            TotalSamples = firstChunk.Length;
            EnqueuedAtTicks = enqueuedAtTicks;
        }

        public SpeakerChannel Channel { get; }
        public List<float[]> Chunks { get; }
        public int TotalSamples { get; set; }
        public long EnqueuedAtTicks { get; }
    }
}

public readonly record struct SttSegmentBatch(
    SpeakerChannel Channel,
    float[] Audio,
    int SourceSegmentCount);
