using Missum.App.Services;

namespace Missum.Tests;

public sealed class ComputerControlsTests
{
    [Theory]
    [InlineData("Paket", 2)]
    [InlineData("paket", 2)]
    [InlineData("sped", 3)]
    // Two entries contain it, or none: the model has to name the whole entry.
    [InlineData("a", -1)]
    [InlineData("Kurier", -1)]
    public void AnOptionIsFoundByItsNameOrAnUnmistakablePart(string wanted, int expected) =>
        Assert.Equal(expected, ComputerControls.MatchOption(["Abholung", "Brief", "Paket", "Spedition"], wanted));

    [Theory]
    [InlineData("true", true)]
    [InlineData("an", true)]
    [InlineData("false", false)]
    [InlineData("aus", false)]
    [InlineData("vielleicht", null)]
    public void ACheckBoxTakesOnOrOff(string text, bool? expected) => Assert.Equal(expected, ComputerControls.OnOrOff(text));

    [Fact]
    public void AFieldTellsItsTextWithItsLineBreaks()
    {
        Assert.Equal("Bitte klingeln\nHintereingang", ComputerControls.FieldText("Bitte klingeln\r\nHintereingang\r\n"));
        Assert.Equal("", ComputerControls.FieldText(null));
        // A long text is recognizable as cut, not as shortened by the program.
        Assert.Equal(new string('a', 200) + "… (450 Zeichen)", ComputerControls.FieldText(new string('a', 450)));
        // Windows cuts what it hands out: the length is then only a lower bound.
        Assert.Equal(new string('a', 200) + "… (mindestens 4096 Zeichen)", ComputerControls.FieldText(new string('a', 4096)));
    }

    [Theory]
    [InlineData("4", 4d)]
    [InlineData("2,5", 2.5)]
    [InlineData("2.5", 2.5)]
    [InlineData("vier", null)]
    public void ASliderTakesANumber(string text, double? expected) => Assert.Equal(expected, ComputerControls.ParseNumber(text));
}
