using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.UI.ViewModels;

namespace MultiTrackPlayer.UI.Windows;

public partial class ChapterWindow : Window
{
    private readonly MainViewModel _vm;

    public ChapterWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        _vm = vm;
        SubWindowKeyHandling.AttachEscapeAndShortcutForwarding(this);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Engine.CurrentMedia == null) return;
        var media = _vm.Engine.CurrentMedia;
        try
        {
            var dialog = new ChapterImportWindow(new ChapterContentStore().GetImportCandidates()) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.SelectedPath == null) return;
            // モーダル表示中でも連続再生によって動画が変わりうる。
            if (!ReferenceEquals(media, _vm.Engine.CurrentMedia))
            {
                MessageBox.Show(this, "動画が切り替わったため、取り込みを中止した。", "チャプター");
                return;
            }
            _vm.Engine.ImportUserChapters(dialog.SelectedPath);
            _vm.RefreshChapters();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "チャプターを取り込めなかった", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ChapterList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ChapterList.SelectedItem is ChapterViewModel cvm)
            _vm.JumpToChapter(cvm.Index);
    }

    private void ChapterList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ChapterList.SelectedItem is not ChapterViewModel cvm) return;
        if (cvm.IsEditing) return; // 編集中は TitleEditBox_KeyDown 側の確定/キャンセル処理に譲る

        switch (e.Key)
        {
            case Key.Delete:
                if (cvm.IsUserDefined)
                {
                    if (!_vm.RemoveUserChapter(cvm.Chapter)) return;
                    _vm.RefreshChapters();
                }
                e.Handled = true;
                break;
            case Key.Enter:
                _vm.JumpToChapter(cvm.Index);
                e.Handled = true;
                break;
            case Key.F2:
                if (cvm.IsUserDefined) cvm.IsEditing = true;
                e.Handled = true;
                break;
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e) => _vm.ToggleChapterAtCurrentPosition();

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ChapterViewModel cvm && cvm.IsUserDefined)
        {
            if (!_vm.RemoveUserChapter(cvm.Chapter)) return;
            _vm.RefreshChapters();
        }
    }

    // ── タイトルのインライン編集 ──

    private void Title_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return; // シングルクリックは通常の選択処理に任せる

        if ((sender as FrameworkElement)?.DataContext is ChapterViewModel cvm && cvm.IsUserDefined)
            cvm.IsEditing = true;
        e.Handled = true; // 行全体のダブルクリック(ジャンプ)への伝播を止める
    }

    private void TitleEditBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox { IsVisible: true } tb) return;

        // Text は Mode=OneWay のため、前回キャンセルした入力途中の文字列がそのまま残っている。
        // 編集を開始するたびに ViewModel の現在値へ明示的に同期し直す。
        if (tb.DataContext is ChapterViewModel cvm)
            tb.Text = cvm.Title;

        tb.Focus();
        tb.SelectAll();
    }

    private void TitleEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not ChapterViewModel cvm) return;

        if (e.Key == Key.Enter)
        {
            cvm.IsEditing = false;
            _vm.RenameChapter(cvm, tb.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            cvm.IsEditing = false;
            e.Handled = true;
        }
    }

    private void TitleEditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not ChapterViewModel cvm) return;
        if (!cvm.IsEditing) return;

        cvm.IsEditing = false;
        _vm.RenameChapter(cvm, tb.Text);
    }
}
