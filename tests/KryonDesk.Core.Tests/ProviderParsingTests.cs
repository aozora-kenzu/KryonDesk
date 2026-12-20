using System.Text;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ProviderParsingTests
{
    [Fact]
    public void OpenAi_ParseSseChunk_ExtractsTextReasoningAndToolCalls()
    {
        var tools = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        TokenUsage? usage = null;

        var e1 = OpenAiCompatibleClient.ParseSseChunk(
            """{"choices":[{"delta":{"reasoning_content":"Thinking..."}}]}""",
            tools, ref usage);
        Assert.Single(e1);
        Assert.Equal(AiStreamEventKind.ReasoningDelta, e1[0].Kind);
        Assert.Equal("Thinking...", e1[0].Text);

        var e2 = OpenAiCompatibleClient.ParseSseChunk(
            """{"choices":[{"delta":{"content":"Hello"}}]}""",
            tools, ref usage);
        Assert.Single(e2);
        Assert.Equal(AiStreamEventKind.TextDelta, e2[0].Kind);

        OpenAiCompatibleClient.ParseSseChunk(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"read_file","arguments":"{\"path\":\"a"}}]}}]}""",
            tools, ref usage);
        OpenAiCompatibleClient.ParseSseChunk(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":".cs\"}"}}]}}]}""",
            tools, ref usage);

        Assert.Equal("call_1", tools[0].Id);
        Assert.Equal("read_file", tools[0].Name);
        Assert.Equal("{\"path\":\"a.cs\"}", tools[0].Args.ToString());

        OpenAiCompatibleClient.ParseSseChunk(
            """{"usage":{"prompt_tokens":120,"completion_tokens":45,"completion_tokens_details":{"reasoning_tokens":10}}}""",
            tools, ref usage);
        Assert.NotNull(usage);
        Assert.Equal(120, usage!.InputTokens);
        Assert.Equal(45, usage.OutputTokens);
        Assert.Equal(10, usage.ReasoningTokens);
    }

    [Fact]
    public void OpenAi_ParseModelsResponse_HandlesArrayAndDataWrapper()
    {
        var provider = new ProviderConfig { Id = "openrouter", Name = "OpenRouter", Kind = ProviderKind.OpenRouter };
        const string wrapped = """{"data":[{"id":"openai/gpt-4.1","name":"GPT-4.1","context_length":1000000,"pricing":{"prompt":"0.000002","completion":"0.000008"}}]}""";
        var models = OpenAiCompatibleClient.ParseModelsResponse(wrapped, provider);
        Assert.Single(models);
        Assert.Equal("openai/gpt-4.1", models[0].Id);
        Assert.Equal(1_000_000, models[0].ContextWindow);
        Assert.Equal(2.0, models[0].InputPricePerMillion, precision: 4);
        Assert.Equal(8.0, models[0].OutputPricePerMillion, precision: 4);

        const string bareArray = """[{"id":"openai/gpt-4.1-mini","name":"GPT-4.1 Mini"}]""";
        var ghModels = OpenAiCompatibleClient.ParseModelsResponse(bareArray, provider);
        Assert.Single(ghModels);
        Assert.Equal("openai/gpt-4.1-mini", ghModels[0].Id);
    }

    [Fact]
    public void Anthropic_ParseSseEvent_HandlesTextThinkingToolUseAndUsage()
    {
        var active = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
        var usage = new TokenUsage();

        AnthropicClient.ParseSseEvent("message_start",
            """{"type":"message_start","message":{"usage":{"input_tokens":200}}}""", active, usage);
        Assert.Equal(200, usage.InputTokens);

        var thinkEvt = AnthropicClient.ParseSseEvent("content_block_delta",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Step 1"}}""", active, usage);
        Assert.Equal(AiStreamEventKind.ReasoningDelta, thinkEvt[0].Kind);

        var textEvt = AnthropicClient.ParseSseEvent("content_block_delta",
            """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Hi"}}""", active, usage);
        Assert.Equal(AiStreamEventKind.TextDelta, textEvt[0].Kind);

        AnthropicClient.ParseSseEvent("content_block_start",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"git_status"}}""", active, usage);
        AnthropicClient.ParseSseEvent("content_block_delta",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{}"}}""", active, usage);
        var doneTool = AnthropicClient.ParseSseEvent("content_block_stop",
            """{"type":"content_block_stop","index":2}""", active, usage);
        Assert.Single(doneTool);
        Assert.Equal(AiStreamEventKind.ToolCallCompleted, doneTool[0].Kind);
        Assert.Equal("git_status", doneTool[0].ToolCall!.Name);

        AnthropicClient.ParseSseEvent("message_delta",
            """{"type":"message_delta","usage":{"output_tokens":75}}""", active, usage);
        Assert.Equal(75, usage.OutputTokens);
    }

    [Fact]
    public void Gemini_ParseSseChunk_HandlesThoughtTextFunctionCallAndUsage()
    {
        TokenUsage? usage = null;
        const string json = """
            {
              "candidates":[{
                "content":{
                  "parts":[
                    {"text":"Analyzing...","thought":true},
                    {"text":"Done."},
                    {"functionCall":{"name":"list_directory","args":{"path":"src"}}}
                  ]
                }
              }],
              "usageMetadata":{"promptTokenCount":50,"candidatesTokenCount":20,"thoughtsTokenCount":12}
            }
            """;

        var events = GeminiClient.ParseSseChunk(json, ref usage);
        Assert.Equal(3, events.Count);
        Assert.Equal(AiStreamEventKind.ReasoningDelta, events[0].Kind);
        Assert.Equal(AiStreamEventKind.TextDelta, events[1].Kind);
        Assert.Equal(AiStreamEventKind.ToolCallCompleted, events[2].Kind);
        Assert.Equal("list_directory", events[2].ToolCall!.Name);
        Assert.NotNull(usage);
        Assert.Equal(50, usage!.InputTokens);
        Assert.Equal(20, usage.OutputTokens);
        Assert.Equal(12, usage.ReasoningTokens);
    }

    [Fact]
    public void ProviderRouter_EstimateCost_ComputesExpectedUsd()
    {
        var model = new ModelDescriptor { InputPricePerMillion = 2.0, OutputPricePerMillion = 8.0 };
        var usage = new TokenUsage { InputTokens = 500_000, OutputTokens = 250_000 };
        var cost = ProviderRouter.EstimateCost(model, usage);
        Assert.Equal(3.0, cost, precision: 6);
    }
}
