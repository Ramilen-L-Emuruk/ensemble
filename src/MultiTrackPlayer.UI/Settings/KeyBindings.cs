using System.IO;
using System.Text.Json;
using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.UI.Settings;

public class KeyBindings
{
    private static readonly string FilePath =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                               "MultiTrackPlayer", "keybindings.json");

    public Dictionary<string, string> Bindings { get; private set; } = DefaultBindings();

    private static Dictionary<string, string> DefaultBindings() => new()
    {
        ["Ctrl+D0"]      = "ResetVideoZoom",
        ["Ctrl+NumPad0"] = "ResetVideoZoom",
        ["Space"]        = "PlayPause",
        // サブウィンドウ表示中に Space を押すとフォーカス中のボタンが押されてしまい
        // 再生/一時停止に届かないことがあるため、ボタンのアクセスキーと衝突しにくい S にも割り当てる
        ["S"]            = "PlayPause",
        // 停止は再生の隣に置く。単体の S は再生/一時停止に取られているため Ctrl 付きにした
        ["Ctrl+S"]       = "Stop",
        ["OemPeriod"]    = "StepForward",
        ["OemComma"]     = "StepBackward",
        ["Right"]        = "Skip+10",
        ["Left"]         = "Skip-10",
        ["Shift+Right"]  = "Skip+3",
        ["Shift+Left"]   = "Skip-3",
        ["Ctrl+Right"]   = "Skip+60",
        ["Ctrl+Left"]    = "Skip-60",
        ["Home"]         = "JumpToStart",
        ["End"]          = "JumpToEnd",
        ["Up"]           = "VolumeUp",
        ["Down"]         = "VolumeDown",
        ["M"]            = "Mute",
        ["F"]            = "Fullscreen",
        ["F11"]          = "Fullscreen",
        ["Ctrl+O"]       = "Open",
        ["Ctrl+M"]       = "ShowMixer",
        ["Ctrl+L"]       = "ShowPlaylist",
        ["Ctrl+T"]       = "ShowChapter",
        ["Ctrl+D"]       = "ShowDebug",
        ["OemCloseBrackets"] = "SpeedUp",
        ["OemOpenBrackets"]  = "SpeedDown",
        ["PageDown"]     = "NextChapter",
        ["PageUp"]       = "PrevChapter",
        ["N"]            = "NextFile",
        ["P"]            = "PrevFile",
        ["C"]            = "ToggleChapter",
        ["F1"]           = "ShowShortcuts",
    };

    public void Load()
    {
        if (!File.Exists(FilePath)) return;
        try
        {
            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (loaded == null) return;
            // 保存済みの割り当てを優先しつつ、既定にしか無いキーを残す。丸ごと差し替えると
            // 「今後追加する既定キーは keybindings.json を持つ人へ永久に届かない」という欠陥になる
            //（このファイルへ Ctrl+S=Stop を足しても既存利用者には現れない、が実際に起きた）。
            // 副作用として、意図的に消したバインドは既定から復活する
            var merged = DefaultBindings();
            foreach (var pair in loaded) merged[pair.Key] = pair.Value;
            // 補った既定キーを記録する。「消したはずのキーが戻っている」と言われたときに、
            // 設定ファイルの側で消えていたのか、こちらが補ったのかを切り分けられるようにする
            var restored = merged.Keys.Where(k => !loaded.ContainsKey(k)).ToList();
            if (restored.Count > 0)
                DiagnosticLog.Write("keybindings",
                    $"保存済みに無い既定キーを補った: {string.Join(", ", restored)}");
            Bindings = merged;
        }
        catch (Exception ex)
        {
            // 壊れた設定は既定のキー割り当てで起動する（起動不能にしない）。
            // 記録しないと「設定した覚えのないキーに戻った」原因を追えない
            DiagnosticLog.WriteFatal("keybindings", $"キー設定を読み込めなかったため既定値で起動する: {ex}");
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(Bindings, new JsonSerializerOptions { WriteIndented = true }));
    }

    public string? GetCommand(string keyStr) =>
        Bindings.TryGetValue(keyStr, out var cmd) ? cmd : null;
}
