using System;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// D2 window height policy (owner decision, variant B). «Закрыть» (UpdateWindow) and the
    /// action row (UpdateSourceWindow) live in a fixed footer outside the ScrollViewer. The
    /// minimum height keeps the footer usable at 200 % DPI and can extend below the work area.
    /// The cap is the designer maximum of 720 DIP.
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
