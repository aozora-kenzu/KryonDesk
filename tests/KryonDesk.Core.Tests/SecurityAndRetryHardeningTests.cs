using System.Net;
using System.Text;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using Xunit;

namespace KryonDesk.Core.Tests;

// Verifikasi hardening fail-closed PermissionPolicy dan retry berbasis idempotency pada ResilientHttpHandler
public sealed class SecurityAndRetryHardeningTests
{
    [Theory]
    // PowerShell cmdlets, aliases, .NET static calls, obfuscation, & invocation operators
    [InlineData("""{"command":"Remove-Item important.txt"}""")]
    [InlineData("""{"command":"ri important.txt"}""")]
    [InlineData("""{"command":"Clear-Content appsettings.json"}""")]
    [InlineData("""{"command":"Set-Content -Path a.txt -Value hacked"}""")]
    [InlineData("""{"command":"[System.IO.Directory]::Delete('.', $true)"}""")]
    [InlineData("""{"command":"& ('r'+'m') -rf ."}""")]
    [InlineData("""{"command":"Start-Process cmd"}""")]
    [InlineData("""{"command":"saps powershell"}""")]
    [InlineData("""{"command":"Set-Alias x Remove-Item"}""")]
    [InlineData("""{"command":"powershell -Command Remove-Item *"}""")]
    [InlineData("""{"command":"pwsh -c dotnet test"}""")]
    [InlineData("""{"command":"r`m -rf /tmp/x"}""")]
    [InlineData("""{"command":"dotnet test \u2014filter foo"}""")]
    // CMD bypasses, caret escapes, & env expansion
    [InlineData("""{"command":"cmd /c del /f /q *"}""")]
    [InlineData("""{"command":"cmd /c dir"}""")]
    [InlineData("""{"command":"del important.txt"}""")]
    [InlineData("""{"command":"erase important.txt"}""")]
    [InlineData("""{"command":"rd /s /q build"}""")]
    [InlineData("""{"command":"echo %COMSPEC%"}""")]
    [InlineData("""{"command":"d^el important.txt"}""")]
    // Bash / POSIX bypasses & wrappers
    [InlineData("""{"command":"bash -c 'rm -rf .'"}""")]
    [InlineData("""{"command":"sh ./deploy.sh"}""")]
    [InlineData("""{"command":"rm important.txt"}""")]
    [InlineData("""{"command":"chmod +x deploy.sh"}""")]
    [InlineData("""{"command":"find . -exec rm {} +"}""")]
    [InlineData("""{"command":"xargs rm"}""")]
    [InlineData("""{"command":"env rm important.txt"}""")]
    [InlineData("""{"command":"sudo ls"}""")]
    [InlineData("""{"command":"echo $(rm -rf .)"}""")]
    // Interpreters & direct script/path execution
    [InlineData("""{"command":"python -c \"import shutil; shutil.rmtree('.')\""}""")]
    [InlineData("""{"command":"python3 script.py"}""")]
    [InlineData("""{"command":"node -e \"require('fs').rmSync('.')\""}""")]
    [InlineData("""{"command":"perl -e \"unlink 'a'\""}""")]
    [InlineData("""{"command":"./script.ps1"}""")]
    [InlineData("""{"command":".\\build.bat"}""")]
    [InlineData("""{"command":"C:\\temp\\tool.exe"}""")]
    // Chaining, piping, redirection, & multiline injection
    [InlineData("""{"command":"dotnet test; del important.txt"}""")]
    [InlineData("""{"command":"dotnet test && rm -rf ."}""")]
    [InlineData("""{"command":"git status || whoami"}""")]
    [InlineData("""{"command":"git status | sh"}""")]
    [InlineData("""{"command":"echo hacked > Program.cs"}""")]
    [InlineData("{\"command\":\"dotnet test\\nrm -rf .\"}")]
    // Argument injection & mutating subcommands on allowlisted binaries
    [InlineData("""{"command":"git -c alias.status=!evil status"}""")]
    [InlineData("""{"command":"git -c core.fsmonitor=evil status"}""")]
    [InlineData("""{"command":"git diff --ext-diff"}""")]
    [InlineData("""{"command":"git branch -D main"}""")]
    [InlineData("""{"command":"git branch new-feature"}""")]
    [InlineData("""{"command":"git push origin main"}""")]
    [InlineData("""{"command":"git tag v1.0.0"}""")]
    [InlineData("""{"command":"git remote add evil https://evil.test/repo.git"}""")]
    [InlineData("""{"command":"git stash drop"}""")]
    [InlineData("""{"command":"rg --pre=evil TODO src"}""")]
    [InlineData("""{"command":"dotnet build -p:PreBuildEvent=evil"}""")]
    [InlineData("""{"command":"dotnet build @evil.rsp"}""")]
    [InlineData("""{"command":"dotnet run"}""")]
    [InlineData("""{"command":"sort -o overwrite.txt input.txt"}""")]
    [InlineData("""{"command":"go test -exec evil ./..."}""")]
    [InlineData("""{"command":"npm install evil-pkg"}""")]
    [InlineData("""{"command":"npm run postinstall"}""")]
    // Fail-closed pada input kosong, malformed, atau tidak memiliki field command
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{invalid-json")]
    [InlineData("""{"foo":"dotnet test"}""")]
    [InlineData("""{"command":123}""")]
    [InlineData("""{"command":"\"dotnet\" test"}""")]
    public void PermissionPolicy_FailsClosedOnBypassUnknownOrMutatingCommands(string? rawArgs)
    {
        var risk = PermissionPolicy.Classify("run_command", rawArgs);

        Assert.Equal(ToolRiskLevel.ShellSensitive, risk);
        Assert.True(PermissionPolicy.RequiresApproval(PermissionMode.Auto, risk));
        Assert.False(PermissionPolicy.CanUseSessionApproval(risk));
    }

    [Theory]
    [InlineData("""{"command":"dotnet test"}""")]
    [InlineData("""{"command":"dotnet build KryonDesk.slnx --no-restore -c Release"}""")]
    [InlineData("""{"command":"dotnet --version"}""")]
    [InlineData("""{"command":"git status"}""")]
    [InlineData("""{"command":"git --no-pager diff --stat"}""")]
    [InlineData("""{"command":"git log -n 10 --oneline"}""")]
    [InlineData("""{"command":"git branch --list"}""")]
    [InlineData("""{"command":"git remote -v"}""")]
    [InlineData("""{"command":"git stash list"}""")]
    [InlineData("""{"command":"ls -la"}""")]
    [InlineData("""{"command":"rg TODO src"}""")]
    [InlineData("""{"command":"Get-ChildItem src"}""")]
    [InlineData("""{"command":"node --version"}""")]
    [InlineData("""{"command":"python --version"}""")]
    [InlineData("""{"command":"cargo check"}""")]
    [InlineData("""{"command":"go test ./..."}""")]
    [InlineData("""{"command":"tsc --noEmit"}""")]
    public void PermissionPolicy_AllowsStrictlySafeSingleCommands(string rawArgs)
    {
        var risk = PermissionPolicy.Classify("run_command", rawArgs);

        Assert.Equal(ToolRiskLevel.ShellSafe, risk);
        Assert.False(PermissionPolicy.RequiresApproval(PermissionMode.Auto, risk));
        Assert.True(PermissionPolicy.RequiresApproval(PermissionMode.RequestReview, risk));
    }

    [Fact]
    public async Task ResilientHttpHandler_DoesNotRetryPostOnTransportFailureByDefault()
    {
        var inner = new DelegateHandler((_, _) => throw new HttpRequestException("Connection reset by peer"));
        using var handler = new ResilientHttpHandler(inner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var client = new HttpClient(handler);

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://example.test/v1/issues")
        {
            Content = new StringContent("{\"title\":\"bug\"}", Encoding.UTF8, "application/json")
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(req));
        Assert.Equal(1, inner.CallCount);
    }

    [Theory]
    [InlineData("POST", HttpStatusCode.TooManyRequests)]
    [InlineData("POST", HttpStatusCode.ServiceUnavailable)]
    [InlineData("POST", HttpStatusCode.BadGateway)]
    [InlineData("PUT", HttpStatusCode.ServiceUnavailable)]
    [InlineData("PATCH", HttpStatusCode.ServiceUnavailable)]
    [InlineData("DELETE", HttpStatusCode.ServiceUnavailable)]
    public async Task ResilientHttpHandler_DoesNotRetryNonIdempotentMethodsByDefault(string methodName, HttpStatusCode status)
    {
        var inner = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        using var handler = new ResilientHttpHandler(inner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var client = new HttpClient(handler);

        using var req = new HttpRequestMessage(new HttpMethod(methodName), "https://example.test/resource")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };

        using var resp = await client.SendAsync(req);
        Assert.Equal(status, resp.StatusCode);
        Assert.Equal(1, inner.CallCount);
    }

    [Fact]
    public async Task ResilientHttpHandler_OptInPostRetriesPreExecutionCodesOnly_NotTransportOr502()
    {
        // Kegagalan transport (HttpRequestException) tetap tidak di-retry pada POST walau AllowRetryKey=true
        var transportInner = new DelegateHandler((_, _) => throw new HttpRequestException("Socket closed"));
        using var transportHandler = new ResilientHttpHandler(transportInner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var transportClient = new HttpClient(transportHandler);

        using var transportReq = new HttpRequestMessage(HttpMethod.Post, "https://example.test/v1/chat")
        {
            Content = new StringContent("{\"prompt\":\"hi\"}", Encoding.UTF8, "application/json")
        };
        transportReq.Options.Set(ResilientHttpHandler.AllowRetryKey, true);

        await Assert.ThrowsAsync<HttpRequestException>(() => transportClient.SendAsync(transportReq));
        Assert.Equal(1, transportInner.CallCount);

        // Status ambigu 502 BadGateway juga tidak di-retry pada POST opt-in tanpa AllowTransportRetryKey
        var badGwInner = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        using var badGwHandler = new ResilientHttpHandler(badGwInner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var badGwClient = new HttpClient(badGwHandler);

        using var badGwReq = new HttpRequestMessage(HttpMethod.Post, "https://example.test/v1/chat")
        {
            Content = new StringContent("{\"prompt\":\"hi\"}", Encoding.UTF8, "application/json")
        };
        badGwReq.Options.Set(ResilientHttpHandler.AllowRetryKey, true);

        using var badGwResp = await badGwClient.SendAsync(badGwReq);
        Assert.Equal(HttpStatusCode.BadGateway, badGwResp.StatusCode);
        Assert.Equal(1, badGwInner.CallCount);
    }

    [Fact]
    public async Task ResilientHttpHandler_RetriesSafeGetOnTransportFailureAndRespectsExplicitOptOut()
    {
        var inner = new DelegateHandler((_, count) =>
        {
            if (count == 1)
            {
                throw new HttpRequestException("Transient DNS failure");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var handler = new ResilientHttpHandler(inner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var client = new HttpClient(handler);

        using var okResp = await client.GetAsync("https://example.test/models");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.Equal(2, inner.CallCount);

        // Opt-out eksplisit pada GET juga tetap dihormati
        var optOutInner = new DelegateHandler((_, _) => throw new HttpRequestException("Fail immediately"));
        using var optOutHandler = new ResilientHttpHandler(optOutInner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var optOutClient = new HttpClient(optOutHandler);

        using var noRetryGet = new HttpRequestMessage(HttpMethod.Get, "https://example.test/models");
        noRetryGet.Options.Set(ResilientHttpHandler.AllowRetryKey, false);

        await Assert.ThrowsAsync<HttpRequestException>(() => optOutClient.SendAsync(noRetryGet));
        Assert.Equal(1, optOutInner.CallCount);
    }

    [Fact]
    public async Task ResilientHttpHandler_ExplicitFullOptInOnIdempotentPostRetriesTransportFailureWithBodyIntact()
    {
        var seenBodies = new List<string>();
        var inner = new DelegateHandler(async (req, count) =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            seenBodies.Add(body);
            if (count == 1)
            {
                throw new HttpRequestException("Transient reset");
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var handler = new ResilientHttpHandler(inner, maxRetryAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(5));
        using var client = new HttpClient(handler);

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://example.test/mcp")
        {
            Content = new StringContent("{\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
        };
        req.Options.Set(ResilientHttpHandler.AllowRetryKey, true);
        req.Options.Set(ResilientHttpHandler.AllowTransportRetryKey, true);

        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, inner.CallCount);
        Assert.All(seenBodies, b => Assert.Equal("{\"method\":\"tools/list\"}", b));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return fn(request, CallCount);
        }
    }
}
