namespace MultiTrackPlayer.Core.Models;

/// <summary>マスター・トラック音量の表示範囲と、ミキサーへ渡す増幅率の共通定義。</summary>
public static class AudioVolume
{
    public const double UnityPercent = 100.0;
    public const double DefaultPercent = UnityPercent;
    public const double MaximumPercent = 1000.0;
    public const float MaximumGain = (float)(MaximumPercent / UnityPercent);

    public static float ClampGain(float gain) =>
        float.IsFinite(gain) ? Math.Clamp(gain, 0f, MaximumGain) : 0f;

    /// <summary>0〜100%を左半分、100〜1000%を右半分に割り当てた位置（0〜100）。</summary>
    public static double ToSliderPosition(double percent)
    {
        percent = double.IsFinite(percent) ? Math.Clamp(percent, 0, MaximumPercent) : 0;
        return percent <= UnityPercent
            ? percent / UnityPercent * 50
            : 50 + (percent - UnityPercent) / (MaximumPercent - UnityPercent) * 50;
    }

    public static double FromSliderPosition(double position)
    {
        position = double.IsFinite(position) ? Math.Clamp(position, 0, 100) : 0;
        return position <= 50
            ? position / 50 * UnityPercent
            : UnityPercent + (position - 50) / 50 * (MaximumPercent - UnityPercent);
    }
}
