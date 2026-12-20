using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ModelEffortTests
{
    [Fact]
    public void Detector_OpenRouterMetadata_DetectsReasoningAndStandard()
    {
        var reasoningModel = new ModelDescriptor
        {
            Id = "custom/mystery-r",
            DisplayName = "Mystery R",
            ProviderKind = ProviderKind.OpenRouter,
            SupportedParameters = ["tools", "reasoning"]
        };
        ModelEffortDetector.Apply(reasoningModel);
        Assert.True(reasoningModel.SupportsReasoning);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh], reasoningModel.SupportedEfforts);

        var standardModel = new ModelDescriptor
        {
            Id = "openai/gpt-4.1-mini",
            DisplayName = "GPT-4.1 Mini",
            ProviderKind = ProviderKind.OpenRouter,
            SupportedParameters = ["temperature", "tools"]
        };
        ModelEffortDetector.Apply(standardModel);
        Assert.False(standardModel.SupportsReasoning);
        Assert.Equal([ThinkingEffort.Standard], standardModel.SupportedEfforts);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, "o4-mini", true, 4)]
    [InlineData(ProviderKind.OpenAI, "o3", true, 3)]
    [InlineData(ProviderKind.OpenAI, "gpt-4.1", false, 1)]
    [InlineData(ProviderKind.Anthropic, "claude-sonnet-4-20250514", true, 4)]
    [InlineData(ProviderKind.Anthropic, "claude-3-5-haiku-20241022", false, 1)]
    [InlineData(ProviderKind.Gemini, "gemini-2.5-pro", true, 4)]
    [InlineData(ProviderKind.Gemini, "gemini-2.0-flash", false, 1)]
    public void Detector_AlwaysProvidesAtLeastOneEffort(ProviderKind kind, string id, bool expectedReasoning, int expectedCount)
    {
        var model = new ModelDescriptor { Id = id, DisplayName = id, ProviderKind = kind };
        ModelEffortDetector.Apply(model);
        Assert.Equal(expectedReasoning, model.SupportsReasoning);
        Assert.Equal(expectedCount, model.SupportedEfforts.Count);
        Assert.NotEmpty(model.EffortDetectionNote);
    }

    [Fact]
    public void ResolveEffort_FallsBackGracefully()
    {
        var standardModel = new ModelDescriptor { Id = "gpt-4.1", ProviderKind = ProviderKind.OpenAI };
        Assert.Equal(ThinkingEffort.Standard, ModelEffortDetector.ResolveEffort(standardModel, ThinkingEffort.High));

        var o3 = new ModelDescriptor { Id = "o3", ProviderKind = ProviderKind.OpenAI };
        Assert.Equal(ThinkingEffort.Medium, ModelEffortDetector.ResolveEffort(o3, ThinkingEffort.ExtraHigh));
        Assert.Equal(ThinkingEffort.High, ModelEffortDetector.ResolveEffort(o3, ThinkingEffort.High));
    }

    [Fact]
    public void OpenAiAndOpenRouter_BuildChatPayload_InjectsEffortAndOmitsStandard()
    {
        var reqStandard = new AiChatRequest { ModelId = "gpt-4.1", ThinkingEffort = ThinkingEffort.Standard };
        var stdPayload = OpenAiCompatibleClient.BuildChatPayload(reqStandard, ProviderKind.OpenAI);
        Assert.Null(stdPayload["reasoning_effort"]);
        Assert.Null(stdPayload["reasoning"]);

        var reqOpenAiHigh = new AiChatRequest { ModelId = "o4-mini", ThinkingEffort = ThinkingEffort.High };
        var oaiPayload = OpenAiCompatibleClient.BuildChatPayload(reqOpenAiHigh, ProviderKind.OpenAI);
        Assert.Equal("high", oaiPayload["reasoning_effort"]?.GetValue<string>());

        var reqOrMed = new AiChatRequest { ModelId = "anthropic/claude-sonnet-4", ThinkingEffort = ThinkingEffort.Medium };
        var orPayload = OpenAiCompatibleClient.BuildChatPayload(reqOrMed, ProviderKind.OpenRouter);
        Assert.Equal("medium", orPayload["reasoning"]?["effort"]?.GetValue<string>());

        var reqOrMax = new AiChatRequest { ModelId = "anthropic/claude-sonnet-4", ThinkingEffort = ThinkingEffort.ExtraHigh };
        var orMaxPayload = OpenAiCompatibleClient.BuildChatPayload(reqOrMax, ProviderKind.OpenRouter);
        Assert.Equal(32000, orMaxPayload["reasoning"]?["max_tokens"]?.GetValue<int>());
    }

    [Fact]
    public void Anthropic_BuildPayload_InjectsBudgetAndAdjustsMaxTokens()
    {
        var reqStd = new AiChatRequest { ModelId = "claude-3-5-haiku-20241022", MaxTokens = 4096, ThinkingEffort = ThinkingEffort.Standard };
        var stdPayload = AnthropicClient.BuildPayload(reqStd);
        Assert.Null(stdPayload["thinking"]);

        var reqExtra = new AiChatRequest { ModelId = "claude-sonnet-4-20250514", MaxTokens = 8192, ThinkingEffort = ThinkingEffort.ExtraHigh };
        var extraPayload = AnthropicClient.BuildPayload(reqExtra);
        Assert.Equal("enabled", extraPayload["thinking"]?["type"]?.GetValue<string>());
        Assert.Equal(32768, extraPayload["thinking"]?["budget_tokens"]?.GetValue<int>());
        Assert.True(extraPayload["max_tokens"]!.GetValue<int>() > 32768);
    }

    [Fact]
    public void Gemini_BuildPayload_InjectsThinkingConfigAndOmitsStandard()
    {
        var reqStd = new AiChatRequest { ModelId = "gemini-2.0-flash", ThinkingEffort = ThinkingEffort.Standard };
        var stdPayload = GeminiClient.BuildPayload(reqStd);
        Assert.Null(stdPayload["generationConfig"]?["thinkingConfig"]);

        var reqHigh = new AiChatRequest { ModelId = "gemini-2.5-pro", ThinkingEffort = ThinkingEffort.High };
        var highPayload = GeminiClient.BuildPayload(reqHigh);
        Assert.Equal(16384, highPayload["generationConfig"]?["thinkingConfig"]?["thinkingBudget"]?.GetValue<int>());
        Assert.True(highPayload["generationConfig"]?["thinkingConfig"]?["includeThoughts"]?.GetValue<bool>());
    }
}
