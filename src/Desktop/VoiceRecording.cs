using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Arcanum.Desktop;

internal sealed class VoiceRecording : IDisposable
{
    private const int SampleRate = 16000;
    private const int BufferBytes = 3200;
    private const uint Done = 1;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
    private readonly List<IntPtr> buffers = [];
    private readonly MemoryStream samples = new();
    private readonly byte[] block = new byte[BufferBytes];
    private IntPtr device;
    private int nextBuffer;
    private int lastSpeechByte;
    private int voicedBlocks;

    private VoiceRecording(uint microphone)
    {
        var format = new WaveFormat { Tag = 1, Channels = 1, SamplesPerSecond = SampleRate,
            BytesPerSecond = SampleRate * 2, BlockAlign = 2, BitsPerSample = 16 };
        Check(waveInOpen(out device, microphone, ref format, IntPtr.Zero, IntPtr.Zero, 0));
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var header = Marshal.AllocHGlobal(checked((int)HeaderSize + BufferBytes));
                Marshal.StructureToPtr(new WaveHeader { Data = header + (int)HeaderSize, Length = BufferBytes }, header, false);
                if (waveInPrepareHeader(device, header, HeaderSize) != 0)
                {
                    Marshal.FreeHGlobal(header);
                    throw new IOException("Windows could not prepare the microphone.");
                }
                buffers.Add(header);
                Check(waveInAddBuffer(device, header, HeaderSize));
            }
            Check(waveInStart(device));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static VoiceRecording Start(uint microphone) => new(microphone);

    internal sealed record Microphone(uint Id, string Label);

    internal static IReadOnlyList<Microphone> GetMicrophones()
    {
        var count = waveInGetNumDevs();
        var devices = new List<Microphone>();
        if (count > 0)
            devices.Add(new Microphone(uint.MaxValue, "Windows default microphone"));

        for (uint i = 0; i < count; i++)
        {
            if (waveInGetDevCaps(i, out var caps, (uint)Marshal.SizeOf<WaveInCaps>()) == 0)
                devices.Add(new Microphone(i, caps.Name));
        }
        return devices;
    }

    internal TimeSpan Duration => TimeSpan.FromSeconds(samples.Length / (SampleRate * 2d));
    internal bool TurnEnded => voicedBlocks >= 3 && samples.Length - lastSpeechByte >= SampleRate * 2 * 1.2;
    internal bool IsAtLimit => Duration >= TimeSpan.FromMinutes(2);

    internal void ReadAvailable() => Collect(requeue: true);

    internal MemoryStream Finish()
    {
        Check(waveInReset(device));
        Collect(requeue: false);
        var wave = new MemoryStream(44 + checked((int)samples.Length));
        using (var writer = new BinaryWriter(wave, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + (int)samples.Length);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(SampleRate);
            writer.Write(SampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write((int)samples.Length);
            samples.Position = 0;
            samples.CopyTo(wave);
        }

        wave.Position = 0;
        return wave;
    }

    private void Collect(bool requeue)
    {
        for (var i = 0; i < buffers.Count; i++)
        {
            var address = buffers[nextBuffer];
            var header = Marshal.PtrToStructure<WaveHeader>(address);
            if ((header.Flags & Done) == 0)
                break;

            var length = (int)header.Recorded;
            if (length > 0)
            {
                Marshal.Copy(header.Data, block, 0, length);
                samples.Write(block, 0, length);
                double sumOfSquares = 0;
                for (var sampleIndex = 0; sampleIndex + 1 < length; sampleIndex += 2)
                {
                    var value = (short)(block[sampleIndex] | block[sampleIndex + 1] << 8);
                    sumOfSquares += value * (double)value;
                }

                if (sumOfSquares >= 420d * 420 * (length / 2))
                {
                    voicedBlocks++;
                    lastSpeechByte = (int)samples.Length;
                }
            }

            if (requeue)
                Check(waveInAddBuffer(device, address, HeaderSize));
            nextBuffer = (nextBuffer + 1) % buffers.Count;
        }
    }

    public void Dispose()
    {
        if (device != IntPtr.Zero)
        {
            waveInReset(device);
            foreach (var header in buffers)
            {
                if (waveInUnprepareHeader(device, header, HeaderSize) == 0)
                    Marshal.FreeHGlobal(header);
            }
            buffers.Clear();
            waveInClose(device);
            device = IntPtr.Zero;
        }
        samples.Dispose();
    }

    private static void Check(uint error)
    {
        if (error != 0)
            throw new IOException("Windows could not use the selected microphone. Check the device and allow desktop apps to access it in Windows Settings.");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal uint SamplesPerSecond, BytesPerSecond;
        internal ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        internal IntPtr Data;
        internal uint Length, Recorded;
        internal UIntPtr User;
        internal uint Flags, Loops;
        internal IntPtr Next;
        internal UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCaps
    {
        internal ushort Manufacturer, Product;
        internal uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        internal uint Formats;
        internal ushort Channels, Reserved;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", ExactSpelling = true)]
    private static extern uint waveInGetDevCaps(nuint deviceId, out WaveInCaps caps, uint capsSize);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInOpen(out IntPtr device, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, uint headerSize);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, uint headerSize);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInStart(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInReset(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, uint headerSize);
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveInClose(IntPtr device);
}
