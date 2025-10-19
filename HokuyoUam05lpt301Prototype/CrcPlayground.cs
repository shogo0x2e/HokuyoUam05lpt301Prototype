using System;
using HokuyoUam05lpt301Prototype;

namespace HokuyoUam05lpt301Prototype;

public static class CrcPlayground
{
    public static void Run()
    {
        Check("000EVR00", 0x3492);
    }

    private static void Check(string ascii, ushort expected)
    {
        ushort actual = UamCodec.CrcKermit(System.Text.Encoding.ASCII.GetBytes(ascii));
        Console.WriteLine($"Test {ascii} -> actual 0x{actual:X4}, expected 0x{expected:X4}");
    }
}
