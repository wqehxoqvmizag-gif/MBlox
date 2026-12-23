using System.Windows;
using System.Windows.Controls;

namespace MBlox.Desktop.UI;

public partial class PlaceDialog : Window
{
    internal Place Value { get; private set; }

    internal PlaceDialog(Place place, IEnumerable<string> profiles, Place[] games)
    {
        InitializeComponent();
        Value = place;
        LabelInput.Text = place.Name;
        GameList.ItemsSource = games;
        if (place.Target.Length > 0) GameList.SelectedItem = place;
        Memo.Text = place.Note;
        Colors.ItemsSource = Enumerable.Range(0, 4).Select(i => (place with { Cover = i }).Tint);
        Colors.SelectedIndex = place.Cover;
        Config.Content = Words.T(place.Config) + "   ▾";
        Config.ContextMenu = new ContextMenu();
        foreach (var name in profiles.Prepend(null))
        {
            var item = new MenuItem { Header = Words.T(name ?? "Без изменений") };
            item.Click += (_, _) =>
            {
                Value = Value with { Flags = name };
                Config.Content = Words.T(Value.Config) + "   ▾";
            };
            Config.ContextMenu.Items.Add(item);
        }
        Loaded += (_, _) => LabelInput.Focus();
    }

    private void SelectFlags(object sender, RoutedEventArgs e)
    {
        Config.ContextMenu.PlacementTarget = Config;
        Config.ContextMenu.IsOpen = true;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LabelInput.Text)) Error.Text = Words.T("Введите название.");
        else if (GameList.SelectedItem is not Place game) Error.Text = Words.T("Выберите игру из списка.");
        else
        {
            Value = Value with { Name = LabelInput.Text.Trim(), Target = game.Target,
                Note = Memo.Text.Trim(), Cover = Math.Max(0, Colors.SelectedIndex) };
            DialogResult = true;
        }
    }
}
