using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>"Music Video from YouTube" for one song (see <see cref="MusicVideoPickerViewModel"/>).</summary>
public partial class MusicVideoPickerDialog : Window
{
    /// <summary>Room kept above and below the card when the window is shorter than it.</summary>
    private const double CardWindowMargin = 48;

    public MusicVideoPickerDialog()
    {
        InitializeComponent();
        SizeChanged += (_, e) => CardContent.MaxHeight = Math.Max(0, e.NewSize.Height - CardWindowMargin);
    }

    public MusicVideoPickerDialog(MusicVideoPickerViewModel vm) : this()
    {
        DataContext = vm;
        vm.Closed += (_, _) => Close();
        Closed += (_, _) => vm.Stop();
        // The search runs as the dialog opens: the list is the "Wrong video?" answer.
        Opened += (_, _) => _ = vm.SearchCommand.ExecuteAsync(null);
        // The link box is on the Link page (owner 12-09): it takes the keys once that page shows.
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MusicVideoPickerViewModel.IsLinkPage) && vm.IsLinkPage)
                Dispatcher.UIThread.Post(() => LinkBox.Focus(), DispatcherPriority.Loaded);
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MusicVideoPickerViewModel vm)
        {
            e.Handled = true;
            vm.CloseCommand.Execute(null);
            return;
        }
        base.OnKeyDown(e);
    }
}
