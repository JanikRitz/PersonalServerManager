using MudBlazor;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class SourceIconTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolveUsesDefaultMaterialIconWhenNoCustomIconIsConfigured(string? custom)
    {
        var icon = SourceIcon.Resolve(custom, "Movie");

        Assert.True(icon.IsMaterial);
        Assert.Equal(Icons.Material.Outlined.Movie, icon.Value);
    }

    [Theory]
    [InlineData("Favorite")]
    [InlineData("favorite")]
    [InlineData("Material.Outlined.FaVoRiTe")]
    public void ResolveUsesCustomMaterialIconWhenConfigured(string name)
    {
        var icon = SourceIcon.Resolve(name, "Movie");

        Assert.True(icon.IsMaterial);
        Assert.Equal(Icons.Material.Outlined.Favorite, icon.Value);
    }

    [Fact]
    public void ResolvePreservesCustomEmojiAsText()
    {
        const string emoji = "🎬";
        var icon = SourceIcon.Resolve(emoji, "Movie");

        Assert.False(icon.IsMaterial);
        Assert.Equal(emoji, icon.Value);
    }

    [Fact]
    public void ResolvePreservesUnknownText()
    {
        var icon = SourceIcon.Resolve("not an icon", "Movie");
        Assert.False(icon.IsMaterial);
        Assert.Equal("not an icon", icon.Value);
    }
}
