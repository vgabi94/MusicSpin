using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace MusicSpin.App.Views;

public partial class TitleBar : UserControl
{
    public TitleBar()
    {
        InitializeComponent();
        ClearSearch.Click += (_, _) => SearchBox.Focus();
        SearchBar.PointerPressed += (_, e) =>
        {
            if (!SearchBox.IsFocused && e.Source is Visual source && !ClearSearch.IsVisualAncestorOf(source) && source != ClearSearch)
            {
                SearchBox.Focus();
            }
        };
    }
}
