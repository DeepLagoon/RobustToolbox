using System.Numerics;
using System.Text;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Input;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Client.UserInterface;

[TestFixture]
public sealed class DebugConsoleTest : RobustIntegrationTest
{
    // The headless client's usual DummyFont has zero height and cannot exercise scrolling or wrapping.
    private sealed class ConsoleFont : Font
    {
        public override int GetAscent(float scale) => 10;
        public override int GetDescent(float scale) => 2;
        public override int GetHeight(float scale) => 12;
        public override int GetLineHeight(float scale) => 14;
        public override CharMetrics? GetCharMetrics(Rune rune, float scale, bool fallback = true)
            => new CharMetrics(0, 10, 7, 7, 12);
        public override float DrawChar(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale,
            Color color, bool fallback = true) => 7;
        public override float DrawCharOutline(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale,
            TextOutline outline, bool fallback = true) => 7;
    }

    private static void Frame(DebugConsole console) => console.DoFrameUpdateRecursive(new FrameEventArgs(0.1f));

    private static (DebugConsole Console, OutputPanel Output, VScrollBar Scroll, Button Resume)
        OpenConsole(ClientIntegrationInstance client, int limit)
    {
        client.Resolve<IConfigurationManager>().SetCVar(CVars.ConMaxEntries, limit);
        var console = new DebugConsole();
        client.Resolve<IUserInterfaceManager>().RootControl.AddChild(console);
        var output = console.FindControl<OutputPanel>("Output");
        output.Stylesheet = new Stylesheet(new[]
        {
            new StyleRule(new SelectorElement(typeof(OutputPanel), null, null, null),
                new[] { new StyleProperty("font", new ConsoleFont()) }),
        });
        output.ForceRunStyleUpdate();
        console.Measure(new Vector2(340, 140));
        console.Arrange(new UIBox2(0, 0, 340, 140));
        console.Clear();
        for (var i = 0; i < limit; i++)
            console.AddFormattedLine(FormattedMessage.FromUnformatted($"Before {i}"));
        Frame(console);
        var scroll = UiTestHelpers.FindDescendant<VScrollBar>(output);
        Assert.That(scroll.Value, Is.GreaterThan(0));
        Assert.That(scroll.IsAtEnd, Is.True);
        return (console, output, scroll, UiTestHelpers.FindDescendant<Button>(output));
    }

