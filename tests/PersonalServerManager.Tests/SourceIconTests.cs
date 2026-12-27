using MudBlazor;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class SourceIconTests
{
    [Theory]
    [InlineData(null, "/icons/stash.png")]
    [InlineData("", "/icons/swarmui.ico")]
    [InlineData("  ", "/icons/calibre.svg")]
    [InlineData(null, "/icons/comic.ico")]
    [InlineData(null, "/icons/randomplot.ico")]
    public void ResolveUsesDefaultImageWhenNoCustomIconIsConfigured(string? custom, string defaultImage)
    {
        var icon = SourceIcon.Resolve(custom, defaultImage);

        Assert.Equal(SourceIconKind.Image, icon.Kind);
        Assert.Equal(defaultImage, icon.Value);
    }

    [Theory]
    [InlineData("Movie")]
    [InlineData("movie")]
    [InlineData("Material.Outlined.Movie")]
    public void ResolveUsesCustomMaterialIconWhenConfigured(string name)
    {
        var icon = SourceIcon.Resolve(name, "/icons/stash.png");

        Assert.Equal(SourceIconKind.Material, icon.Kind);
        Assert.Equal(Icons.Material.Outlined.Movie, icon.Value);
    }

    [Theory]
    [InlineData("https://x/y.svg")]
    [InlineData("/icons/stash.png")]
    [InlineData("photo.PNG")]
    [InlineData("/icons/custom.svg")]
    [InlineData("/uploads/0b8f3f8f-6a3c-4c1e-8f0e-5b7a3e2d9c41.png")]
    public void ResolveUsesCustomImageWhenConfigured(string image)
    {
        var icon = SourceIcon.Resolve(image, "/icons/stash.png");

        Assert.Equal(SourceIconKind.Image, icon.Kind);
        Assert.Equal(image, icon.Value);
    }

    [Fact]
    public void ResolvePreservesCustomEmojiAsText()
    {
        const string emoji = "🎬";
        var icon = SourceIcon.Resolve(emoji, "/icons/stash.png");

        Assert.Equal(SourceIconKind.Text, icon.Kind);
        Assert.Equal(emoji, icon.Value);
    }

    [Fact]
    public void ResolvePreservesUnknownText()
    {
        var icon = SourceIcon.Resolve("not an icon", "/icons/stash.png");
        Assert.Equal(SourceIconKind.Text, icon.Kind);
        Assert.Equal("not an icon", icon.Value);
    }

    [Fact]
    public void ResolvePreservesWindowsPathAsText()
    {
        const string path = @"C:\Media\custom-icon.png";
        var icon = SourceIcon.Resolve(path, "/icons/stash.png");

        Assert.Equal(SourceIconKind.Text, icon.Kind);
        Assert.Equal(path, icon.Value);
    }
}
