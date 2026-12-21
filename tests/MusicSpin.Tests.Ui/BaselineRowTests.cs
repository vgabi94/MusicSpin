using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using MusicSpin.App.Controls;
using MusicSpin.App.Services;
using MusicSpin.Core.Settings;
using MusicSpin.Core.Updates;
using MusicSpin.Tests.Ui.Harness;

namespace MusicSpin.Tests.Ui;

/// <summary>
/// Typographic baseline alignment via <see cref="BaselineRow"/> across page headings, queue headers, sidebar counts,
/// sidebar update labels, and radio tag pills, plus edge cases (empty rows, hidden or empty text, expanding children).
/// </summary>
public sealed class BaselineRowTests
{
    private static double BaselineIn(Window root, TextBlock text)
    {
        var top = Gui.BoundsIn(root, text).Y;
        return top + text.Padding.Top + text.TextLayout.TextLines[0].Baseline;
    }

    private static void AssertSameBaseline(Window root, TextBlock first, TextBlock second)
    {
        var a = BaselineIn(root, first);
        var b = BaselineIn(root, second);
        Assert.True(Math.Abs(a - b) <= 0.5,
            $"'{first.Text}' (Y={Gui.BoundsIn(root, first).Y:0.##}, H={first.Bounds.Height:0.##}, base={first.TextLayout.TextLines[0].Baseline:0.##} -> {a:0.##}) " +
            $"vs '{second.Text}' (Y={Gui.BoundsIn(root, second).Y:0.##}, H={second.Bounds.Height:0.##}, base={second.TextLayout.TextLines[0].Baseline:0.##} -> {b:0.##})");
    }

