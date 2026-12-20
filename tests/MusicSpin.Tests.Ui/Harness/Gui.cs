using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MusicSpin.Tests.Ui.Harness;

/// <summary>Waiting, finding and clicking in a headless window.</summary>
internal static class Gui
{
    private static readonly Func<Dispatcher, DispatcherPriority, bool> s_hasJobs =
        (Func<Dispatcher, DispatcherPriority, bool>)Delegate.CreateDelegate(
            typeof(Func<Dispatcher, DispatcherPriority, bool>),
            typeof(Dispatcher).GetMethod("HasJobsWithPriority", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(DispatcherPriority)])
            ?? throw new MissingMethodException(nameof(Dispatcher), "HasJobsWithPriority"));

    /// <summary>
    /// Runs queued UI work, the dispatcher timers due, and lays out and renders (no time passes). It ends on a render:
    /// hit testing reads the last rendered frame, not the layout, so work that ran after the frame (posted while
    /// rendering, or a reply from the player's thread) would leave a click aimed by layout landing on what was there.
    /// </summary>
    public static void Settle()
    {
        RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        if (s_hasJobs(Dispatcher.UIThread, DispatcherPriority.SystemIdle))
        {
            RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>
    /// Runs queued UI work and the dispatcher timers that are due. Avalonia fires due timers only after it runs a job, and
    /// keeps animations rendering between frames on a timer, so this posts a job first.
    /// </summary>
    public static void RunJobs()
    {
        Dispatcher.UIThread.Post(static () => { });
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Lets running transitions finish without moving the app's fake clock (the animation clock only moves when a test
    /// moves it; see <see cref="UiTime"/>). Most transitions take at most 0.5 s at Motion Smooth; the shelf's
    /// take up to 1.1 s, so its tests pass a longer <paramref name="longest"/>.
    /// </summary>
    public static void FinishAnimations(int longest = 600) => UiTime.FinishAnimations(TimeSpan.FromMilliseconds(longest));

    /// <summary>
    /// Waits (in real time: the player and the library work on their own threads) until <paramref name="condition"/>
    /// holds, running UI work meanwhile.
    /// </summary>
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var spins = 0;
        while (true)
        {
            RunJobs();
            if (condition())
            {
                Settle();
                return;
            }

            // Most waits are for background IPC or library threads rather than layout, so avoid rendering twice
            // on every poll iteration while still pumping a render tick early for layout-dependent conditions.
            if (spins is 1 or 4 || (spins > 4 && spins % 16 == 0))
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                RunJobs();
                if (condition())
                {
                    Settle();
                    return;
                }
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            if (spins++ < 3)
            {
                await Task.Yield();
            }
            else
            {
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }
        }
    }

    /// <summary>The control named <paramref name="name"/> anywhere under <paramref name="root"/> (user controls have their own name scopes).</summary>
    public static T Find<T>(Visual root, string name)
        where T : Control
        => root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name)
           ?? throw new InvalidOperationException($"No {typeof(T).Name} named '{name}'.");

    public static IEnumerable<T> All<T>(Visual root) => root.GetVisualDescendants().OfType<T>();

    /// <summary>Clicks the middle of <paramref name="control"/>.</summary>
    public static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
                    ?? throw new InvalidOperationException($"{control} is not in the window.");
        if (window.InputHitTest(point) is not Visual hit || (hit != control && !control.IsVisualAncestorOf(hit)))
        {
            throw new InvalidOperationException($"Clicking {Describe(control)} at {point} would hit {Describe(window.InputHitTest(point) as Visual)} instead.");
        }

        var clicked = false;
        void OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => clicked = true;
        if (control is Button target)
        {
            target.Click += OnClick;
        }

        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle();
        if (control is Button button)
        {
            button.Click -= OnClick;
            if (!clicked)
            {
                throw new InvalidOperationException($"{control} got the mouse but did not click (enabled: {button.IsEffectivelyEnabled}).");
            }
        }
    }

    /// <summary>A visual and its named ancestors ("Border.menu#MenuBox in Canvas#MenuLayer"), for failure messages.</summary>
    private static string Describe(Visual? visual)
    {
        static string One(Visual v) => v.GetType().Name + string.Concat((v as StyledElement)?.Classes.Select(c => "." + c) ?? [])
                                       + ((v as StyledElement)?.Name is { } name ? "#" + name : string.Empty);
        if (visual is null)
        {
            return "nothing";
        }

        var named = visual.GetVisualAncestors().OfType<StyledElement>().Where(a => a.Name is not null).Take(2).Cast<Visual>();
        return string.Join(" in ", new[] { visual }.Concat(named).Select(One));
    }

    /// <summary>Moves the mouse over the middle of <paramref name="control"/>.</summary>
    public static void Hover(Window window, Control control)
    {
        window.MouseMove(Middle(window, control));
        Settle();
    }

    /// <summary>Two clicks in a row on the middle of <paramref name="control"/> (a double-click).</summary>
    public static void DoubleClick(Window window, Control control)
    {
        var point = Middle(window, control);
        window.MouseMove(point);
        for (var i = 0; i < 2; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }

        Settle();
    }

    private static Point Middle(Window window, Control control)
        => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
           ?? throw new InvalidOperationException($"{control} is not in the window.");

    public static void Press(Window window, Key key, PhysicalKey physical, string? text = null)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, text);
        if (text is not null && window.IsVisible)
        {
            window.KeyTextInput(text);
        }

        if (window.IsVisible)
        {
            window.KeyRelease(key, RawInputModifiers.None, physical, text);
        }

        Settle();
    }

    /// <summary>The control's position and size in window coordinates.</summary>
    public static Rect BoundsIn(Window window, Control control)
    {
        var topLeft = control.TranslatePoint(default, window) ?? throw new InvalidOperationException($"{control} is not in the window.");
        return new Rect(topLeft, control.Bounds.Size);
    }
}

/// <summary>
/// Keeps one tiny window open for the whole test session. When the last headless window closes, the render timer
/// stops, and the next window restarts it with a new stopwatch: Avalonia's animation clock jumps back to zero and
/// transitions started after that stall. A window that stays open keeps the clock running, as in the real app.
/// </summary>
internal static class RenderClock
{
    private static Window? s_keepAlive;

    public static void KeepRunning()
    {
        if (s_keepAlive is not null)
        {
            return;
        }

        s_keepAlive = new Window { Width = 1, Height = 1, ShowActivated = false };
        s_keepAlive.Show();
        Gui.Settle();
    }
}
