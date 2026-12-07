using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;

namespace Launcher.App.Tests;

/// <summary>
/// The native test driver opens the window on the owner's test monitor without activation, so a
/// test run never takes focus or input from the program in use. Without the option nothing changes.
/// </summary>
public sealed class TestWindowCommandLineTests
{
    [Fact]
    public void WithoutTheOptionNoPositionIsRequested()
    {
        var commandLine = TestWindowCommandLine.Parse(["--dev-fixture-catalog", "fixtures", "--unrelated", "1,2"]);

        Assert.False(commandLine.HasPosition);
        Assert.Null(commandLine.X);
        Assert.Null(commandLine.Y);
        Assert.Null(commandLine.Problem);
    }

    [Theory]
    [InlineData("2584,24", 2584, 24)]
    [InlineData("-1920,0", -1920, 0)]
    [InlineData(" 10 , 20 ", 10, 20)]
    [InlineData("32767,-32767", 32767, -32767)]
    public void AValidPositionIsRead(string value, int x, int y)
    {
        var commandLine = TestWindowCommandLine.Parse(["--dev-fixture-catalog", "fixtures", TestWindowCommandLine.Option, value]);

        Assert.Null(commandLine.Problem);
        Assert.True(commandLine.HasPosition);
        Assert.Equal(x, commandLine.X);
        Assert.Equal(y, commandLine.Y);
    }

    [Fact]
    public void TheOptionNameIsCaseInsensitive()
    {
        var commandLine = TestWindowCommandLine.Parse(["--TEST-Window-POSITION", "5,6"]);

        Assert.Equal(5, commandLine.X);
        Assert.Equal(6, commandLine.Y);
    }

    [Theory]
    [InlineData("--test-window-position")]
    [InlineData("--test-window-position", "--dev-fixture-catalog", "fixtures")]
    [InlineData("--test-window-position", "1,2", "--test-window-position", "3,4")]
    [InlineData("--test-window-position", "12")]
    [InlineData("--test-window-position", "1,2,3")]
    [InlineData("--test-window-position", "x,2")]
    [InlineData("--test-window-position", "1.5,2")]
    [InlineData("--test-window-position", "40000,0")]
    [InlineData("--test-window-position", "0,-40000")]
    [InlineData("--test-window-position", "")]
    public void InvalidOptionsGiveNoPositionAndAProblemWithoutTheValue(params string[] arguments)
    {
        var commandLine = TestWindowCommandLine.Parse(arguments);

        Assert.False(commandLine.HasPosition);
        var problem = Assert.IsType<string>(commandLine.Problem);
        Assert.False(string.IsNullOrWhiteSpace(problem));
        Assert.All(
            arguments.Where(argument => argument.Length > 0 && !argument.StartsWith("--", StringComparison.Ordinal)),
            value => Assert.DoesNotContain(value, problem, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void APositionPlacesTheWindowManuallyAndWithoutActivation()
    {
        var window = new Window();

        App.ApplyTestWindowPosition(window, TestWindowCommandLine.Parse([TestWindowCommandLine.Option, "2584,24"]));

        Assert.Equal(WindowStartupLocation.Manual, window.WindowStartupLocation);
        Assert.Equal(new PixelPoint(2584, 24), window.Position);
        Assert.False(window.ShowActivated);
    }

    [AvaloniaFact]
    public void WithoutTheOptionTheWindowKeepsItsNormalStart()
    {
        var window = new Window { WindowStartupLocation = WindowStartupLocation.CenterScreen };

        App.ApplyTestWindowPosition(window, TestWindowCommandLine.Parse([]));
        App.ApplyTestWindowPosition(window, TestWindowCommandLine.Parse([TestWindowCommandLine.Option, "bad"]));

        Assert.Equal(WindowStartupLocation.CenterScreen, window.WindowStartupLocation);
        Assert.True(window.ShowActivated);
    }
}
