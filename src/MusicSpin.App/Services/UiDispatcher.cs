using Avalonia.Controls;
using Avalonia.Threading;

namespace MusicSpin.App.Services;

/// <summary>Runs view-model updates on the UI thread (player events arrive on background threads).</summary>
public interface IUiDispatcher
{
    void Post(Action action);

    /// <summary>Whether <see cref="RequestFrame"/> synchronizes callbacks to the display's VSync refresh.</summary>
    bool SupportsFrameSync => false;

    /// <summary>Schedules <paramref name="callback"/> on the next display animation frame (falls back to <see cref="Post"/>).</summary>
    void RequestFrame(Action callback) => Post(callback);
}

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    private TopLevel? _topLevel;

    public bool SupportsFrameSync => _topLevel is not null;

    public void Attach(TopLevel topLevel)
    {
        ArgumentNullException.ThrowIfNull(topLevel);
        _topLevel = topLevel;
    }

    public void Detach(TopLevel topLevel)
    {
        if (ReferenceEquals(_topLevel, topLevel))
        {
            _topLevel = null;
        }
    }

    public void Post(Action action) => Dispatcher.UIThread.Post(action);

    public void RequestFrame(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (_topLevel is { } top)
        {
            top.RequestAnimationFrame(_ => callback());
        }
        else
        {
            Dispatcher.UIThread.Post(callback);
        }
    }
}
