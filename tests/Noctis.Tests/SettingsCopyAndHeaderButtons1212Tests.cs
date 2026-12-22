using System.Xml.Linq;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12, Settings: (1) the Copy buttons of Local API, Web Remote, Connect a phone and
/// the API key say "Copied!" inside the button, with Edit Info › File › Copy path's motion
/// (Local API and Web Remote had a separate red "Copied!" beside the button, the other two
/// switched at once); (2) Sync with another computer's Connect sits top right of its card;
/// (3) Guest accounts' Create sits top right beside Cancel.
/// </summary>
public class SettingsCopyAndHeaderButtons1212Tests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Settings() =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml"));

    private static XElement Named(XDocument doc, string name) =>
        doc.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    private static bool HasClass(XElement e, string cls) =>
        ((string?)e.Attribute("Classes") ?? string.Empty).Split(' ').Contains(cls);

    [Theory]
    [InlineData("LocalApiCopyButton", "LocalApiTokenCopied", "CopyLocalApiTokenCommand", "TextBlock")]
    [InlineData("WebRemoteCopyButton", "WebRemoteUrlCopied", "CopyWebRemoteUrlCommand", "TextBlock")]
    [InlineData("PairAddressCopyButton", "NoctisServerUrlCopied", "CopyNoctisServerUrlCommand", "TextBlock")]
    [InlineData("PairAddressCopyButton", "NoctisServerUrlCopied", "CopyNoctisServerUrlCommand", "PathIcon")]
    [InlineData("ApiKeyCopyButton", "IssuedApiKeyCopied", "CopyIssuedApiKeyCommand", "PathIcon")]
    public void ACopyButton_SaysCopied_InItsOwnLabel(string name, string flag, string command, string labelKind)
    {
        var doc = Settings();
        var button = Named(doc, name);

        Assert.True(HasClass(button, "copy-swap"));
        Assert.Equal($"{{Binding {flag}}}", (string?)button.Attribute("Classes.copied"));
        Assert.Equal($"{{Binding {command}}}", (string?)button.Attribute("Command"));

        // Both states in one cell (the button keeps the wider one's width), neither shown or
        // hidden by IsVisible: the styles fade and slide them.
        var labels = button.Descendants().Where(e => e.Name.LocalName == labelKind).ToList();
        var copy = Assert.Single(labels, e => HasClass(e, "copy-label"));
        var copied = Assert.Single(labels, e => HasClass(e, "copied-label"));
        Assert.Same(copy.Parent, copied.Parent);
        Assert.All(labels, e => Assert.Null(e.Attribute("IsVisible")));

        // No second "Copied!" beside the button any more.
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("IsVisible") == $"{{Binding {flag}}}");
    }

    [Fact]
    public void TheSwap_HasCopyPathsMotion()
    {
        var doc = Settings();
        XElement Style(string selector) => doc.Descendants().Single(e => e.Name.LocalName == "Style" && (string?)e.Attribute("Selector") == selector);
        string? Value(XElement style, string property) =>
            (string?)style.Elements().Single(s => (string?)s.Attribute("Property") == property).Attribute("Value");

        var resting = Style("Button.copy-swap TextBlock.copied-label, Button.copy-swap PathIcon.copied-label");
        Assert.Equal("0", Value(resting, "Opacity"));
        Assert.Equal("translateY(6px)", Value(resting, "RenderTransform"));
        var shown = Style("Button.copy-swap.copied TextBlock.copied-label, Button.copy-swap.copied PathIcon.copied-label");
        Assert.Equal("1", Value(shown, "Opacity"));
        var gone = Style("Button.copy-swap.copied TextBlock.copy-label, Button.copy-swap.copied PathIcon.copy-label");
        Assert.Equal("0", Value(gone, "Opacity"));
        Assert.Equal("translateY(-6px)", Value(gone, "RenderTransform"));
        Assert.Equal("{DynamicResource AccentColorBrush}", Value(Style("Button.copy-swap TextBlock.copied-label"), "Foreground"));

        // The same numbers as Edit Info's Copy path.
        var metadata = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "MetadataWindow.axaml"));
        var settings = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml"));
        foreach (var line in new[]
                 {
                     "<DoubleTransition Property=\"Opacity\" Duration=\"0:0:0.18\" Easing=\"CubicEaseOut\"/>",
                     "<TransformOperationsTransition Property=\"RenderTransform\" Duration=\"0:0:0.22\" Easing=\"CubicEaseOut\"/>",
                 })
        {
            Assert.Contains(line, metadata);
            Assert.Contains(line, settings);
        }
    }

    [Fact]
    public void SyncWithAnotherComputer_ConnectIsAtTheBottomRight_NotUnderTheForm()
    {
        // Account & Devices design A (owner 12-17): the form is in the Other computer pop-up, and
        // Connect is its one red button at the bottom right (it was top right); the X cancels.
        var doc = Settings();
        var connect = Named(doc, "ComputerLinkConnectButton");
        var footer = connect.Parent!;

        Assert.Equal("StackPanel", footer.Name.LocalName);
        Assert.Contains("int-popup-foot", ((string?)footer.Attribute("Classes"))!.Split(' '));
        Assert.Contains("accent-btn", ((string?)connect.Attribute("Classes"))!.Split(' '));
        Assert.Equal("{Binding IsComputerLinkFormVisible}", (string?)footer.Attribute("IsVisible"));
        Assert.Equal("ComputerPopup", (string?)footer.Ancestors().First(a => a.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) != null).Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")));
        Assert.DoesNotContain(Named(doc, "ComputerLinkForm").Descendants(), e => e.Name.LocalName == "Button");
        // Enter in the password box still connects.
        Assert.Contains(Named(doc, "ComputerLinkPasswordBox").Descendants(), e => (string?)e.Attribute("Command") == "{Binding ConnectComputerLinkCommand}");
    }

    [Fact]
    public void GuestAccounts_CreateIsAtTheBottomRight_BesideCancel()
    {
        // Account & Devices design A (owner 12-17): the form is in the Guests pop-up; Create is its
        // one red button at the bottom right, after Cancel as in every pop-up (it was top right).
        var doc = Settings();
        var create = Named(doc, "CreateGuestButton");
        var cancel = Named(doc, "CancelGuestButton");

        Assert.Same(create.Parent, cancel.Parent);
        Assert.True(cancel.IsBefore(create));
        Assert.Equal("{Binding IsAddGuestVisible}", (string?)create.Parent!.Attribute("IsVisible"));
        Assert.Contains("int-popup-foot", ((string?)create.Parent!.Attribute("Classes"))!.Split(' '));
        var page = create.Ancestors().First(a => (string?)a.Attribute(X + "Name") == "GuestsPopup");
        Assert.Contains(page.Descendants(), e => (string?)e.Attribute("Text") == "{loc:T Guests.Title}");
        Assert.DoesNotContain(Named(doc, "AddGuestForm").Descendants(), e => e.Name.LocalName == "Button");
        Assert.Contains(Named(doc, "GuestPasswordBox").Descendants(), e => (string?)e.Attribute("Command") == "{Binding AddGuestCommand}");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
