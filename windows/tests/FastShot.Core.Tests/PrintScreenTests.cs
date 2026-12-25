using System.Windows.Threading;
using FastShot;
using Xunit;

namespace FastShot.Core.Tests;

public class PrintScreenTests
{
    readonly List<string> fired = [];

    /// <summary>Not started: the presses are passed in, no key of this computer is touched.</summary>
    PrintScreenHook Hook()
    {
        var hook = new PrintScreenHook(Dispatcher.CurrentDispatcher);
        typeof(PrintScreenHook).GetField("bindings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(hook, new Dictionary<KeyCombo, Action> { [KeyCombo.PrintScreen] = () => fired.Add("shot"), [KeyCombo.ShiftPrintScreen] = () => fired.Add("video") });
        return hook;
    }

    [Fact]
    public void EachPressFiresOnceForItsExactModifiers()
    {
        var hook = Hook();
        hook.Press(true, 0, 0)?.Invoke();
        hook.Press(true, 0, 500)?.Invoke(); // held
        hook.Press(false, 0, 600)?.Invoke();
        hook.Press(true, Native.MOD_SHIFT, 700)?.Invoke();
        hook.Press(false, Native.MOD_SHIFT, 750)?.Invoke();
        hook.Press(true, Native.MOD_ALT, 800)?.Invoke(); // Windows' own window capture
        Assert.Equal(["shot", "video"], fired);
    }

    [Fact]
    public void ALostReleaseDoesNotBlockTheNextPress()
    {
        var hook = Hook();
        hook.Press(true, 0, 0)?.Invoke();
        hook.Press(true, 0, 5000)?.Invoke();
        Assert.Equal(["shot", "shot"], fired);
    }

    [Fact]
    public void OnlyPrintScreenIsWatched()
    {
        Assert.True(PrintScreenHook.Covers(KeyCombo.ShiftPrintScreen));
        Assert.False(PrintScreenHook.Covers(KeyCombo.ControlShift2));
    }
}
