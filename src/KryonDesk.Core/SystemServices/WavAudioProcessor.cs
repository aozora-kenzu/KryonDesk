using System.Buffers.Binary;

namespace KryonDesk.Core.SystemServices;

// Validasi header WAV RIFF dan penyesuaian volume sampel PCM 8/16-bit langsung di memori
public static class WavAudioProcessor
{
    public const int MaxCustomWavBytes = 5 * 1024 * 1024; // 5 MB

    public static bool IsValidWavHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 44)
        {
            return false;
        }

        return data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
               && data[8] == (byte)'W' && data[9] == (byte)'A' && data[10] == (byte)'V' && data[11] == (byte)'E';
    }

    public static byte[]? ApplyVolumeToPcmWav(byte[] wavBytes, int volumePercent)
    {
        if (wavBytes is null || !IsValidWavHeader(wavBytes))
        {
            return null;
        }

        var clamped = Math.Clamp(volumePercent, 0, 100);
        if (clamped <= 0)
        {
            return null;
        }

        // Parse chunk RIFF secara iteratif agar file dengan chunk metadata (LIST/JUNK/bext) tetap akurat
        var pos = 12;
        ushort audioFormat = 0;
        ushort bitsPerSample = 0;
        var hasFmt = false;
        var dataOffset = -1;
        var dataLength = 0;

        while (pos + 8 <= wavBytes.Length)
        {
            var chunkId = wavBytes.AsSpan(pos, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
            var chunkDataStart = pos + 8;

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16 && chunkDataStart + 16 <= wavBytes.Length)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(chunkDataStart, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(chunkDataStart + 14, 2));
                hasFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = chunkDataStart;
                var available = wavBytes.Length - chunkDataStart;
                dataLength = (int)Math.Min((long)chunkSize, available);
                break;
            }

            // Chunk RIFF selalu disejajarkan ke batas genap (padding 1 byte bila ukuran ganjil)
            var paddedSize = (long)chunkSize + ((chunkSize & 1) == 1 ? 1L : 0L);
            if (chunkDataStart + paddedSize > wavBytes.Length)
            {
                break;
            }
            pos = (int)(chunkDataStart + paddedSize);
        }

        var copy = new byte[wavBytes.Length];
        Buffer.BlockCopy(wavBytes, 0, copy, 0, wavBytes.Length);

        if (!hasFmt || dataOffset < 0 || dataLength <= 0 || audioFormat != 1)
        {
            // Format non-PCM: putar salinan asli tanpa modifikasi bit
            return copy;
        }

        if (clamped == 100)
        {
            return copy;
        }

        // Kurva logaritmik sederhana agar slider volume terdengar natural di telinga manusia
        var gain = Math.Pow(clamped / 100.0, 1.8);

        if (bitsPerSample == 16)
        {
            var sampleCount = dataLength / 2;
            for (var i = 0; i < sampleCount; i++)
            {
                var offset = dataOffset + (i * 2);
                var sample = BinaryPrimitives.ReadInt16LittleEndian(copy.AsSpan(offset, 2));
                var scaled = (int)Math.Round(sample * gain);
                if (scaled > short.MaxValue) scaled = short.MaxValue;
                else if (scaled < short.MinValue) scaled = short.MinValue;
                BinaryPrimitives.WriteInt16LittleEndian(copy.AsSpan(offset, 2), (short)scaled);
            }
        }
        else if (bitsPerSample == 8)
        {
            for (var i = 0; i < dataLength; i++)
            {
                var offset = dataOffset + i;
                var centered = copy[offset] - 128;
                var scaled = (int)Math.Round(centered * gain) + 128;
                if (scaled > 255) scaled = 255;
                else if (scaled < 0) scaled = 0;
                copy[offset] = (byte)scaled;
            }
        }

        return copy;
    }
}
