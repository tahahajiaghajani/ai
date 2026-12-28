using Raval.Modules.Ai.Providers;

namespace Raval.Tests.Ai;

/// <summary>Reasoning of "thinking" models never reaches the visible answer, however the stream is cut.</summary>
public class ThinkFilterTests
{
    private static string Stream(params string[] chunks)
    {
        var f = new ThinkFilter();
        return string.Concat(chunks.Select(f.Push)) + f.Flush();
    }

    [Fact]
    public void ReasoningBlocksAreHidden()
    {
        Assert.Equal("پاسخ", Stream("<think>بررسی</think>\n\nپاسخ"));
        Assert.Equal("پاسخ", Stream("<thi", "nk>بررسی</th", "ink>\n\n", "پاسخ"));
        Assert.Equal("الف ب", Stream("الف <think>x</think>ب"));
    }

    [Fact]
    public void ALoneClosingTagBeforeTheAnswerIsDropped()
    {
        // Qwen3 on llama.cpp with thinking off: the template closes the block in the prompt, the model repeats the close
        Assert.Equal("سلام، در خدمتم.", Stream("</think>\n\nسلام، در خدمتم."));
        Assert.Equal("سلام", Stream("\n</think>", "\n\nسلام"));
        Assert.Equal("سلام", Stream("</th", "ink>", "\n\n", "سلام"));
        Assert.Equal("سلام", Stream("<", "/", "think", ">", "سلام"));
    }

    [Fact]
    public void TextThatOnlyLooksLikeATagIsKept()
    {
        Assert.Equal("</table> آماده است", Stream("</t", "able> آماده است"));
        Assert.Equal("</th", Stream("</th"));
        Assert.Equal("پاسخ </think> ادامه", Stream("پاسخ </think> ادامه")); // after visible text it is just text
    }

    [Fact]
    public void CompleteTextsLoseReasoningWhoseOpeningWasInThePrompt()
    {
        Assert.Equal("{\"a\":1}", ThinkFilter.Strip("باید JSON بدهم</think>\n{\"a\":1}"));
        Assert.Equal("پاسخ", ThinkFilter.Strip("</think>\n\nپاسخ"));
        Assert.Equal("پاسخ", ThinkFilter.Strip("<think>x</think>پاسخ"));
        Assert.Equal("بدون برچسب", ThinkFilter.Strip("بدون برچسب"));
    }
}
