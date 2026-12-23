using System.Text;
using KryonDesk.Core.Agent;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class StreamingDeltaBufferTests
{
    [Fact]
    public void AppendText_CoalescesConsecutiveDeltasAndSchedulesOnce()
    {
        var buffer = new StreamingDeltaBuffer();

        Assert.True(buffer.AppendText("Hello"));
        Assert.False(buffer.AppendText(", "));
        Assert.False(buffer.AppendText("world!"));
        Assert.False(buffer.AppendText(string.Empty));
        Assert.False(buffer.AppendText(null));

        var chunks = buffer.Drain();
        Assert.Single(chunks);
        Assert.False(chunks[0].IsReasoning);
        Assert.Equal("Hello, world!", chunks[0].Delta);
    }

    [Fact]
    public void Append_PreservesChronologicalOrderAcrossReasoningAndText()
    {
        var buffer = new StreamingDeltaBuffer();

        Assert.True(buffer.AppendReasoning("Think "));
        Assert.False(buffer.AppendReasoning("more. "));
        Assert.False(buffer.AppendText("Answer "));
        Assert.False(buffer.AppendText("part1. "));
        Assert.False(buffer.AppendReasoning("Verify. "));
        Assert.False(buffer.AppendText("Done."));

        var chunks = buffer.Drain();
        Assert.Equal(4, chunks.Count);
        Assert.Equal((true, "Think more. "), chunks[0]);
        Assert.Equal((false, "Answer part1. "), chunks[1]);
        Assert.Equal((true, "Verify. "), chunks[2]);
        Assert.Equal((false, "Done."), chunks[3]);
    }

    [Fact]
    public void Drain_ResetsScheduleFlagForSubsequentAppends()
    {
        var buffer = new StreamingDeltaBuffer();

        Assert.True(buffer.AppendText("first"));
        Assert.False(buffer.AppendText("-batch"));
        Assert.Equal("first-batch", Assert.Single(buffer.Drain()).Delta);

        Assert.Empty(buffer.Drain());

        Assert.True(buffer.AppendText("second"));
        Assert.Equal("second", Assert.Single(buffer.Drain()).Delta);
    }

    [Fact]
    public async Task AppendText_ConcurrentProducers_LoseZeroCharacters()
    {
        var buffer = new StreamingDeltaBuffer();
        const int workers = 8;
        const int perWorker = 500;

        var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWorker; i++)
            {
                buffer.AppendText("x");
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        var chunks = buffer.Drain();
        var total = chunks.Sum(c => c.Delta.Length);
        Assert.Equal(workers * perWorker, total);
        Assert.All(chunks, c => Assert.False(c.IsReasoning));
    }

    [Fact]
    public void TakeAdaptiveFrame_SmoothlyPacesMediumBurstWithoutLoss()
    {
        var buffer = new StreamingDeltaBuffer();
        const string expected = "function hello() { return 'world from KryonDesk'; }";
        buffer.AppendText(expected);

        var collected = new StringBuilder();
        var frames = 0;
        while (buffer.HasPending)
        {
            var frame = buffer.TakeAdaptiveFrame(minChars: 2, maxChars: 160, catchUpFraction: 0.42);
            Assert.NotEmpty(frame);
            foreach (var (isReasoning, delta) in frame)
            {
                Assert.False(isReasoning);
                collected.Append(delta);
            }
            frames++;
            Assert.True(frames < 100);
        }

        Assert.True(frames > 1);
        Assert.Equal(expected, collected.ToString());
        Assert.Empty(buffer.TakeAdaptiveFrame());
    }

    [Fact]
    public void TakeAdaptiveFrame_AcceleratesLargeBurstCappedAtMaxChars()
    {
        var buffer = new StreamingDeltaBuffer();
        var payload = new string('A', 500);
        buffer.AppendText(payload);

        var firstFrame = buffer.TakeAdaptiveFrame(minChars: 2, maxChars: 160, catchUpFraction: 0.42);
        var firstLen = firstFrame.Sum(c => c.Delta.Length);
        Assert.Equal(160, firstLen);

        var remaining = buffer.Drain();
        Assert.Equal(340, remaining.Sum(c => c.Delta.Length));
    }

    [Fact]
    public void TakeAdaptiveFrame_PreservesOrderAndNeverSplitsSurrogatePair()
    {
        var buffer = new StreamingDeltaBuffer();
        buffer.AppendReasoning("A🚀B");
        buffer.AppendText("Done");

        var frame1 = buffer.TakeAdaptiveFrame(minChars: 2, maxChars: 160, catchUpFraction: 0.1);
        // "A" + high surrogate dari 🚀 harus otomatis mengambil low surrogate sehingga tidak terpotong
        Assert.Single(frame1);
        Assert.True(frame1[0].IsReasoning);
        Assert.Equal("A🚀", frame1[0].Delta);
        Assert.False(char.IsHighSurrogate(frame1[0].Delta[^1]));

        var collected = new StringBuilder(frame1[0].Delta);
        var rest = buffer.Drain();
        Assert.Equal(2, rest.Count);
        Assert.Equal((true, "B"), rest[0]);
        Assert.Equal((false, "Done"), rest[1]);
        collected.Append(rest[0].Delta);
        Assert.Equal("A🚀B", collected.ToString());
    }

    [Fact]
    public void TakeSmoothFrame_RampsInGentlyAndPreservesAllCharacters()
    {
        var buffer = new StreamingDeltaBuffer();
        const string expected = "Selesai! `favicon.ico` sudah dipasang dan **Your IP Address** sekarang memakai bendera lingkaran.";
        buffer.AppendText(expected);

        var firstFrame = buffer.TakeSmoothFrame();
        var firstLen = firstFrame.Sum(c => c.Delta.Length);
        // Frame awal harus lembut (tidak langsung memuntahkan setengah paragraf)
        Assert.InRange(firstLen, 1, 12);

        var collected = new StringBuilder();
        foreach (var (_, delta) in firstFrame) collected.Append(delta);

        var frames = 1;
        while (buffer.HasPending)
        {
            var frame = buffer.TakeSmoothFrame();
            Assert.NotEmpty(frame);
            foreach (var (isReasoning, delta) in frame)
            {
                Assert.False(isReasoning);
                collected.Append(delta);
            }
            frames++;
            Assert.True(frames < 200);
        }

        Assert.True(frames >= 4);
        Assert.Equal(expected, collected.ToString());
        Assert.Empty(buffer.TakeSmoothFrame());
    }

    [Fact]
    public void TakeSmoothFrame_DoesNotSplitMarkdownDelimitersOrSurrogatePairs()
    {
        var buffer = new StreamingDeltaBuffer();
        buffer.AppendText("AB**bold**🚀ok");

        var frame1 = buffer.TakeSmoothFrame(minChars: 3, maxChars: 3, targetFraction: 1.0, smoothingFactor: 1.0);
        var text1 = Assert.Single(frame1).Delta;
        // Karakter ke-3 adalah '*', diikuti '*' -> harus ikut mengambil '*' kedua agar tidak pecah di tengah "**"
        Assert.Equal("AB**", text1);

        var collected = new StringBuilder(text1);
        while (buffer.HasPending)
        {
            foreach (var (_, delta) in buffer.TakeSmoothFrame(minChars: 2, maxChars: 4))
            {
                Assert.False(char.IsHighSurrogate(delta[^1]));
                collected.Append(delta);
            }
        }

        Assert.Equal("AB**bold**🚀ok", collected.ToString());
    }
}
