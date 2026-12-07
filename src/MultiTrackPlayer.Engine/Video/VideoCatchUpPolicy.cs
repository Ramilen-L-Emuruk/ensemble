namespace MultiTrackPlayer.Engine.Video;

/// <summary>音声から遅れたフレームは変換・リング待ちを省き、次のデコードへ進む。低fps/VFRの最後の絵は残す。</summary>
internal static class VideoCatchUpPolicy
{
    // 少なくとも2フレーム、かつ100msまでの揺れは通常のリング選択に任せる。
    public static bool ShouldDrop(double pts, double clock, double frameDuration, double? nextPts)
    {
        if (!double.IsFinite(pts) || !double.IsFinite(clock) || !double.IsFinite(frameDuration)
            || frameDuration <= 0 || nextPts is not double next || !double.IsFinite(next) || next <= pts)
            return false;
        return clock - pts > Math.Max(0.1, frameDuration * 2) && next <= clock;
    }
}
