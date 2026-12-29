using System;

namespace TimberbornCityHeatMap
{
    // Plain values for the Tracking button, kept free of Unity so the offline tests can check them.
    public static class TrackingColours
    {
        // The stock green button gets lighter on hover and press (#46624B) but its text keeps #CCCCCC (contrast 4.2),
        // and the game's stylesheet has no hover text colour, so the label turns white then.
        public const string HoverText = "#FFFFFF";
        public const string HoverBackground = "#46624B";

        // WCAG 2 contrast ratio of two "#RRGGBB" colours.
        public static double Contrast(string a, string b)
        {
            double L(string hex)
            {
                double Ch(int i)
                {
                    var v = Convert.ToInt32(hex.Substring(1 + 2 * i, 2), 16) / 255.0;
                    return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                }
                return 0.2126 * Ch(0) + 0.7152 * Ch(1) + 0.0722 * Ch(2);
            }
            double la = L(a), lb = L(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }
    }
}
