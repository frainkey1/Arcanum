using System.Runtime.InteropServices;

namespace Arcanum.Desktop;

internal static class WindowsEmojiPanel
{
    private const ushort WindowsKey = 0x5B;
    private const ushort PeriodKey = 0xBE;
    private const uint KeyboardInput = 1;
    private const uint KeyUp = 2;

    public static bool TryOpen()
    {
        Input[] inputs =
        [
            new(WindowsKey, 0),
            new(PeriodKey, 0),
            new(PeriodKey, KeyUp),
            new(WindowsKey, KeyUp)
        ];
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    // Win64 INPUT uses an 8-byte-aligned union sized for its largest member, MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input(ushort virtualKey, uint flags)
    {
        [FieldOffset(0)] public uint Type = KeyboardInput;
        [FieldOffset(8)] public ushort VirtualKey = virtualKey;
        [FieldOffset(12)] public uint Flags = flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);
}
