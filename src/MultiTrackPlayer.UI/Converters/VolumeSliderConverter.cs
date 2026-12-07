using System.Globalization;
using System.Windows.Data;
using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.UI.Converters;

/// <summary>音量の実値を保持したまま、スライダーの操作範囲だけを変換する。</summary>
public sealed class VolumeSliderConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double percent ? AudioVolume.ToSliderPosition(percent) : Binding.DoNothing;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double position ? AudioVolume.FromSliderPosition(position) : Binding.DoNothing;
}
