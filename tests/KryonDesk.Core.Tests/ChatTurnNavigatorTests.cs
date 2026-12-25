using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ChatTurnNavigatorTests
{
    [Fact]
    public void BuildTurns_GroupsUserAndAssistantMessagesWithAccurateIndices()
    {
        var t1 = new DateTimeOffset(2026, 12, 25, 8, 10, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 25, 8, 15, 0, TimeSpan.Zero);
        var messages = new List<ChatMessage>
        {
            new() { Id = "u1", Role = "user", Content = "First prompt", Timestamp = t1 },
            new() { Id = "a1", Role = "assistant", Content = "First **reply** with [link](https://example.com)." },
            new() { Id = "u2", Role = "user", Content = "Second prompt", Timestamp = t2 },
            new() { Id = "a2", Role = "assistant", Content = "Second reply part 1." },
            new() { Id = "a3", Role = "assistant", Content = "Second reply part 2." }
        };

        var turns = ChatTurnNavigatorHelper.BuildTurns(messages);

        Assert.Equal(2, turns.Count);
        Assert.Equal(1, turns[0].TurnNumber);
        Assert.Equal(2, turns[0].TotalTurns);
        Assert.Equal("u1", turns[0].UserMessageId);
        Assert.Equal(0, turns[0].UserMessageIndex);
        Assert.Equal("First prompt", turns[0].PromptTitle);
        Assert.Equal("First reply with link.", turns[0].AssistantSnippet);
        Assert.Equal(t1, turns[0].Timestamp);

        Assert.Equal(2, turns[1].TurnNumber);
        Assert.Equal(2, turns[1].TotalTurns);
        Assert.Equal("u2", turns[1].UserMessageId);
        Assert.Equal(2, turns[1].UserMessageIndex);
        Assert.Equal("Second prompt", turns[1].PromptTitle);
        Assert.Equal("Second reply part 1. Second reply part 2.", turns[1].AssistantSnippet);
        Assert.Equal(t2, turns[1].Timestamp);
    }

    [Fact]
    public void CleanMarkdownSnippet_StripsMarkdownNoiseAndTruncatesCleanly()
    {
        const string md = """
            <!-- hidden comment -->
            ### Heading
            - **Bold** item with `code` and [docs](https://botsec.dev)
            ```csharp
            var x = 1;
            ```
            """;

        var cleaned = ChatTurnNavigatorHelper.CleanMarkdownSnippet(md, 180);
        Assert.DoesNotContain("hidden comment", cleaned);
        Assert.DoesNotContain("###", cleaned);
        Assert.DoesNotContain("**", cleaned);
        Assert.DoesNotContain("```", cleaned);
        Assert.DoesNotContain("https://botsec.dev", cleaned);
        Assert.Contains("Heading Bold item with code and docs", cleaned);

        var longText = new string('a', 200);
        var truncated = ChatTurnNavigatorHelper.CleanMarkdownSnippet(longText, 50);
        Assert.Equal(50, truncated.Length);
        Assert.EndsWith("...", truncated);
    }

    [Fact]
    public void BuildTurns_UsesAttachmentLabelWhenPromptTextIsEmpty()
    {
        var messages = new List<ChatMessage>
        {
            new()
            {
                Id = "u1",
                Role = "user",
                Content = "   ",
                Attachments = [new ContextAttachment { Kind = AttachmentKind.Image, Label = "screen.png" }]
            },
            new()
            {
                Id = "u2",
                Role = "user",
                Content = "",
                Attachments =
                [
                    new ContextAttachment { Kind = AttachmentKind.File, Label = "a.cs" },
                    new ContextAttachment { Kind = AttachmentKind.File, Label = "b.cs" }
                ]
            }
        };

        var turns = ChatTurnNavigatorHelper.BuildTurns(messages);
        Assert.Equal(2, turns.Count);
        Assert.Equal("[Image] screen.png", turns[0].PromptTitle);
        Assert.Equal("2 attachments", turns[1].PromptTitle);
    }
}
