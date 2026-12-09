using System.Text;
using SoundTouch;

namespace Arcanum.LocalServices;

internal static class LocalVoiceWave
{
    private const int SampleRate = 24000;

    internal static void Write(IReadOnlyList<string> parts, string output, int pitch, CancellationToken token)
    {
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(0);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1); // PCM
        writer.Write((ushort)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * sizeof(short));
        writer.Write((ushort)sizeof(short));
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(0);

        foreach (var path in parts)
        {
            token.ThrowIfCancellationRequested();
            WritePart(path, writer, Math.Clamp(pitch, -10, 10), token);
        }
        var dataLength = checked((int)stream.Length - 44);
        if (dataLength <= 0)
            throw new InvalidDataException("The local voice produced no audio.");
        stream.Position = 4;
        writer.Write(dataLength + 36);
        stream.Position = 40;
        writer.Write(dataLength);
    }

    private static void WritePart(string path, BinaryWriter writer, int pitch, CancellationToken token)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        var remaining = SeekPcm(reader);
        var processor = pitch == 0 ? null : new SoundTouchProcessor
        {
            Channels = 1, SampleRate = SampleRate, PitchSemiTones = pitch
        };
        var bytes = new byte[8192];
        var samples = new float[bytes.Length / sizeof(short)];
        var adjusted = new float[samples.Length];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(bytes.Length, remaining);
            reader.BaseStream.ReadExactly(bytes.AsSpan(0, count));
            remaining -= count;
            if (processor is null)
            {
                writer.Write(bytes.AsSpan(0, count));
                continue;
            }
            var sampleCount = count / sizeof(short);
            for (var index = 0; index < sampleCount; index++)
                samples[index] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(index * 2)) / 32768f;
            processor.PutSamples(samples.AsSpan(0, sampleCount), sampleCount);
            Drain(processor, adjusted, writer);
        }
        if (processor is not null)
        {
            processor.Flush();
            Drain(processor, adjusted, writer);
        }
    }

    private static void Drain(SoundTouchProcessor processor, Span<float> samples, BinaryWriter writer)
    {
        for (int count; (count = processor.ReceiveSamples(samples, samples.Length)) > 0;)
            foreach (var sample in samples[..count])
                writer.Write((short)Math.Clamp(Math.Round(sample * 32768), short.MinValue, short.MaxValue));
    }

    private static int SeekPcm(BinaryReader reader)
    {
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            throw new InvalidDataException("The local voice output is not a WAV file.");
        _ = reader.ReadUInt32();
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8))
            throw new InvalidDataException("The local voice output is not a WAV file.");

        var stream = reader.BaseStream;
        var pcm = false;
        while (stream.Length - stream.Position >= 8)
        {
            var type = reader.ReadBytes(4);
            var length = reader.ReadUInt32();
            var next = stream.Position + length + (length & 1);
            if (next > stream.Length)
                break;
            if (type.AsSpan().SequenceEqual("fmt "u8) && length >= 16)
            {
                var format = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                var rate = reader.ReadInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt16();
                pcm = format == 1 && channels == 1 && rate == SampleRate && reader.ReadUInt16() == 16;
            }
            if (type.AsSpan().SequenceEqual("data"u8) && pcm && length % 2 == 0)
                return checked((int)length);
            stream.Position = next;
        }
        throw new InvalidDataException("The local voice WAV format is unsupported.");
    }
}
