using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Noctis.Views;

/// <summary>
/// A tool pop-up's one action button (owner 12-12): the check starts the run, the same disc
/// stops it (a ring turning round a stop square), and the check draws itself back in when the
/// run completes. See RunButton.axaml.
/// </summary>
public partial class RunButton : UserControl
{
    public static readonly StyledProperty<ICommand?> StartCommandProperty =
        AvaloniaProperty.Register<RunButton, ICommand?>(nameof(StartCommand));

    public static readonly StyledProperty<ICommand?> StopCommandProperty =
        AvaloniaProperty.Register<RunButton, ICommand?>(nameof(StopCommand));

    public static readonly StyledProperty<bool> IsRunningProperty =
        AvaloniaProperty.Register<RunButton, bool>(nameof(IsRunning));

    /// <summary>The last run finished (not stopped, not failed): turning true draws the check in.</summary>
    public static readonly StyledProperty<bool> IsCompletedProperty =
        AvaloniaProperty.Register<RunButton, bool>(nameof(IsCompleted));

    public static readonly StyledProperty<string?> StartTipProperty =
        AvaloniaProperty.Register<RunButton, string?>(nameof(StartTip));

    public static readonly StyledProperty<string?> StopTipProperty =
        AvaloniaProperty.Register<RunButton, string?>(nameof(StopTip));

    public ICommand? StartCommand { get => GetValue(StartCommandProperty); set => SetValue(StartCommandProperty, value); }
    public ICommand? StopCommand { get => GetValue(StopCommandProperty); set => SetValue(StopCommandProperty, value); }
    public bool IsRunning { get => GetValue(IsRunningProperty); set => SetValue(IsRunningProperty, value); }
    public bool IsCompleted { get => GetValue(IsCompletedProperty); set => SetValue(IsCompletedProperty, value); }
    public string? StartTip { get => GetValue(StartTipProperty); set => SetValue(StartTipProperty, value); }
    public string? StopTip { get => GetValue(StopTipProperty); set => SetValue(StopTipProperty, value); }

    /// <summary>Check offset (in stroke widths) that hides it, round caps included.</summary>
    internal const double CheckHiddenOffset = 8;

    private ICommand? _watched;

    public RunButton()
    {
        InitializeComponent();
        ActionButton.Click += OnClick;
        Refresh();
    }

    /// <summary>The button the user presses (tests).</summary>
    internal Button Button => ActionButton;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (ActionButton is null) return;
        if (change.Property == StartCommandProperty || change.Property == StopCommandProperty)
        {
            Watch();
            Refresh();
        }
        else if (change.Property == IsRunningProperty || change.Property == StartTipProperty
                 || change.Property == StopTipProperty)
        {
            Refresh();
        }
        else if (change.Property == IsCompletedProperty && change.GetNewValue<bool>())
        {
            DrawCheckIn();
        }
    }

    private void Watch()
    {
        if (_watched != null) _watched.CanExecuteChanged -= OnCanExecuteChanged;
        _watched = StartCommand;
        if (_watched != null) _watched.CanExecuteChanged += OnCanExecuteChanged;
    }

    private void OnCanExecuteChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var running = IsRunning;
        CheckGlyph.Classes.Set("away", running);
        StopGlyph.Classes.Set("away", !running);
        Ring.Classes.Set("away", !running);
        Ring.IsActive = running;
        ActionButton.IsEnabled = running ? StopCommand != null : StartCommand?.CanExecute(null) == true;
        var tip = running ? StopTip : StartTip;
        ToolTip.SetTip(ActionButton, tip);
        AutomationProperties.SetName(ActionButton, tip ?? string.Empty);
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        var command = IsRunning ? StopCommand : StartCommand;
        if (command?.CanExecute(null) == true) command.Execute(null);
    }

    /// <summary>
    /// Puts the check at its hidden offset with no transition, then hands it back to the
    /// transition, which moves it to 0 (the draw). The transition runs from the value it was
    /// given, so it needs no drawn frame in between, and the check can never stay hidden.
    /// </summary>
    private void DrawCheckIn()
    {
        var transitions = CheckGlyph.Transitions;
        CheckGlyph.Transitions = null;
        CheckGlyph.StrokeDashOffset = CheckHiddenOffset;
        CheckGlyph.Transitions = transitions;
        Dispatcher.UIThread.Post(() => CheckGlyph.StrokeDashOffset = 0, DispatcherPriority.Background);
    }
}
