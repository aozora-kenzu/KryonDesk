using KryonDesk.Core.Agent;
using KryonDesk.Core.Git;
using KryonDesk.Core.Security;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class GitWorkbenchAndTerminalTests : IDisposable
{
    private readonly string _tempDir;

    public GitWorkbenchAndTerminalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kryondesk-wb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void ParsePorcelainStatus_SeparatesStagedUnstagedAndUntrackedFiles()
    {
        const string sample =
            "M  src/App.cs\n" +
            " M src/View.axaml\n" +
            "MM src/Both.cs\n" +
            "R  old.cs -> new.cs\n" +
            "?? notes/todo.md\n";

        var entries = GitService.ParsePorcelainStatus(sample);

        Assert.Contains(entries, e => e.RelativePath == "src/App.cs" && e.IsStaged && e.DisplayStatus == "M");
        Assert.Contains(entries, e => e.RelativePath == "src/View.axaml" && !e.IsStaged && !e.IsUntracked && e.DisplayStatus == "M");
        Assert.Contains(entries, e => e.RelativePath == "src/Both.cs" && e.IsStaged);
        Assert.Contains(entries, e => e.RelativePath == "src/Both.cs" && !e.IsStaged);
        Assert.Contains(entries, e => e.RelativePath == "new.cs" && e.IsStaged && e.DisplayStatus == "R");
        Assert.Contains(entries, e => e.RelativePath == "notes/todo.md" && !e.IsStaged && e.IsUntracked && e.DisplayStatus == "U");
    }

    [Fact]
    public async Task InteractiveTerminalService_StreamsOutputRedactsSecretsAndFormatsForChat()
    {
        var redactor = new SecretRedactor();
        const string secret = "sk-live-secret-token-999888";
        redactor.RegisterSecret(secret);

        using var terminal = new InteractiveTerminalService(redactor);
        var streamed = new List<(string Line, bool IsError)>();

        var result = await terminal.RunCommandAsync(
            $"Write-Output 'hello {secret}'; [Console]::Error.WriteLine('sample stderr')",
            _tempDir,
            (line, isErr) => streamed.Add((line, isErr)));

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.WasCancelled);
        Assert.DoesNotContain(secret, result.CombinedOutput);
        Assert.Contains("[REDACTED]", result.CombinedOutput);
        Assert.Contains(streamed, s => !s.IsError && s.Line.Contains("hello [REDACTED]"));
        Assert.Contains(streamed, s => s.IsError && s.Line.Contains("sample stderr"));

        var chatPrompt = InteractiveTerminalService.FormatOutputForChat("dotnet build", 1, "error CS0103: missing symbol");
        Assert.Contains("exited with code **1**", chatPrompt);
        Assert.Contains("error CS0103", chatPrompt);
        Assert.Contains("diagnose this error", chatPrompt);
    }
}
