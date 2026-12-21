using KryonDesk.Core.Models;
using Microsoft.ML.Tokenizers;

namespace KryonDesk.Core.Providers;

// Penghitung token akurat berbasis Microsoft.ML.Tokenizers (o200k_base) dengan fallback aman
public static class TokenCounterService
{
    public const int TokensPerImageEstimate = 85;
    private const int MessageFramingOverhead = 4;

    private static readonly Lazy<Tokenizer?> TokenizerLazy = new(() =>
    {
        try
        {
            return TiktokenTokenizer.CreateForEncoding("o200k_base");
        }
        catch
        {
            return null;
        }
    });

    public static bool IsUsingAccurateTokenizer => TokenizerLazy.Value is not null;

    public static int CountTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var tokenizer = TokenizerLazy.Value;
        if (tokenizer is not null)
        {
            try
            {
                return tokenizer.CountTokens(text);
            }
            catch
            {
                // Fallback ke estimasi karakter bila input mengandung urutan tidak biasa
            }
        }

        return (text.Length + 3) / 4;
    }

    public static int CountConversationTokens(ConversationRecord? conversation, string? pendingPrompt = null)
    {
        var total = 0;
        if (conversation is not null)
        {
            foreach (var msg in conversation.Messages)
            {
                total += MessageFramingOverhead;
                total += CountTokens(msg.Content);
                total += CountTokens(msg.ReasoningContent);

                foreach (var att in msg.Attachments)
                {
                    if (att.Kind == AttachmentKind.Image)
                    {
                        total += TokensPerImageEstimate;
                    }
                    else if (!string.IsNullOrEmpty(att.ContentPreview))
                    {
                        total += CountTokens(att.ContentPreview);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(pendingPrompt))
        {
            total += MessageFramingOverhead + CountTokens(pendingPrompt);
        }

        return total;
    }
}
