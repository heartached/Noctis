using Avalonia.Controls;

namespace Noctis.Views;

/// <summary>
/// The artist's About pop-up (owner 11-30): the About card's title or "Read more" on the artist
/// page opens it. MainWindow hosts it on the Settings sheet's blurred backdrop
/// (ArtistAboutOverlay); the view model is the artist page's own.
/// </summary>
public partial class ArtistAboutSheetView : UserControl
{
    public ArtistAboutSheetView()
    {
        InitializeComponent();
    }

    /// <summary>Back to the top of the text: the overlay keeps this view between opens.</summary>
    internal void ResetScroll() => SheetScroll.Offset = default;

    /// <summary>Where the keyboard starts when the pop-up opens: the text, so the arrow and page
    /// keys scroll it and Tab moves on to the links and the close button.</summary>
    internal void FocusContent() => SheetScroll.Focus();
}
