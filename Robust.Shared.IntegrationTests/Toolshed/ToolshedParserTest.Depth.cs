using System.Text;
using NUnit.Framework;
using Robust.Shared.Console;
using Robust.Shared.Toolshed.Syntax;

namespace Robust.UnitTesting.Shared.Toolshed;

internal sealed partial class ToolshedParserTest
{
    [Test]
    public async Task CompletionDepthFlagBelongsToOneRequest()
    {
        await Server.WaitAssertion(() =>
        {
            var shell = new ConsoleShell(Server.ConsoleHost, null, true);
            // Use ordinary integer blocks in the guarded parser, without a network request.
            var line = "i 1";
            for (var i = 0; i < ParserContext.MaxCommandDepth; i++)
                line = "i { " + line + " }";

            Toolshed.GetCompletions(shell, line, out var exceeded);
            Assert.That(exceeded, Is.True);
            Toolshed.GetCompletions(shell, "i 1", out exceeded);
            Assert.That(exceeded, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NestedCommandStopsAtLimit(bool complete)
    {
        await Server.WaitAssertion(() =>
        {
            // Exercise the final two levels with an ordinary numeric block.
            const int startDepth = ParserContext.MaxCommandDepth - 1;
            var ctx = new ParserContext("i { i 1 }", Toolshed, this)
            {
                CommandDepth = startDepth,
                GenerateCompletions = complete,
            };
            Assert.That(CommandRun.TryParse(ctx, null, null, out var run), Is.False);
            Assert.That(run, Is.Null);
            Assert.That(ctx.CommandDepth, Is.EqualTo(startDepth));
            Assert.That(ctx.CommandDepthExceeded, Is.True);
            if (complete)
            {
                Assert.That(ctx.Completions, Is.Not.Null.And.Not.SameAs(CompletionResult.Empty));
                Assert.That(ctx.Completions!.Options, Is.Empty);
            }
            else
                Assert.That(ctx.Error, Is.TypeOf<CommandDepthError>());

            AssertResult("i { i 1 }", 1);
        });
    }

    [Test]
    public async Task LastLevelAllowsSequentialCommandsAndRestoresDepth()
    {
        await Server.WaitAssertion(() =>
        {
            const int startDepth = ParserContext.MaxCommandDepth - 1;
            var ctx = new ParserContext("i 2 + 3 + 4", Toolshed, this) { CommandDepth = startDepth };
            Assert.That(CommandRun.TryParse(ctx, null, null, out _), Is.True);
            Assert.That(ctx.CommandDepth, Is.EqualTo(startDepth));
            Assert.That(ctx.CommandDepthExceeded, Is.False);

            var block = new ParserContext("{ i 1 }", Toolshed, this) { CommandDepth = startDepth };
            var slice = block.SliceBlock(new Rune('{'), new Rune('}'));
            Assert.That(slice!.CommandDepth, Is.EqualTo(startDepth));
        });
    }
}
