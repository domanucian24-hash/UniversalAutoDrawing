using System;
using UAD.JIS.Standards;

namespace UAD.JIS.Templates
{
    /// <summary>Sheet coordinates (metres) for the JIS drawing frame and title block.</summary>
    public static class JISDrawingTemplate
    {
        public static JISSheetLayout Create(double widthMeters, double heightMeters)
        {
            bool a3Landscape = widthMeters >= 0.400 && heightMeters >= 0.280 && widthMeters > heightMeters;
            // A3 references in the user's 2D drawing library put the Canon
            // information block in the lower-right 256 x 60 mm zone.
            double titleBlockWidth = a3Landscape ? 0.256 : 0.115;
            double titleBlockHeight = a3Landscape ? 0.060 : 0.038;
            // The supplied Canon A3 sheet uses a uniform 10 mm frame margin.
            // Smaller sheets keep the JIS binding margin.
            double left = a3Landscape ? JISStandard.OtherMarginMeters : JISStandard.BindingMarginMeters;
            double right = widthMeters - JISStandard.OtherMarginMeters;
            double bottom = JISStandard.OtherMarginMeters;
            double top = heightMeters - JISStandard.OtherMarginMeters;
            double availableWidth = widthMeters - left - JISStandard.OtherMarginMeters;
            double availableHeight = heightMeters - bottom - JISStandard.OtherMarginMeters;
            double blockWidth = Math.Min(availableWidth, titleBlockWidth);
            double blockHeight = Math.Min(availableHeight, titleBlockHeight);
            return new JISSheetLayout(left, bottom, right, top,
                right - blockWidth, bottom, right, bottom + blockHeight);
        }
    }

    public sealed class JISSheetLayout
    {
        public double FrameLeft { get; private set; }
        public double FrameBottom { get; private set; }
        public double FrameRight { get; private set; }
        public double FrameTop { get; private set; }
        public double TitleLeft { get; private set; }
        public double TitleBottom { get; private set; }
        public double TitleRight { get; private set; }
        public double TitleTop { get; private set; }

        internal JISSheetLayout(double frameLeft, double frameBottom, double frameRight,
            double frameTop, double titleLeft, double titleBottom, double titleRight, double titleTop)
        {
            FrameLeft = frameLeft;
            FrameBottom = frameBottom;
            FrameRight = frameRight;
            FrameTop = frameTop;
            TitleLeft = titleLeft;
            TitleBottom = titleBottom;
            TitleRight = titleRight;
            TitleTop = titleTop;
        }
    }
}
