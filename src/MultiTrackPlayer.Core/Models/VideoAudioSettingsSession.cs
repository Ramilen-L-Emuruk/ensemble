namespace MultiTrackPlayer.Core.Models;

/// <summary>識別完了前の操作を優先して保存値と合成する。マスター音量とソロは含めない。</summary>
public sealed class VideoAudioSettingsSession
{
    private static long _lastEdit;
    private readonly Dictionary<int, TrackAudioSettings> _tracks;
    private readonly HashSet<int> _editedVolumes = [];
    private readonly HashSet<int> _editedMutes = [];
    public bool HasChanges { get; private set; }
    public VideoAudioSettingsSession(IEnumerable<int> trackNumbers, IReadOnlyCollection<int>? defaultMuted)
        => _tracks = trackNumbers.ToDictionary(n => n, n => new TrackAudioSettings(AudioVolume.DefaultPercent,
            defaultMuted == null ? n != 1 : defaultMuted.Contains(n)));

    public IReadOnlyDictionary<int, TrackAudioSettings> Snapshot() => new Dictionary<int, TrackAudioSettings>(_tracks);
    public void SetVolume(int number, double percent)
    {
        if (!double.IsFinite(percent) || percent < 0 || percent > AudioVolume.MaximumPercent) throw new ArgumentOutOfRangeException(nameof(percent));
        _tracks[number] = _tracks[number] with { VolumePercent = percent, VolumeVersion = NextVersion() };
        _editedVolumes.Add(number); HasChanges = true;
    }
    public void SetMute(int number, bool muted)
    {
        _tracks[number] = _tracks[number] with { IsMuted = muted, MuteVersion = NextVersion() };
        _editedMutes.Add(number); HasChanges = true;
    }

    public void Restore(IReadOnlyDictionary<int, TrackAudioSettings> saved, bool pending = false)
    {
        foreach (var (number, value) in saved)
        {
            if (!_tracks.TryGetValue(number, out var current)) continue;
            InterlockedMax(Math.Max(value.VolumeVersion, value.MuteVersion));
            bool volume = !_editedVolumes.Contains(number) && (pending
                ? value.VolumeVersion > current.VolumeVersion : value.VolumeVersion >= current.VolumeVersion);
            bool mute = !_editedMutes.Contains(number) && (pending
                ? value.MuteVersion > current.MuteVersion : value.MuteVersion >= current.MuteVersion);
            _tracks[number] = new(volume ? value.VolumePercent : current.VolumePercent,
                mute ? value.IsMuted : current.IsMuted, volume ? value.VolumeVersion : current.VolumeVersion,
                mute ? value.MuteVersion : current.MuteVersion);
            if (pending)
            {
                HasChanges |= value.VolumeVersion > 0 || value.MuteVersion > 0;
            }
        }
    }

    private static long NextVersion()
    {
        while (true)
        {
            long previous = Interlocked.Read(ref _lastEdit), next = Math.Max(DateTime.UtcNow.Ticks, previous + 1);
            if (Interlocked.CompareExchange(ref _lastEdit, next, previous) == previous) return next;
        }
    }
    private static void InterlockedMax(long value)
    {
        long previous;
        do { previous = Interlocked.Read(ref _lastEdit); if (previous >= value) return; }
        while (Interlocked.CompareExchange(ref _lastEdit, value, previous) != previous);
    }
}
