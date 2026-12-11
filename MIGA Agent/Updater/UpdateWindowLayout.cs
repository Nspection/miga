using System;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// D2 window height policy (owner decision, variant B). «Закрыть» (UpdateWindow) and the
    /// action row (UpdateSourceWindow) live in a fixed footer outside the ScrollViewer, so the
    /// only remaining constraint is that the window itself fits the work area. The floor keeps
    /// the window usable at 200 % DPI (360 DIP work area at 1366x768 → 320 DIP window), the cap
    /// is the designer maximum of 720 DIP.
    /// </summary>
    public static class UpdateWindowLayout
    {
        public const double Floor = 320;
        public const double Cap = 720;
        public const double WorkAreaMargin = 40;

        public static double MaxHeight(double workAreaHeight)
        {
            if (double.IsNaN(workAreaHeight) || double.IsInfinity(workAreaHeight)) return Cap;
            return Math.Max(Floor, Math.Min(Cap, workAreaHeight - WorkAreaMargin));
        }
    }
}
