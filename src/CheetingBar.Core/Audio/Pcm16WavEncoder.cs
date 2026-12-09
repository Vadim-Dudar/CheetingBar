using System.Buffers.Binary;
using System.Text;

namespace CheetingBar.Core.Audio;

/// <summary>
/// Encodes 16 kHz mono float32 PCM samples into a compact standard 16-bit PCM WAV byte array.
/// </summary>
public static class Pcm16WavEncoder
{
    public const int DefaultSampleRate = 16_000;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const int HeaderSize = 44;

    public static byte[] Encode(ReadOnlySpan<float> samples, int sampleRate = DefaultSampleRate)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        int dataLength = samples.Length * sizeof(short);
        var wav = new byte[HeaderSize + dataLength];
        Span<byte> span = wav.AsSpan();

        int byteRate = sampleRate * Channels * (BitsPerSample / 8);
        short blockAlign = (short)(Channels * (BitsPerSample / 8));

        // RIFF header
        Encoding.ASCII.GetBytes("RIFF", span[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + dataLength);
        Encoding.ASCII.GetBytes("WAVE", span[8..12]);

        // fmt subchunk
        Encoding.ASCII.GetBytes("fmt ", span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16); // PCM chunk size
        BinaryPrimitives.WriteInt16LittleEndian(span[20..22], 1);  // PCM format = 1
        BinaryPrimitives.WriteInt16LittleEndian(span[22..24], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..36], BitsPerSample);

        // data subchunk
        Encoding.ASCII.GetBytes("data", span[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], dataLength);

        int offset = HeaderSize;
        for (int i = 0; i < samples.Length; i++)
        {
            float sample = samples[i];
            if (!float.IsFinite(sample))
            {
                sample = 0f;
            }
            else
            {
                sample = Math.Clamp(sample, -1.0f, 1.0f);
            }

            short pcm = sample >= 1.0f
                ? short.MaxValue
                : sample <= -1.0f
                    ? short.MinValue
                    : (short)MathF.Round(sample * short.MaxValue);

            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset, 2), pcm);
            offset += 2;
        }

        return wav;
    }
}
