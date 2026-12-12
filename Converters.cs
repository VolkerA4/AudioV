using System;
using Windows.UI.Xaml.Data;

namespace XboxGameBarProject
{
    // Returns half of a number. The scroll bar thumb uses it so its corner radius is always half its
    // width, which keeps the top and bottom fully rounded while the width animates between 3px and 9px.
    public sealed class HalfConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is double d && !double.IsNaN(d) ? d / 2 : 0.0;

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotImplementedException();
    }


}

namespace XboxGameBarProject
{
    // Width of the slider fill that sits under the thumb. The slider's own fill stops at the thumb's left
    // edge, which leaves the last stretch of the track grey at 100. Adding (value/100 * thumb width)
    // makes the fill end at value/100 of the full track length. Assumes the sliders' 0-100 range.
    // The extra 2px overlaps the main fill so the rounded ends don't leave a notch; 0 at 0 keeps it hidden.
    public sealed class SliderFillCapWidthConverter : IValueConverter
    {
        private const double ThumbWidth = 20;
        private const double Overlap = 2;

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            double v = value is double d && !double.IsNaN(d) ? d : 0;
            return v <= 0 ? 0.0 : Math.Min(100, v) / 100.0 * ThumbWidth + Overlap;
        }

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotImplementedException();
    }
}

namespace XboxGameBarProject
{
    internal static class SliderMath
    {
        private const double ThumbWidth = 20; // matches the thumb in the slider style

        // Volume (0..1) for a click at x (relative to the slider). The thumb's centre travels from
        // half a thumb-width in from each end, which is how the slider itself maps position to value.
        public static float VolumeAt(Windows.UI.Xaml.Controls.Slider slider, double x)
        {
            double travel = Math.Max(1, slider.ActualWidth - ThumbWidth);
            double fraction = Math.Max(0, Math.Min(1, (x - ThumbWidth / 2) / travel));
            return (float)Math.Round(fraction * 100) / 100f;
        }
    }
}
