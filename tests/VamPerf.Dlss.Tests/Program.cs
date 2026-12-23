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
        Console.WriteLine(_fail == 0 ? "all passed" : _fail + " failed");
        return _fail;
    }
}