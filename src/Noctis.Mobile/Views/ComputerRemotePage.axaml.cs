using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Noctis.Mobile.ViewModels;

namespace Noctis.Mobile.Views;

/// <summary>
/// The remote's view-only behaviour: the seek and volume bars send on release only (one command
/// per gesture, not one per pixel), and while a finger is on either the computer's answers leave
/// it alone (<see cref="ComputerRemotePageViewModel.IsSeeking"/>). While the page shows, a ticker
/// moves the playhead on between the computer's answers (<see cref="ComputerRemotePageViewModel.AdvancePlayhead"/>).
/// </summary>
public partial class ComputerRemotePage : UserControl
{
    private static readonly TimeSpan PlayheadTick = TimeSpan.FromMilliseconds(250);
    private DispatcherTimer? _ticker;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ticker ??= new DispatcherTimer(PlayheadTick, DispatcherPriority.Background, (_, _) => Vm?.AdvancePlayhead());
        _ticker.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _ticker?.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public ComputerRemotePage()
    {
        InitializeComponent();
        RemoteSeekBar.ScrubStarted += (_, _) => { if (Vm is { } vm) vm.IsSeeking = true; };
        RemoteSeekBar.ScrubCanceled += (_, _) => { if (Vm is { } vm) vm.IsSeeking = false; };
        RemoteSeekBar.ScrubCompleted += (_, _) => _ = Vm?.SeekAsync(RemoteSeekBar.Value);
        RemoteVolume.ScrubStarted += (_, _) => { if (Vm is { } vm) vm.IsChangingVolume = true; };
        RemoteVolume.ScrubCanceled += (_, _) => { if (Vm is { } vm) vm.IsChangingVolume = false; };
        RemoteVolume.ScrubCompleted += (_, _) => _ = Vm?.SetVolumeAsync(RemoteVolume.Value);
    }

    private ComputerRemotePageViewModel? Vm => DataContext as ComputerRemotePageViewModel;
}
