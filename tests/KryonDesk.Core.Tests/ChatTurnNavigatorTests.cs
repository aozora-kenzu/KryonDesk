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

    [Fact]
    public void BuildNavNodes_ShortChat_KeepsAllTurnsAsSingleDots()
    {
        var baseTime = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var turns = Enumerable.Range(1, ChatTurnNavigatorHelper.DefaultMaxVisibleNodes)
            .Select(i => new ChatTurnSummary(i, ChatTurnNavigatorHelper.DefaultMaxVisibleNodes, $"u{i}", (i - 1) * 2, $"Prompt {i}", $"Reply {i}", baseTime.AddMinutes(i * 3)))
            .ToList();

        var nodes = ChatTurnNavigatorHelper.BuildNavNodes(turns, "Short Chat");

        Assert.Equal(turns.Count, nodes.Count);
        Assert.All(nodes, n => Assert.False(n.IsGroup));
    }

    [Fact]
    public void BuildNavNodes_LongChat_GroupsOlderTurnsIntoPillsAndKeepsRecentDots()
    {
        var baseTime = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var total = 30;
        var turns = Enumerable.Range(1, total)
            .Select(i => new ChatTurnSummary(i, total, $"u{i}", (i - 1) * 2, $"Prompt {i}", $"Reply {i}", baseTime.AddMinutes(i * 5)))
            .ToList();

        var nodes = ChatTurnNavigatorHelper.BuildNavNodes(turns, "Long Chat");

        Assert.True(nodes.Count <= ChatTurnNavigatorHelper.DefaultMaxVisibleNodes);
        Assert.Contains(nodes, n => n.IsGroup);

        var recent = nodes.TakeLast(ChatTurnNavigatorHelper.DefaultKeepRecentSingleCount).ToList();
        Assert.All(recent, n => Assert.False(n.IsGroup));
        Assert.Equal(
            turns.TakeLast(ChatTurnNavigatorHelper.DefaultKeepRecentSingleCount).Select(t => t.UserMessageId),
            recent.Select(n => n.Turns[0].UserMessageId));

        var flattened = nodes.SelectMany(n => n.Turns).Select(t => t.UserMessageId).ToList();
        Assert.Equal(turns.Select(t => t.UserMessageId), flattened);
    }

    [Fact]
    public void BuildNavNodes_SplitsByTimeGapAndFormatsSubtitleLikeAntigravity()
    {
        var localOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25, 18, 34, 0));
        var session1Start = new DateTimeOffset(2026, 12, 25, 18, 34, 0, localOffset);
        var session2Start = new DateTimeOffset(2026, 12, 25, 22, 0, 0, localOffset);

        var turns = new List<ChatTurnSummary>();
        for (var i = 0; i < 10; i++)
        {
            turns.Add(new ChatTurnSummary(i + 1, 28, $"s1-{i}", i * 2, $"Session 1 #{i + 1}", "", session1Start.AddMinutes(i * 5)));
        }
        for (var i = 0; i < 9; i++)
        {
            turns.Add(new ChatTurnSummary(11 + i, 28, $"s2-{i}", (10 + i) * 2, $"Session 2 #{i + 1}", "", session2Start.AddMinutes(i * 4)));
        }
        for (var i = 0; i < 9; i++)
        {
            turns.Add(new ChatTurnSummary(20 + i, 28, $"r-{i}", (19 + i) * 2, $"Recent #{i + 1}", "", session2Start.AddMinutes(40 + i * 2)));
        }

        var nodes = ChatTurnNavigatorHelper.BuildNavNodes(turns, "Enhancing KryonDesk UI");
        var groups = nodes.Where(n => n.IsGroup).ToList();

        Assert.True(groups.Count >= 2);
        Assert.Equal("Enhancing KryonDesk UI", groups[0].GroupTitle);
        Assert.Contains("Fri, Dec 25", groups[0].GroupSubtitle);
        Assert.Contains("–", groups[0].GroupSubtitle);
        Assert.Contains("10 turns", groups[0].GroupSubtitle);
        Assert.Contains("9 turns", groups[1].GroupSubtitle);
    }

    [Fact]
    public void BuildNavNodes_VeryLongChat_CapsVisibleNodesAtMaximum()
    {
        var baseTime = new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero);
        var total = 120;
        var turns = Enumerable.Range(1, total)
            .Select(i => new ChatTurnSummary(i, total, $"u{i}", (i - 1) * 2, $"Prompt {i}", $"Reply {i}", baseTime.AddMinutes(i * 15)))
            .ToList();

        var nodes = ChatTurnNavigatorHelper.BuildNavNodes(turns, "Mega Session");

        Assert.True(nodes.Count <= ChatTurnNavigatorHelper.DefaultMaxVisibleNodes);
        var flattened = nodes.SelectMany(n => n.Turns).Select(t => t.UserMessageId).ToList();
        Assert.Equal(turns.Select(t => t.UserMessageId), flattened);
    }
}
