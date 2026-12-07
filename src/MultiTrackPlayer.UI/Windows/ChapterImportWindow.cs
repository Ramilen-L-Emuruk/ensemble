using System.Windows;
using System.Windows.Controls;
using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.UI.Windows;

/// <summary>保存済みチャプターを名前と時刻で確認し、利用者が選択して取り込む。</summary>
public sealed class ChapterImportWindow : Window
{
    public string? SelectedPath { get; private set; }
    public ChapterImportWindow(IReadOnlyList<ChapterImportCandidate> candidates)
    {
        Title = "保存済みチャプターを取り込む";
        Width = 600;
        Height = 430;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(150) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var list = new ListBox { ItemsSource = candidates, DisplayMemberPath = nameof(ChapterImportCandidate.DisplayName) };
        var preview = new TextBox { IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 8) };
        Grid.SetRow(preview, 1);
        var import = new Button { Content = "現在の動画へ追加", Padding = new Thickness(12, 6, 12, 6), IsEnabled = false };
        Grid.SetRow(import, 2);
        list.SelectionChanged += (_, _) =>
        {
            var selected = list.SelectedItem as ChapterImportCandidate;
            preview.Text = selected?.Preview ?? "";
            import.IsEnabled = selected != null;
        };
        import.Click += (_, _) =>
        {
            if (list.SelectedItem is not ChapterImportCandidate selected) return;
            SelectedPath = selected.Path;
            DialogResult = true;
        };
        grid.Children.Add(list);
        grid.Children.Add(preview);
        grid.Children.Add(import);
        Content = grid;
    }
}
