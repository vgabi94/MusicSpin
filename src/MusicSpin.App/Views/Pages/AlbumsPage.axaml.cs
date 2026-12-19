using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using MusicSpin.App.Theming;
using MusicSpin.App.ViewModels;

namespace MusicSpin.App.Views.Pages;

public partial class AlbumsPage : UserControl
{
    private AlbumsPageViewModel? _viewModel;
    private TopLevel? _topLevel;

    public AlbumsPage()
    {
        InitializeComponent();
        AlbumGrid.SizeChanged += (_, e) => ReportWidth(e.NewSize.Width);
        DataContextChanged += (_, _) => OnViewModelChanged();
    }

    private void OnViewModelChanged()
    {
        _viewModel?.Settings.PropertyChanged -= OnSettingsChanged;
        _viewModel = DataContext as AlbumsPageViewModel;
        _viewModel?.Settings.PropertyChanged += OnSettingsChanged;
        ReportCoverPixels(0);
        ReportWidth(AlbumGrid.Bounds.Width);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ShelfTilt))
        {
            ReportPerBoard(AlbumGrid.Bounds.Width);
        }
    }

    private void ReportWidth(double width)
    {
        ReportColumns(width);
        ReportPerBoard(width);
    }

    /// <summary>
    /// The mockup's grid: as many columns of at least CardMinWidth as fit with CardColumnGap between them (CSS
    /// repeat(auto-fill, minmax(176px, 1fr))).
    /// </summary>
    private void ReportColumns(double width)
    {
        if (_viewModel is { } viewModel && width > 0 && Resource<double>("CardMinWidth") is { } minWidth && Resource<double>("CardColumnGap") is { } gap)
        {
            viewModel.Columns = Math.Max(1, (int)((width + gap) / (minWidth + gap)));
            ReportCoverPixels(((width + gap) / viewModel.Columns) - gap);
        }
    }

    /// <summary>
    /// The most pixels across a cover shows at: a card's art is scaled to the card's width, and a shelf's sleeve is
    /// ShelfSleeveSize wide. Covers are decoded no larger.
    /// </summary>
    private void ReportCoverPixels(double cardWidth)
    {
        if (_viewModel is { } viewModel && TopLevel.GetTopLevel(this) is { } top && Resource<double>("ShelfSleeveSize") is { } shelf)
        {
            viewModel.CoverPixels = (int)Math.Ceiling(Math.Max(cardWidth, shelf) * top.RenderScaling);
        }
    }

    /// <summary>
    /// Before its items are laid out (and ask for their covers), the sleeve's size and the screen's scaling are known:
    /// the first covers are decoded for those, and again only for cards wider than that.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.ScalingChanged += OnScalingChanged;
        ReportCoverPixels(0);
        ReportWidth(AlbumGrid.Bounds.Width);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _topLevel?.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        ReportCoverPixels(0);
        ReportWidth(AlbumGrid.Bounds.Width);
    }

    /// <summary>The mockup's shelfPerRow: as many sleeves as fit on a board at the current tilt (see <see cref="ShelfGeometry"/>).</summary>
    private void ReportPerBoard(double width)
    {
        if (_viewModel is { } viewModel && width > 0 && Resource<double>("ShelfSleeveSize") is { } size && Resource<Thickness>("ShelfRowPadding") is { } padding)
        {
            viewModel.PerBoard = ShelfGeometry.PerBoard(width - padding.Left - padding.Right, size, viewModel.Settings.ShelfTilt);
        }
    }

    private T? Resource<T>(string key)
        where T : struct
        => this.TryFindResource(key, out var value) && value is T found ? found : null;
}
