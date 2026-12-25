using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ProviderResolutionAndLayoutTests
{
    [Fact]
    public void ResolveForConversation_DisabledProviderFallsBackToEnabledProviderAndMatchingModel()
    {
        var providers = new[]
        {
            new ProviderConfig { Id = "openai", Name = "OpenAI", Kind = ProviderKind.OpenAI, Enabled = false },
            new ProviderConfig { Id = "openrouter", Name = "OpenRouter", Kind = ProviderKind.OpenRouter, Enabled = true }
        };
        var availableModels = new[]
        {
            new ModelDescriptor { Id = "gpt-4.1", ProviderId = "openrouter", ProviderName = "OpenRouter" },
            new ModelDescriptor { Id = "claude-sonnet-4", ProviderId = "openrouter", ProviderName = "OpenRouter" }
        };

        var resolved = ConversationProviderResolver.ResolveForConversation(
            recordProviderId: "openai",
            recordModelId: "gpt-4.1",
            providers,
            availableModels,
            defaultProviderId: "openrouter",
            defaultModelId: "claude-sonnet-4");

        Assert.True(resolved.FellBackFromDisabledOrMissing);
        Assert.Equal("openrouter", resolved.Provider?.Id);
        Assert.Equal("openrouter", resolved.Model?.ProviderId);
        Assert.Equal("claude-sonnet-4", resolved.Model?.Id);
    }

    [Fact]
    public void ResolveForConversation_NeverCrossPairsDuplicateModelIdWithWrongProvider()
    {
        var providers = new[]
        {
            new ProviderConfig { Id = "prov-a", Name = "A", Kind = ProviderKind.OpenAI, Enabled = true },
            new ProviderConfig { Id = "prov-b", Name = "B", Kind = ProviderKind.OpenRouter, Enabled = true }
        };
        var availableModels = new[]
        {
            new ModelDescriptor { Id = "shared-model", ProviderId = "prov-b", ProviderName = "B" },
            new ModelDescriptor { Id = "model-a-only", ProviderId = "prov-a", ProviderName = "A" }
        };

        var resolved = ConversationProviderResolver.ResolveForConversation(
            recordProviderId: "prov-a",
            recordModelId: "shared-model",
            providers,
            availableModels);

        Assert.Equal("prov-a", resolved.Provider?.Id);
        Assert.Equal("model-a-only", resolved.Model?.Id);
        Assert.Equal("prov-a", resolved.Model?.ProviderId);
    }

    [Fact]
    public void ResolveForConversation_ReturnsNullWhenNoEnabledProvidersExist()
    {
        var providers = new[]
        {
            new ProviderConfig { Id = "openai", Name = "OpenAI", Kind = ProviderKind.OpenAI, Enabled = false }
        };

        var resolved = ConversationProviderResolver.ResolveForConversation("openai", "gpt-4.1", providers, []);

        Assert.Null(resolved.Provider);
        Assert.Null(resolved.Model);
        Assert.True(resolved.FellBackFromDisabledOrMissing);
    }

    [Fact]
    public void IsValidActivePair_RejectsDisabledOrMismatchedPair()
    {
        var enabled = new ProviderConfig { Id = "a", Enabled = true };
        var disabled = new ProviderConfig { Id = "b", Enabled = false };
        var providers = new[] { enabled, disabled };

        Assert.True(ConversationProviderResolver.IsValidActivePair(enabled, new ModelDescriptor { Id = "m1", ProviderId = "a" }, providers));
        Assert.False(ConversationProviderResolver.IsValidActivePair(disabled, new ModelDescriptor { Id = "m2", ProviderId = "b" }, providers));
        Assert.False(ConversationProviderResolver.IsValidActivePair(enabled, new ModelDescriptor { Id = "m2", ProviderId = "b" }, providers));
    }

    [Fact]
    public void ClampPanelWidths_PreservesCenterSpaceAtMinimumWindowWidth()
    {
        var (side, right) = WorkspaceLayoutClamper.ClampPanelWidths(
            windowWidth: 920,
            sidebarVisible: true,
            sidebarWidth: 260,
            rightPanelVisible: true,
            rightPanelWidth: 420);

        Assert.True(side >= WorkspaceLayoutClamper.MinSidebarWidth);
        Assert.True(right >= WorkspaceLayoutClamper.MinRightPanelWidth);
        var centerRemaining = 920 - side - right - (WorkspaceLayoutClamper.ResizeHandleWidth * 2);
        Assert.True(centerRemaining >= WorkspaceLayoutClamper.MinCenterWorkspaceWidth - 10);

        var (wideSide, wideRight) = WorkspaceLayoutClamper.ClampPanelWidths(
            windowWidth: 1360,
            sidebarVisible: true,
            sidebarWidth: 260,
            rightPanelVisible: true,
            rightPanelWidth: 420);
        Assert.Equal(260, wideSide);
        Assert.Equal(420, wideRight);
    }
}
