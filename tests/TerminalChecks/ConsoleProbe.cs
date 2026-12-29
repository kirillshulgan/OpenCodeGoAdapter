using System;
using System.Runtime.InteropServices;
using System.Text;

// Used only in the private test consoles of Test-Stage5.ps1 and HandoffChecks.
public static class ConsoleProbe
{
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct Input
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(4)] public int Down;
        [FieldOffset(8)] public ushort Count;
        [FieldOffset(10)] public ushort Key;
        [FieldOffset(14)] public ushort Character;
        [FieldOffset(16)] public uint Modifiers;
    }

    [DllImport("kernel32")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32")] static extern uint GetConsoleProcessList(uint[] ids, uint count);
    [DllImport("kernel32")] static extern bool WriteConsoleInputW(IntPtr handle, Input[] input, uint length, out uint written);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool ReadConsoleOutputCharacterW(
        IntPtr handle, StringBuilder text, uint length, int coord, out uint read);
    [DllImport("kernel32")] static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
    private delegate bool Handler(uint signal);
    private static readonly Handler Ignore = signal => signal == 0;
    [DllImport("kernel32")] static extern bool SetConsoleCtrlHandler(Handler callback, bool add);

    public static void CheckOwner(int child)
    {
        var ids = new uint[4];
        if (GetConsoleProcessList(ids, 4) != (child == 0 ? 1 : 2) ||
            Array.IndexOf(ids, (uint)Environment.ProcessId) < 0 ||
            (child != 0 && Array.IndexOf(ids, (uint)child) < 0))
            throw new InvalidOperationException("Expected a private test console.");
    }

    public static void Send(int child, ConsoleKey key, ushort character, bool control)
    {
        CheckOwner(child);
        var down = new Input { Type = 1, Down = 1, Count = 1, Key = (ushort)key,
            Character = character, Modifiers = control ? 8u : 0u };
        var up = down;
        up.Down = 0;
        if (!WriteConsoleInputW(GetStdHandle(-10), new[] { down, up }, 2, out var n) || n != 2)
            throw new InvalidOperationException("Console input failed.");
    }

    public static bool Contains(string value)
    {
        var length = Console.BufferWidth * Console.WindowHeight;
        var text = new StringBuilder(length + 1);
        if (!ReadConsoleOutputCharacterW(GetStdHandle(-11), text, (uint)length, Console.WindowTop << 16, out _))
            throw new InvalidOperationException("Cannot read the console.");
        return text.ToString().Contains(value, StringComparison.Ordinal);
    }

    public static void Interrupt(int child)
    {
        CheckOwner(child);
        if (!SetConsoleCtrlHandler(Ignore, true) || !GenerateConsoleCtrlEvent(0, 0))
            throw new InvalidOperationException("Ctrl+C failed.");
    }
}
