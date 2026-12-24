using System;
using VamPerf.Dlss;

internal static class Program
{
    private static int _fail;
    private static void Eq(string expected, string actual, string what) { if (expected != actual) { _fail++; Console.WriteLine("FAIL " + what + ": expected " + expected + ", got " + actual); } }

    private static int Main()
    {
        Eq("Transformer45", DlssModels.Resolve("Auto", "NVIDIA GeForce RTX 5080"), "RTX 50");
        Eq("Transformer45", DlssModels.Resolve("Auto", "NVIDIA GeForce RTX 4060 Laptop GPU"), "RTX 40 laptop");
        Eq("Transformer", DlssModels.Resolve("Auto", "NVIDIA GeForce RTX 3090"), "RTX 30");
        Eq("Transformer", DlssModels.Resolve("Auto", "NVIDIA GeForce RTX 2060 SUPER"), "RTX 20");
        Eq("Transformer", DlssModels.Resolve("Auto", "NVIDIA RTX A6000"), "unknown generation");
        Eq("Transformer", DlssModels.Resolve("Auto", null), "no name");
        Eq("CNN", DlssModels.Resolve("CNN", "NVIDIA GeForce RTX 5090"), "explicit model kept");
        Eq("False", DlssModels.NeedsReset(7, 7, 101, 100).ToString(), "the frame before was evaluated");
        Eq("False", DlssModels.NeedsReset(7, 7, 100, 100).ToString(), "a second render in the same frame");
        Eq("True", DlssModels.NeedsReset(7, 7, 102, 100).ToString(), "a frame without DLSS in between");
        Eq("True", DlssModels.NeedsReset(8, 7, 101, 100).ToString(), "RealismStack raised the reset");
        Eq("True", DlssModels.NeedsReset(0, int.MinValue, 5, -1).ToString(), "the first frame");
        Console.WriteLine(_fail == 0 ? "all passed" : _fail + " failed");
        return _fail;
    }
}