    [Test]
    public async Task WheelFreezesBeforeAnimationEvenWhenHistoryAndQueueOverflow()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() =>
        {
            var (console, output, scroll, resume) = OpenConsole(client, 3000);
            var bottom = scroll.Value;
            output.MouseWheel(new GUIMouseWheelEventArgs(Vector2.UnitY, output, default, default, default, default));
            Assert.That(scroll.Value, Is.EqualTo(bottom));
            Assert.That(scroll.IsAtEnd, Is.False);
            for (var i = 0; i < 4123; i++)
                console.AddFormattedLine(FormattedMessage.FromUnformatted($"After {i}"));
            Frame(console);
            Assert.That(scroll.ValueTarget, Is.LessThan(bottom));
            Assert.That(output.GetMessage(0).ToString(), Is.EqualTo("Before 0"));
            Assert.That(output.GetMessage(^1).ToString(), Is.EqualTo("Before 2999"));
            Assert.That(console.PendingMessageCount, Is.EqualTo(3000));
            Assert.That(resume.Visible, Is.True);
            Assert.That(resume.Text, Does.Contain("4123").And.Contain("1123"));

            UiTestHelpers.ClickButton(resume);
            Assert.That(console.PendingMessageCount, Is.Zero);
            Assert.That(resume.Visible, Is.False);
            Assert.That(output.EntryCount, Is.EqualTo(3000));
            Assert.That(output.GetMessage(0).ToString(), Does.Contain("1123\nAfter 1123"));
            Assert.That(output.GetMessage(^1).ToString(), Is.EqualTo("After 4122"));
            Assert.That(scroll.Value, Is.EqualTo(scroll.MaxValue - scroll.Page));
            console.Orphan();
        });
    }

    [Test]
    public async Task WrappedHistorySurvivesTypingAndTrimUntilManualReturnOrPageDown()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() =>
        {
            var (console, output, scroll, resume) = OpenConsole(client, 30);
            var height = scroll.MaxValue;
            var wrapped = new string('W', 220) + "\nSecond line";
            console.AddFormattedLine(FormattedMessage.FromUnformatted(wrapped));
            Frame(console);
            Assert.That(scroll.MaxValue - height, Is.GreaterThan(28), "Text must wrap in addition to the newline.");
            scroll.Value = 37;
            console.CommandBar.GrabKeyboardFocus();
            console.CommandBar.Text = "help";
            console.CommandBar.CursorPosition = 0;
            console.CommandBar.KeyBindDown(new GUIBoundKeyEventArgs(EngineKeyFunctions.TextCursorEnd,
                BoundKeyState.Down, default, false, default, default));
            Assert.That(console.CommandBar.CursorPosition, Is.EqualTo(4));
            console.AddFormattedLine(FormattedMessage.FromUnformatted("Queued"));
            client.Resolve<IConfigurationManager>().SetCVar(CVars.ConMaxEntries, 20);
            Frame(console);
            Assert.That(output.GetMessage(0).ToString(), Is.EqualTo("Before 1"));
            Assert.That(output.GetMessage(^1).ToString(), Is.EqualTo(wrapped));
            Assert.That(scroll.Value, Is.EqualTo(37));
            Assert.That(resume.Visible, Is.True);

            scroll.Value = scroll.MaxValue;
            Frame(console);
            Assert.That(output.EntryCount, Is.EqualTo(20));
            Assert.That(output.GetMessage(^1).ToString(), Is.EqualTo("Queued"));
            Assert.That(console.CommandBar.Text, Is.EqualTo("help"));
            Assert.That(resume.Visible, Is.False);
            scroll.Value = 0;
            console.AddFormattedLine(FormattedMessage.FromUnformatted("PageDown"));
            Frame(console);
            console.CommandBar.KeyBindDown(new GUIBoundKeyEventArgs(EngineKeyFunctions.TextScrollToBottom,
                BoundKeyState.Down, default, false, default, default));
            Assert.That(output.GetMessage(^1).ToString(), Is.EqualTo("PageDown"));
            Assert.That(scroll.IsAtEnd, Is.True);
            Assert.That(console.CommandBar.Text, Is.EqualTo("help"));
            console.Orphan();
        });
    }

    [Test]
    public async Task SubmitResumesAndClearDiscardsFrozenHistoryAndOverflow()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() =>
        {
            var (console, output, scroll, resume) = OpenConsole(client, 30);
            scroll.Value = 0;
            console.AddFormattedLine(FormattedMessage.FromUnformatted("Pending"));
            Frame(console);
            console.CommandBar.Text = "echo resumed";
            console.CommandBar.ForceSubmitText();
            Assert.That(scroll.IsAtEnd, Is.True);
            Assert.That(console.PendingMessageCount, Is.Zero);
            Assert.That(resume.Visible, Is.False);
            Assert.That(Enumerable.Range(0, output.EntryCount).Select(i => output.GetMessage(i).ToString()),
                Does.Contain("Pending"));

            scroll.Value = 0;
            for (var i = 0; i < 50; i++)
                console.AddFormattedLine(FormattedMessage.FromUnformatted("Discard me"));
            Frame(console);
            Assert.That(resume.Visible, Is.True);
            console.Clear();
            Assert.That(console.PendingMessageCount, Is.Zero);
            Assert.That(output.EntryCount, Is.Zero);
            Assert.That(resume.Visible, Is.False);
            console.AddFormattedLine(FormattedMessage.FromUnformatted("Fresh"));
            Frame(console);
            Assert.That(output.GetMessage(0).ToString(), Is.EqualTo("Fresh"));
            Assert.That(scroll.IsAtEnd, Is.True);
            console.Orphan();
        });
    }

    [Test]
    public async Task HiddenConsoleKeepsOnlyRecentMessages()
    {
        var client = StartClient();
        await client.WaitIdleAsync();
        await client.WaitPost(() =>
        {
            var ui = client.Resolve<IUserInterfaceManager>();
            var config = client.Resolve<IConfigurationManager>();
            var console = new DebugConsole { Visible = false };
            ui.RootControl.AddChild(console);
            console.Clear();

            Parallel.For(0, 100_000, i => console.AddFormattedLine(FormattedMessage.FromUnformatted($"Message {i}")));
            Assert.That(console.PendingMessageCount, Is.EqualTo(CVars.ConMaxEntries.DefaultValue));

            config.SetCVar(CVars.ConMaxEntries, 2);
            Assert.That(console.PendingMessageCount, Is.EqualTo(2));

            console.AddFormattedLine(FormattedMessage.FromUnformatted("First retained message"));
            console.AddFormattedLine(FormattedMessage.FromUnformatted("Last retained message"));
            console.Visible = true;
            console.DoFrameUpdateRecursive(new FrameEventArgs(0));

            var output = console.FindControl<OutputPanel>("Output");
            Assert.That(output.EntryCount, Is.EqualTo(2));
            Assert.That(output.GetMessage(0).ToString(), Is.EqualTo("First retained message"));
            Assert.That(output.GetMessage(1).ToString(), Is.EqualTo("Last retained message"));
            Assert.That(console.PendingMessageCount, Is.Zero);

            var message = FormattedMessage.FromUnformatted("Pending error");
            console.Visible = false;
            console.AddFormattedLine(message);
            console.Clear();
            Assert.That(console.PendingMessageCount, Is.Zero);
            Assert.That(output.EntryCount, Is.Zero);

            config.SetCVar(CVars.ConMaxEntries, 0);
            console.AddFormattedLine(message);
            Assert.That(console.PendingMessageCount, Is.Zero);
            console.Orphan();
        });
    }
}
