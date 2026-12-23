using KryonDesk.Core.Models;

namespace KryonDesk.Core.Providers;

// Deteksi otomatis level Thinking Effort yang didukung tiap model berdasarkan metadata API dan pola ID model
public static class ModelEffortDetector
{
    public static string GetDisplayLabel(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "Low",
        ThinkingEffort.Medium => "Medium",
        ThinkingEffort.High => "High",
        ThinkingEffort.ExtraHigh => "Extra High",
        ThinkingEffort.Max => "Max",
        _ => "Standard"
    };

    public static string GetSubtitle(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "Faster responses, light reasoning",
        ThinkingEffort.Medium => "Balanced speed and depth",
        ThinkingEffort.High => "Deep reasoning for complex tasks",
        ThinkingEffort.ExtraHigh => "Extended reasoning budget",
        ThinkingEffort.Max => "Maximum thinking depth",
        _ => "Single default mode"
    };

    public static void Apply(ModelDescriptor model)
    {
        var id = (model.Id ?? string.Empty).ToLowerInvariant();
        var name = (model.DisplayName ?? string.Empty).ToLowerInvariant();

        // Prioritas 1A: opsi thought_level dari handshake `agy acp` yang sudah terisi eksplisit
        if (model.SupportedParameters.Any(p => p.Equals("thought_level", StringComparison.OrdinalIgnoreCase)) &&
            model.SupportedEfforts.Count > 0)
        {
            model.SupportsReasoning = model.SupportedEfforts.Any(e => e != ThinkingEffort.Standard);
            return;
        }

        // Prioritas 1B: metadata asli dari API provider (mis. supported_parameters OpenRouter)
        if (model.SupportedParameters.Count > 0)
        {
            var hasReasoningParam = model.SupportedParameters.Any(p =>
                p.Equals("reasoning", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("include_reasoning", StringComparison.OrdinalIgnoreCase));

            if (hasReasoningParam)
            {
                model.SupportsReasoning = true;
                model.SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
                model.EffortDetectionNote = "Detected via provider API metadata (reasoning parameter).";
                return;
            }

            model.SupportsReasoning = false;
            model.SupportedEfforts = [ThinkingEffort.Standard];
            model.EffortDetectionNote = "Standard mode (provider metadata reports no reasoning levels).";
            return;
        }

        // Prioritas 2: deteksi berdasarkan jenis provider dan pola nama/ID model
        switch (model.ProviderKind)
        {
            case ProviderKind.Anthropic:
                if (ContainsAny(id, "sonnet-4", "opus-4", "claude-4", "3-7", "3.7") || ContainsAny(name, "thinking", "sonnet 4", "opus 4"))
                {
                    model.SupportsReasoning = true;
                    model.SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
                    model.EffortDetectionNote = "Detected Anthropic extended thinking model (budget_tokens).";
                }
                else
                {
                    SetStandard(model, "Standard Anthropic model (no extended thinking levels).");
                }
                return;

            case ProviderKind.Gemini:
                if (ContainsAny(id, "2.5-pro", "2.5-flash", "gemini-3", "thinking") || ContainsAny(name, "2.5 pro", "2.5 flash", "thinking"))
                {
                    model.SupportsReasoning = true;
                    model.SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
                    model.EffortDetectionNote = "Detected Gemini thinking model (thinkingConfig budget).";
                }
                else
                {
                    SetStandard(model, "Standard Gemini model (single default mode).");
                }
                return;

            case ProviderKind.GitHubModels:
                if (string.IsNullOrWhiteSpace(id) || id.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    SetStandard(model, "Auto mode — GitHub Copilot CLI selects the best available model for your plan.");
                    return;
                }
                goto default;

            case ProviderKind.AntigravityCli:
                if (string.IsNullOrWhiteSpace(id) || id.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    SetStandard(model, "Auto mode — Antigravity CLI selects the best available model for your account.");
                    return;
                }
                if (id.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
                {
                    SetStandard(model, "Orchestrator automatically manages its own thinking budget (no separate thought_level option in agy acp).");
                    return;
                }
                if (ContainsAny(id, "gemini-2.5", "gemini-3", "gemini-4", "gemini-helium", "claude-sonnet-4", "claude-opus-4", "claude-4", "claude-5", "gpt-5", "o3", "o4", "thinking", "reason"))
                {
                    model.SupportsReasoning = true;
                    model.SupportedEfforts =
                    [
                        ThinkingEffort.Standard,
                        ThinkingEffort.Low,
                        ThinkingEffort.Medium,
                        ThinkingEffort.High,
                        ThinkingEffort.ExtraHigh,
                        ThinkingEffort.Max
                    ];
                    model.EffortDetectionNote = "Supports Antigravity CLI thought_level (Low / Medium / High / Extra / Max).";
                    return;
                }
                SetStandard(model, "Standard model (single default mode).");
                return;

            default:
                if (ContainsAny(id, "o4", "o3-pro", "gpt-5", "claude-sonnet-4", "claude-opus-4", "gemini-2.5", "gemini-3"))
                {
                    model.SupportsReasoning = true;
                    model.SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh];
                    model.EffortDetectionNote = "Detected reasoning-capable model with extended effort levels.";
                }
                else if (ContainsAny(id, "o1", "o3", "deepseek-r1", "qwq", "reasoner", "thinking", "r1-"))
                {
                    model.SupportsReasoning = true;
                    model.SupportedEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High];
                    model.EffortDetectionNote = "Detected reasoning model (Low / Medium / High effort).";
                }
                else
                {
                    SetStandard(model, "Standard model (single default mode).");
                }
                return;
        }
    }

    public static ThinkingEffort ResolveEffort(ModelDescriptor model, ThinkingEffort preferred)
    {
        if (model.SupportedEfforts.Count == 0)
        {
            Apply(model);
        }

        if (model.SupportedEfforts.Contains(preferred))
        {
            return preferred;
        }

        if (model.SupportedEfforts.Contains(ThinkingEffort.Medium))
        {
            return ThinkingEffort.Medium;
        }

        return model.SupportedEfforts[0];
    }

    private static void SetStandard(ModelDescriptor model, string note)
    {
        model.SupportsReasoning = false;
        model.SupportedEfforts = [ThinkingEffort.Standard];
        model.EffortDetectionNote = note;
    }

    private static bool ContainsAny(string text, params string[] terms)
        => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}
