using KryonDesk.Core.Agent;
using KryonDesk.Core.Models;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class RemoteSftpBrowserTests
{
    [Theory]
    [InlineData("/srv/app", "src", "/srv/app/src")]
    [InlineData("/srv/app/", "Program.cs", "/srv/app/Program.cs")]
    [InlineData("/", "etc", "/etc")]
    public void CombineRemotePosixPath_JoinsValidNames(string baseDir, string child, string expected)
    {
        Assert.Equal(expected, SshSessionPool.CombineRemotePosixPath(baseDir, child));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    public void CombineRemotePosixPath_RejectsTraversalOrSeparators(string child)
    {
        Assert.Throws<ArgumentException>(() => SshSessionPool.CombineRemotePosixPath("/srv/app", child));
    }

    [Fact]
    public void GetRemoteParentPath_RespectsBaseRootBoundary()
    {
        Assert.Equal("/srv/app/src", SshSessionPool.GetRemoteParentPath("/srv/app", "/srv/app/src/Models"));
        Assert.Equal("/srv/app", SshSessionPool.GetRemoteParentPath("/srv/app", "/srv/app/src"));
        Assert.Null(SshSessionPool.GetRemoteParentPath("/srv/app", "/srv/app"));
        Assert.Null(SshSessionPool.GetRemoteParentPath("/srv/app", "/srv"));
        Assert.Null(SshSessionPool.GetRemoteParentPath("/", "/"));
        Assert.Equal("/", SshSessionPool.GetRemoteParentPath("/", "/var"));
    }

    [Fact]
    public void LocalFilePreviewHelper_BinaryAndRemoteBreadcrumbHelpersWork()
    {
        Assert.True(LocalFilePreviewHelper.IsBinaryBytes([0x41, 0x00, 0x42]));
        Assert.False(LocalFilePreviewHelper.IsBinaryBytes("hello world\n"u8));

        var status = LocalFilePreviewHelper.FormatPreviewStatus("a\nb\nc", 120, false, "SSH (prod)");
        Assert.Equal("SSH (prod) · 3 lines · 120 B", status);

        var truncatedStatus = LocalFilePreviewHelper.FormatPreviewStatus("a", 4_000_000, true, "SSH (prod)");
        Assert.Contains("truncated", truncatedStatus, StringComparison.OrdinalIgnoreCase);

        var crumb = LocalFilePreviewHelper.FormatRemoteBreadcrumb("/srv/app/src/Core/Program.cs", "/srv/app", "prod-vps");
        Assert.Equal("prod-vps › src › Core › Program.cs", crumb);
    }

    [Fact]
    public async Task SshSessionPool_PreviewAndList_RejectPathTraversalBeforeNetwork()
    {
        using var pool = new SshSessionPool();
        var host = new SshHostConfig
        {
            Name = "prod",
            Host = "127.0.0.1",
            Username = "user",
            DefaultRemotePath = "/srv/app"
        };

        var listRes = await pool.TryListDirectoryEntriesAsync(host, "/srv/app/../../etc");
        Assert.True(listRes.Handled);
        Assert.NotEmpty(listRes.Error);
        Assert.Empty(listRes.Entries);

        var readRes = await pool.TryReadFilePreviewAsync(host, "/etc/passwd");
        Assert.True(readRes.Handled);
        Assert.False(readRes.Exists);
        Assert.NotEmpty(readRes.Error);
    }
}
