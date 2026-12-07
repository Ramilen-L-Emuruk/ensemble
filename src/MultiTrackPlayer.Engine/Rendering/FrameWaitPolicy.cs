namespace MultiTrackPlayer.Engine.Rendering;

/// <summary>可視の窓で待機信号が戻らない場合は専用表示を再生成する。最小化は故障と区別する。</summary>
internal sealed class FrameWaitPolicy
{
    // 信号が止まった際の再生成間隔。PresentのHRESULT失敗猶予とは別の判定。
    internal const long RecoveryDelayMs = 2000;
    private long? _timeoutSince;

    public FrameWaitOutcome Observe(bool signaled, bool visible, long now)
    {
        if (signaled || !visible) _timeoutSince = null;
        if (signaled) return FrameWaitOutcome.Ready;
        if (!visible) return FrameWaitOutcome.TimedOut;
        _timeoutSince ??= now;
        if (now - _timeoutSince.Value < RecoveryDelayMs) return FrameWaitOutcome.TimedOut;
        _timeoutSince = now;
        return FrameWaitOutcome.Recreate;
    }
}
