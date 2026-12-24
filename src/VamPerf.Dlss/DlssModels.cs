using System.Text.RegularExpressions;

namespace VamPerf.Dlss
{
    /// <summary>Unity-free: the DLSS model "Auto" picks by GPU generation.</summary>
    public static class DlssModels
    {
        // 4.5 transformer on RTX 40 / 50 (and newer), the previous transformer on RTX 20 / 30 and on GPUs whose generation is unknown
        // (4.5 costs ~0.5 ms more per frame at 1440p on a 5080; older cards pay relatively more)
        public static string Resolve(string model, string gpuName)
        {
            if (model != "Auto") return model;
            var m = Regex.Match(gpuName ?? "", @"RTX\s*(\d)\d{3}\b");
            int series = m.Success ? int.Parse(m.Groups[1].Value) : 0;
            return series >= 4 ? "Transformer45" : "Transformer";
        }

        /// <summary>DLSS starts its history over: RealismStack raised the reset (a load, a camera jump), or the frame before did not go through DLSS.</summary>
        public static bool NeedsReset(int mark, int lastMark, int frame, int lastEvaluated) { return mark != lastMark || frame - lastEvaluated > 1; }
    }
}