    [AvaloniaFact]
    public async Task Page_heading_queue_header_sidebar_and_radio_tags_share_baselines()
    {
        var library = SampleLibrary.Create();
        library.Favorites.Add(library.Tracks[0].Id);
        library.Favorites.Add(library.Tracks[1].Id);

        var current = AppVersion.Parse("1.1.0");
        var release = new UpdateRelease(
            AppVersion.Parse("1.2.0"),
            "v1.2.0",
            UpdatePlatform.ReleaseTagUri("v1.2.0"),
            new UpdateAsset("musicspin-1.2.0-win-x64.tar.gz", new Uri("https://example.invalid/a.tar.gz"), 1024),
            new UpdateAsset("SHA256SUMS.txt", new Uri("https://example.invalid/s.txt"), 64),
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var updates = new FixedUpdateService(current, release);

        await using var app = await AppHarness.OpenAsync(new AppOptions
        {
            Scripted = true,
            Library = library,
            Covers = SampleLibrary.Covers(accents: true),
            Updates = updates,
            Settings = new AppSettings(),
        });
        await Gui.UntilAsync(() => app.ViewModel.AlbumsPage.Albums.Count == 10, "albums loaded");
        Gui.Settle();

        // 1. Page heading: "Albums 10"
        var pageTitle = Gui.Find<TextBlock>(app.Window, "PageTitle");
        var pageCount = Gui.Find<TextBlock>(app.Window, "PageCount");
        Assert.Equal("10", pageCount.Text);
        AssertSameBaseline(app.Window, pageTitle, pageCount);

        // 2. Sidebar Favorites + count ("Favorites 2")
        var favorites = Gui.Find<ContentControl>(app.Window, "FavoritesItem");
        var favTexts = Gui.All<TextBlock>(favorites).Where(t => t.IsEffectivelyVisible).ToList();
        var favTitle = favTexts.Single(t => t.Text == "Favorites");
        var favCount = favTexts.Single(t => t.Classes.Contains("navCount"));
        Assert.Equal("2", favCount.Text);
        AssertSameBaseline(app.Window, favTitle, favCount);

        // 3. Sidebar Install update + version ("Install update  1.2.0")
        await Gui.UntilAsync(() => Gui.Find<Button>(app.Window, "InstallUpdateButton").IsVisible, "update button shown");
        Gui.Settle();
        var installButton = Gui.Find<Button>(app.Window, "InstallUpdateButton");
        var updateLabel = Gui.All<TextBlock>(installButton).Single(t => t.Classes.Contains("updateLabel"));
        var updateVersion = Gui.All<TextBlock>(installButton).Single(t => t.Classes.Contains("updateVersion"));
        AssertSameBaseline(app.Window, updateLabel, updateVersion);

        // 4. Queue drawer header: "Queue  1 of 3"
        var drawer = app.ViewModel.QueueDrawer;
        await Gui.UntilAsync(() => drawer.ReadsFinished > 0 && drawer.ReadsFinished == drawer.ReadsStarted, "initial queue read");
        app.Scripted!.SetQueue([SampleLibrary.Item(6, 1), SampleLibrary.Item(6, 2), SampleLibrary.Item(6, 3)], 0, 0);
        await app.Scripted.PushAsync("queueChanged");
        await app.Scripted.PushAsync("stateChanged");
        drawer.Toggle();
        await Gui.UntilAsync(() => Gui.Find<TextBlock>(app.Window, "QueueSummary").Text == "1 of 3", "queue summary");
        Gui.Settle();
        var queueHeader = Gui.Find<Grid>(app.Window, "QueueHeader");
        var queueTitle = Gui.All<TextBlock>(queueHeader).Single(t => t.Classes.Contains("queueTitle"));
        var queueSummary = Gui.Find<TextBlock>(app.Window, "QueueSummary");
        AssertSameBaseline(app.Window, queueTitle, queueSummary);
        drawer.Close();

        // 5. Radio tag pills: e.g. "Jazz 11"
        app.ViewModel.Sidebar.NavigateCommand.Execute(app.ViewModel.Sidebar.Library.Single(i => i.Title == "Radio"));
        await Gui.UntilAsync(() => Gui.All<Button>(app.Window).Any(b => b.Classes.Contains("tag")), "radio tags");
        Gui.Settle();
        var tag = Gui.All<Button>(app.Window).First(b => b.Classes.Contains("tag"));
        var tagLabel = Gui.All<TextBlock>(tag).Single(t => t.Classes.Contains("label"));
        var tagCount = Gui.All<TextBlock>(tag).Single(t => t.Classes.Contains("count"));
        AssertSameBaseline(app.Window, tagLabel, tagCount);
    }

    [AvaloniaFact]
    public void Empty_hidden_and_expanding_children_measure_and_arrange_cleanly()
    {
        var window = new Window { Width = 300, Height = 120 };
        var row = new BaselineRow { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        window.Content = row;
        window.Show();
        Gui.Settle();

        // Empty row takes zero space.
        Assert.Equal(new Size(0, 0), row.DesiredSize);

        // Empty and hidden TextBlocks add neither width nor spacing, and icons stay vertically centred.
        var icon = new Border { Width = 14, Height = 14 };
        var primary = new TextBlock { Text = "Albums", FontSize = 24 };
        var empty = new TextBlock { Text = "", FontSize = 14 };
        var hidden = new TextBlock { Text = "99", FontSize = 14, IsVisible = false };
        var count = new TextBlock { Text = "61", FontSize = 14 };
        BaselineRow.SetExpand(primary, true);
        row.Children.Add(icon);
        row.Children.Add(primary);
        row.Children.Add(empty);
        row.Children.Add(hidden);
        row.Children.Add(count);
        Gui.Settle();

        AssertSameBaseline(window, primary, count);
        Assert.Equal(0, empty.Bounds.Width);
        // Expand gives primary the room between the icon and count, pushing count to the right edge.
        Assert.Equal(window.ClientSize.Width, Gui.BoundsIn(window, count).Right, 1);
        Assert.Equal(Gui.BoundsIn(window, icon).Right + 8, Gui.BoundsIn(window, primary).X, 1);
        Assert.Equal(Gui.BoundsIn(window, primary).Right + 8, Gui.BoundsIn(window, count).X, 1);
        // The icon is centred vertically in the row.
        Assert.Equal(row.Bounds.Height / 2, Gui.BoundsIn(window, icon).Center.Y, 1);

        window.Close();
    }

    private sealed class FixedUpdateService(AppVersion current, UpdateRelease release) : IUpdateService
    {
        public AppVersion CurrentVersion => current;

        public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new UpdateCheckResult(true, current, release, DateTimeOffset.UtcNow));

        public Task<PreparedUpdate> PrepareAsync(UpdateRelease target, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromException<PreparedUpdate>(new NotSupportedException());

        public Task InstallAndRestartAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void OpenUrl(Uri uri) { }
    }
}
