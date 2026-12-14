using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Noctis.Mobile.Views;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Phone bug 5 (12-14): "Rename Playlist: the caret jumps to the start while typing." The Rename
/// prompt's field is mounted for real (PromptSheet: Focus + SelectAll after the pop, the two-way
/// FieldText binding, CanConfirm re-enabling Save) and typed into the way Avalonia.Android 12.1.6
/// types: its TextEditBuffer.Replace selects the range through the TextBox's IME client, sends a
/// forward-delete key, raises TextInput on the TopLevel, then puts the selection after the text
/// (AvaloniaInputConnection → CommitTextCommand / CompositionTextCommand). After every character
/// the caret must sit at the end, and the view model must hold what the box shows.
/// </summary>
public class MobilePromptCaretTests
{
    private static MobileFixtures.Rig RigWithPlaylist()
    {
        var a = MobileFixtures.Song("Alpha");
        var mix = new Playlist { Name = "Night Drive", TrackIds = { a.Id } };
        return MobileFixtures.MakeRig(new[] { a }, seed: p => p.SavePlaylistsAsync(new List<Playlist> { mix }));
    }

    private static TextInputMethodClient ImeClient(TextBox box)
    {
        var args = new TextInputMethodClientRequestedEventArgs { RoutedEvent = InputElement.TextInputMethodClientRequestedEvent };
        box.RaiseEvent(args);
        return Assert.IsAssignableFrom<TextInputMethodClient>(args.Client);
    }

    /// <summary>Avalonia.Android's TextEditBuffer.Replace, step for step, on the headless window.</summary>
    private static void Replace(Window window, TextInputMethodClient client, int start, int end, string text)
    {
        if (end > start)
        {
            client.Selection = new TextSelection(start, end);
            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        }
        window.KeyTextInput(text);
        client.Selection = new TextSelection(start + text.Length, start + text.Length);
    }

    private static async Task<(Window Window, TextBox Field, TextInputMethodClient Client)> OpenRename(MobileFixtures.Rig rig)
    {
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        rig.Shell.AskRenamePlaylist(rig.Shell.Library.Playlists.Single());
        window.UpdateLayout();
        // The pop's focus + select-all runs after two frames, or after 500 ms without frames.
        await Task.Delay(700);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var field = MobileFixtures.Named<TextBox>(view.FindControl<PromptSheet>("Prompt")!, "PromptField");
        Assert.True(field.IsFocused);
        Assert.Equal((0, "Night Drive".Length), (field.SelectionStart, field.SelectionEnd));
        return (window, field, ImeClient(field));
    }

    private static void AssertCaretAtEnd(TextBox field, string expected, MobileFixtures.Rig rig)
    {
        Assert.Equal(expected, field.Text);
        Assert.Equal(expected, rig.Shell.Prompt!.FieldText);
        Assert.Equal(expected.Length, field.CaretIndex);
        Assert.Equal(expected.Length, field.SelectionStart);
        Assert.Equal(expected.Length, field.SelectionEnd);
    }

    /// <summary>commitText, one character at a time: the first replaces the selected name.</summary>
    [AvaloniaFact]
    public async Task CommitText_OneCharacterAtATime_KeepsTheCaretAtTheEnd()
    {
        using var rig = RigWithPlaylist();
        var (window, field, client) = await OpenRename(rig);
        try
        {
            var typed = "";
            foreach (var c in "Road Trip")
            {
                var sel = client.Selection;
                Replace(window, client, Math.Min(sel.Start, sel.End), Math.Max(sel.Start, sel.End), c.ToString());
                typed += c;
                AssertCaretAtEnd(field, typed, rig);
            }
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>setComposingText growing a word (Gboard / Samsung Keyboard): each call replaces the
    /// composing region with the longer word, then the caret goes after it.</summary>
    [AvaloniaFact]
    public async Task ComposingText_GrowingAWord_KeepsTheCaretAtTheEnd()
    {
        using var rig = RigWithPlaylist();
        var (window, field, client) = await OpenRename(rig);
        try
        {
            // The caret put after the name (a tap at its end), then a space committed.
            client.Selection = new TextSelection(11, 11);
            Replace(window, client, 11, 11, " ");
            AssertCaretAtEnd(field, "Night Drive ", rig);
            int compStart = 12, compEnd = 12;
            var word = "";
            foreach (var c in "Mix")
            {
                word += c;
                Replace(window, client, compStart, compEnd, word);
                compEnd = compStart + word.Length;
                AssertCaretAtEnd(field, "Night Drive " + word, rig);
            }
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The desktop path (a hardware keyboard): plain TextInput per key.</summary>
    [AvaloniaFact]
    public async Task KeyTextInput_OneKeyAtATime_KeepsTheCaretAtTheEnd()
    {
        using var rig = RigWithPlaylist();
        var (window, field, _) = await OpenRename(rig);
        try
        {
            var typed = "";
            foreach (var c in "Road")
            {
                window.KeyTextInput(c.ToString());
                typed += c;
                AssertCaretAtEnd(field, typed, rig);
            }
        }
        finally
        {
            window.Close();
        }
    }
}
