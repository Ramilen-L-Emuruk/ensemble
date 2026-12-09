using System.Windows;
using MultiTrackPlayer.UI.Settings;

namespace MultiTrackPlayer.UI.Windows;

public partial class ShortcutsWindow : Window
{
    private static readonly Dictionary<string, string> CommandDisplayNames = new()
    {
        ["PlayPause"]     = "再生 / 一時停止",
        ["Stop"]          = "停止",
        ["StepForward"]   = "コマ送り",
        ["StepBackward"]  = "コマ戻し",
        ["Skip+10"]       = "10秒 早送り",
        ["Skip-10"]       = "10秒 巻き戻し",
        ["Skip+3"]        = "3秒 早送り",
        ["Skip-3"]        = "3秒 巻き戻し",
        ["Skip+60"]       = "60秒 早送り",
        ["Skip-60"]       = "60秒 巻き戻し",
        ["JumpToStart"]   = "先頭へ移動",
        ["JumpToEnd"]     = "末尾へ移動",
        ["VolumeUp"]      = "音量を上げる",
        ["VolumeDown"]    = "音量を下げる",
        ["Mute"]          = "ミュート切替",
        ["Fullscreen"]    = "フルスクリーン切替",
        ["ResetVideoZoom"] = "映像の拡大と位置をリセット",
        ["Open"]          = "ファイルを開く",
        ["SpeedUp"]       = "再生速度を上げる",
        ["SpeedDown"]     = "再生速度を下げる",
        ["NextChapter"]   = "次のチャプターへ",
        ["PrevChapter"]   = "前のチャプターへ",
        ["NextFile"]      = "次のファイルを再生",
        ["PrevFile"]      = "前のファイルを再生",
        ["ToggleChapter"] = "現在位置にチャプター追加/削除",
        ["ShowShortcuts"] = "ショートカット一覧を表示",
        ["ShowMixer"]     = "ミキサーを表示",
        ["ShowPlaylist"]  = "プレイリストを表示",
        ["ShowChapter"]   = "チャプター一覧を表示",
        ["ShowDebug"]     = "デバッグ情報を表示",
    };

    private static readonly Dictionary<string, string> KeyDisplayNames = new()
    {
        ["D0"]               = "0",
        ["NumPad0"]          = "テンキー0",
        ["OemPeriod"]        = ".",
        ["OemComma"]         = ",",
        ["OemOpenBrackets"]  = "[",
        ["OemCloseBrackets"] = "]",
        ["Left"]             = "←",
        ["Right"]            = "→",
        ["Up"]               = "↑",
        ["Down"]             = "↓",
    };

    private static readonly ShortcutItem[] TrackShortcuts =
    {
        new("1〜9+M", "該当トラックのミュート切替"),
        new("1〜9+S", "該当トラックのソロ切替"),
        new("1〜9+↑", "該当トラックの音量を上げる"),
        new("1〜9+↓", "該当トラックの音量を下げる"),
    };

    public ShortcutsWindow(KeyBindings kb)
    {
        InitializeComponent();
        ShortcutList.ItemsSource = kb.Bindings
            .Select(b => new ShortcutItem(FormatKey(b.Key), FormatCommand(b.Value)))
            .Concat(TrackShortcuts)
            .ToList();
        SubWindowKeyHandling.AttachEscapeAndShortcutForwarding(this);
    }

    private static string FormatKey(string keyStr)
    {
        var parts = keyStr.Split('+');
        parts[^1] = KeyDisplayNames.GetValueOrDefault(parts[^1], parts[^1]);
        return string.Join("+", parts);
    }

    private static string FormatCommand(string command) =>
        CommandDisplayNames.GetValueOrDefault(command, command);

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private record ShortcutItem(string Key, string Action);
}
