using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Storage;

// Layanan ekspor percakapan ke format Markdown (.md) dan HTML mandiri (.html) bertema Antigravity Dark OLED
public static partial class ConversationExportService
{
    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();

    public static string BuildSuggestedFileName(ConversationRecord conversation, string extension)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var rawTitle = string.IsNullOrWhiteSpace(conversation.Title) ? "conversation" : conversation.Title.Trim();
        var sb = new StringBuilder(Math.Min(rawTitle.Length, 64));
        var prevDash = false;

        foreach (var ch in rawTitle)
        {
            if (char.IsWhiteSpace(ch) || Array.IndexOf(InvalidFileChars, ch) >= 0 || ch is '/' or '\\')
            {
                if (!prevDash && sb.Length > 0)
                {
                    sb.Append('-');
                    prevDash = true;
                }
                continue;
            }

            sb.Append(ch);
            prevDash = false;
            if (sb.Length >= 60)
            {
                break;
            }
        }

        var safeTitle = sb.ToString().Trim('-');
        if (string.IsNullOrWhiteSpace(safeTitle))
        {
            safeTitle = "conversation";
        }

        var ext = (extension ?? "md").Trim().TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = "md";
        }

        var datePart = conversation.UpdatedAt.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return $"{safeTitle}-{datePart}.{ext}";
    }

    public static string ExportToMarkdown(ConversationRecord conversation, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(conversation.Title) ? "Conversation" : conversation.Title.Trim();
        var totalTokens = conversation.Messages.Sum(m => (long)(m.Usage?.TotalTokens ?? 0));
        var totalCost = conversation.Messages.Sum(m => m.Usage?.EstimatedCostUsd ?? 0.0);

        sb.AppendLine($"# {title}");
        sb.AppendLine();
        sb.AppendLine("## Metadata");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(projectName))
        {
            sb.AppendLine($"- **Project:** {projectName}");
        }
        if (!string.IsNullOrWhiteSpace(conversation.GitBranch))
        {
            sb.AppendLine($"- **Branch:** `{conversation.GitBranch}`");
        }
        if (!string.IsNullOrWhiteSpace(conversation.ModelId))
        {
            sb.AppendLine($"- **Model:** `{conversation.ModelId}`");
        }
        sb.AppendLine($"- **Created:** {conversation.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Updated:** {conversation.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Messages:** {conversation.Messages.Count}");
        if (totalTokens > 0)
        {
            sb.AppendLine($"- **Total Tokens:** {totalTokens.ToString("N0", CultureInfo.InvariantCulture)}");
        }
        if (totalCost > 0)
        {
            sb.AppendLine($"- **Est. Cost (USD):** ${totalCost.ToString("0.0000", CultureInfo.InvariantCulture)}");
        }
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        foreach (var msg in conversation.Messages)
        {
            var isUser = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase);
            var heading = isUser
                ? "User"
                : string.IsNullOrWhiteSpace(msg.ModelDisplay)
                    ? "Assistant"
                    : $"Assistant — {msg.ModelDisplay}";

            sb.AppendLine($"## {heading}");

            var metaParts = new List<string>
            {
                msg.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            };
            if (!isUser && msg.DurationSeconds > 0)
            {
                metaParts.Add($"{msg.DurationSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s");
            }
            if (msg.Usage is { TotalTokens: > 0 } usage)
            {
                metaParts.Add($"{usage.TotalTokens.ToString("N0", CultureInfo.InvariantCulture)} tok");
                if (usage.EstimatedCostUsd > 0)
                {
                    metaParts.Add($"${usage.EstimatedCostUsd.ToString("0.0000", CultureInfo.InvariantCulture)}");
                }
            }
            sb.AppendLine($"*{string.Join(" · ", metaParts)}*");
            sb.AppendLine();

            if (isUser && msg.Attachments.Count > 0)
            {
                sb.AppendLine("**Attachments:**");
                foreach (var att in msg.Attachments)
                {
                    var label = string.IsNullOrWhiteSpace(att.Label) ? att.Path : att.Label;
                    sb.AppendLine($"- [{att.Kind}] `{label}`");
                }
                sb.AppendLine();
            }

            if (!isUser && !string.IsNullOrWhiteSpace(msg.ReasoningContent))
            {
                sb.AppendLine("<details>");
                sb.AppendLine("<summary>Thought process</summary>");
                sb.AppendLine();
                sb.AppendLine(msg.ReasoningContent.Trim());
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            if (!isUser && msg.PlanSteps.Count > 0)
            {
                sb.AppendLine("### Plan Steps");
                foreach (var step in msg.PlanSteps)
                {
                    var marker = step.Status switch
                    {
                        PlanStepStatus.Done => "[x]",
                        PlanStepStatus.Skipped => "[-]",
                        PlanStepStatus.Failed => "[!]",
                        _ => "[ ]"
                    };
                    sb.AppendLine($"- {marker} {step.Title}");
                }
                sb.AppendLine();
            }

            if (!isUser && msg.Steps.Count > 0)
            {
                sb.AppendLine("<details>");
                sb.AppendLine($"<summary>Activity ({msg.Steps.Count} steps)</summary>");
                sb.AppendLine();
                foreach (var step in msg.Steps)
                {
                    var duration = step.DurationMs > 0 ? $" ({step.DurationMs}ms)" : string.Empty;
                    sb.AppendLine($"- **{step.Kind}** · {step.Summary} — *{step.Status}*{duration}");
                }
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                sb.AppendLine(msg.Content.TrimEnd());
                sb.AppendLine();
            }

            if (!isUser && msg.FileDiffs.Count > 0)
            {
                sb.AppendLine("### Changed Files");
                foreach (var diff in msg.FileDiffs)
                {
                    var name = string.IsNullOrWhiteSpace(diff.RelativePath) ? diff.FullPath : diff.RelativePath;
                    sb.AppendLine($"- `{name}` (+{diff.AddedLines} / -{diff.RemovedLines})");
                }
                sb.AppendLine();
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string ExportToHtml(ConversationRecord conversation, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var title = string.IsNullOrWhiteSpace(conversation.Title) ? "Conversation" : conversation.Title.Trim();
        var totalTokens = conversation.Messages.Sum(m => (long)(m.Usage?.TotalTokens ?? 0));
        var totalCost = conversation.Messages.Sum(m => m.Usage?.EstimatedCostUsd ?? 0.0);

        var sb = new StringBuilder(4096);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\" />");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine($"<title>{Enc(title)} — KryonDesk Export</title>");
        sb.AppendLine("<style>");
        sb.AppendLine(":root { color-scheme: dark; }");
        sb.AppendLine("* { box-sizing: border-box; }");
        sb.AppendLine("body { margin: 0; padding: 32px 20px; background: #000000; color: #f3f4f6; font-family: 'Ioskeley Mono', 'JetBrains Mono', 'Cascadia Code', ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 13px; line-height: 1.65; }");
        sb.AppendLine(".container { max-width: 920px; margin: 0 auto; }");
        sb.AppendLine(".header { background: #141417; border: 1px solid #24242a; border-radius: 14px; padding: 20px 24px; margin-bottom: 20px; }");
        sb.AppendLine(".header h1 { margin: 0 0 10px 0; font-size: 20px; color: #f3f4f6; word-break: break-word; }");
        sb.AppendLine(".meta { display: flex; flex-wrap: wrap; gap: 8px 16px; color: #9a9aa6; font-size: 11.5px; }");
        sb.AppendLine(".meta strong { color: #d4d4d8; font-weight: 600; }");
        sb.AppendLine(".message { background: #141417; border: 1px solid #24242a; border-radius: 12px; padding: 16px 20px; margin-bottom: 14px; }");
        sb.AppendLine(".message.user { background: #11131a; border-color: #26314a; }");
        sb.AppendLine(".message-head { display: flex; justify-content: space-between; align-items: baseline; flex-wrap: wrap; gap: 8px; margin-bottom: 10px; padding-bottom: 8px; border-bottom: 1px solid #24242a; }");
        sb.AppendLine(".role { font-weight: 700; font-size: 12.5px; color: #60a5fa; }");
        sb.AppendLine(".message.user .role { color: #34d399; }");
        sb.AppendLine(".msg-meta { color: #666672; font-size: 11px; }");
        sb.AppendLine(".body p { margin: 0 0 10px 0; }");
        sb.AppendLine(".body h1, .body h2, .body h3 { margin: 14px 0 6px 0; color: #f3f4f6; }");
        sb.AppendLine(".body h1 { font-size: 17px; } .body h2 { font-size: 15px; } .body h3 { font-size: 13.5px; }");
        sb.AppendLine(".body ul, .body ol { margin: 6px 0 10px 0; padding-left: 22px; }");
        sb.AppendLine(".body li { margin: 2px 0; }");
        sb.AppendLine(".body blockquote { margin: 8px 0; padding: 6px 12px; border-left: 3px solid #3b82f6; background: #0e0e10; color: #c4c4cf; border-radius: 0 6px 6px 0; }");
        sb.AppendLine(".body code { background: #1e1e24; border: 1px solid #2f2f38; border-radius: 4px; padding: 1px 5px; font-size: 12px; color: #93c5fd; }");
        sb.AppendLine(".body pre { background: #0b0b0d; border: 1px solid #24242a; border-radius: 8px; padding: 12px 14px; overflow-x: auto; margin: 10px 0; }");
        sb.AppendLine(".body pre code { background: transparent; border: none; padding: 0; color: #e5e7eb; font-size: 12px; white-space: pre; }");
        sb.AppendLine(".code-lang { display: inline-block; font-size: 10px; color: #666672; text-transform: uppercase; margin-bottom: 4px; }");
        sb.AppendLine(".body a { color: #60a5fa; text-decoration: none; } .body a:hover { text-decoration: underline; }");
        sb.AppendLine("details { background: #0e0e10; border: 1px solid #24242a; border-radius: 8px; padding: 8px 12px; margin: 10px 0; }");
        sb.AppendLine("summary { cursor: pointer; color: #a78bfa; font-size: 12px; font-weight: 600; }");
        sb.AppendLine(".reasoning-body { margin-top: 8px; color: #c4c4cf; white-space: pre-wrap; font-size: 12px; }");
        sb.AppendLine(".plan-list, .step-list, .diff-list, .att-list { margin: 8px 0 4px 0; padding-left: 18px; font-size: 12px; }");
        sb.AppendLine(".plan-done { color: #34d399; } .plan-skip { color: #9a9aa6; } .plan-fail { color: #f87171; } .plan-pend { color: #d4d4d8; }");
        sb.AppendLine(".added { color: #34d399; } .removed { color: #f87171; }");
        sb.AppendLine(".footer { text-align: center; color: #666672; font-size: 11px; margin-top: 24px; }");
        sb.AppendLine("@media print { body { background: #ffffff; color: #111827; padding: 12px; } .header, .message, details { background: #ffffff; border-color: #d1d5db; color: #111827; } .body pre { background: #f3f4f6; border-color: #d1d5db; } .body pre code, .body code { color: #111827; } .role, .body a { color: #1d4ed8; } .meta, .msg-meta, .footer { color: #4b5563; } }");
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<div class=\"container\">");

        sb.AppendLine("<header class=\"header\">");
        sb.AppendLine($"<h1>{Enc(title)}</h1>");
        sb.AppendLine("<div class=\"meta\">");
        if (!string.IsNullOrWhiteSpace(projectName))
        {
            sb.AppendLine($"<span><strong>Project:</strong> {Enc(projectName)}</span>");
        }
        if (!string.IsNullOrWhiteSpace(conversation.GitBranch))
        {
            sb.AppendLine($"<span><strong>Branch:</strong> {Enc(conversation.GitBranch)}</span>");
        }
        if (!string.IsNullOrWhiteSpace(conversation.ModelId))
        {
            sb.AppendLine($"<span><strong>Model:</strong> {Enc(conversation.ModelId)}</span>");
        }
        sb.AppendLine($"<span><strong>Created:</strong> {Enc(conversation.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))}</span>");
        sb.AppendLine($"<span><strong>Messages:</strong> {conversation.Messages.Count}</span>");
        if (totalTokens > 0)
        {
            sb.AppendLine($"<span><strong>Tokens:</strong> {Enc(totalTokens.ToString("N0", CultureInfo.InvariantCulture))}</span>");
        }
        if (totalCost > 0)
        {
            sb.AppendLine($"<span><strong>Est. Cost:</strong> ${Enc(totalCost.ToString("0.0000", CultureInfo.InvariantCulture))}</span>");
        }
        sb.AppendLine("</div>");
        sb.AppendLine("</header>");

        foreach (var msg in conversation.Messages)
        {
            var isUser = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase);
            var roleClass = isUser ? "message user" : "message assistant";
            var roleLabel = isUser
                ? "User"
                : string.IsNullOrWhiteSpace(msg.ModelDisplay)
                    ? "Assistant"
                    : $"Assistant — {msg.ModelDisplay}";

            var metaParts = new List<string>
            {
                msg.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            };
            if (!isUser && msg.DurationSeconds > 0)
            {
                metaParts.Add($"{msg.DurationSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s");
            }
            if (msg.Usage is { TotalTokens: > 0 } usage)
            {
                metaParts.Add($"{usage.TotalTokens.ToString("N0", CultureInfo.InvariantCulture)} tok");
                if (usage.EstimatedCostUsd > 0)
                {
                    metaParts.Add($"${usage.EstimatedCostUsd.ToString("0.0000", CultureInfo.InvariantCulture)}");
                }
            }

            sb.AppendLine($"<section class=\"{roleClass}\">");
            sb.AppendLine("<div class=\"message-head\">");
            sb.AppendLine($"<span class=\"role\">{Enc(roleLabel)}</span>");
            sb.AppendLine($"<span class=\"msg-meta\">{Enc(string.Join(" · ", metaParts))}</span>");
            sb.AppendLine("</div>");

            if (isUser && msg.Attachments.Count > 0)
            {
                sb.AppendLine("<details open><summary>Attachments</summary><ul class=\"att-list\">");
                foreach (var att in msg.Attachments)
                {
                    var label = string.IsNullOrWhiteSpace(att.Label) ? att.Path : att.Label;
                    sb.AppendLine($"<li><strong>{Enc(att.Kind.ToString())}</strong>: {Enc(label)}</li>");
                }
                sb.AppendLine("</ul></details>");
            }

            if (!isUser && !string.IsNullOrWhiteSpace(msg.ReasoningContent))
            {
                sb.AppendLine("<details><summary>Thought process</summary>");
                sb.AppendLine($"<div class=\"reasoning-body\">{Enc(msg.ReasoningContent.Trim())}</div>");
                sb.AppendLine("</details>");
            }

            if (!isUser && msg.PlanSteps.Count > 0)
            {
                sb.AppendLine("<details open><summary>Task Plan</summary><ul class=\"plan-list\">");
                foreach (var step in msg.PlanSteps)
                {
                    var (cls, mark) = step.Status switch
                    {
                        PlanStepStatus.Done => ("plan-done", "[x]"),
                        PlanStepStatus.Skipped => ("plan-skip", "[-]"),
                        PlanStepStatus.Failed => ("plan-fail", "[!]"),
                        _ => ("plan-pend", "[ ]")
                    };
                    sb.AppendLine($"<li class=\"{cls}\">{mark} {Enc(step.Title)}</li>");
                }
                sb.AppendLine("</ul></details>");
            }

            if (!isUser && msg.Steps.Count > 0)
            {
                sb.AppendLine($"<details><summary>Activity ({msg.Steps.Count} steps)</summary><ul class=\"step-list\">");
                foreach (var step in msg.Steps)
                {
                    var duration = step.DurationMs > 0 ? $" ({step.DurationMs}ms)" : string.Empty;
                    sb.AppendLine($"<li><strong>{Enc(step.Kind.ToString())}</strong> · {Enc(step.Summary)} — <em>{Enc(step.Status.ToString())}</em>{Enc(duration)}</li>");
                }
                sb.AppendLine("</ul></details>");
            }

            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                sb.AppendLine("<div class=\"body\">");
                sb.AppendLine(RenderSafeMarkdownToHtml(msg.Content));
                sb.AppendLine("</div>");
            }

            if (!isUser && msg.FileDiffs.Count > 0)
            {
                sb.AppendLine($"<details><summary>Changed Files ({msg.FileDiffs.Count})</summary><ul class=\"diff-list\">");
                foreach (var diff in msg.FileDiffs)
                {
                    var name = string.IsNullOrWhiteSpace(diff.RelativePath) ? diff.FullPath : diff.RelativePath;
                    sb.AppendLine($"<li><code>{Enc(name)}</code> <span class=\"added\">+{diff.AddedLines}</span> / <span class=\"removed\">-{diff.RemovedLines}</span></li>");
                }
                sb.AppendLine("</ul></details>");
            }

            sb.AppendLine("</section>");
        }

        sb.AppendLine($"<footer class=\"footer\">Exported from KryonDesk on {Enc(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}</footer>");
        sb.AppendLine("</div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    // Renderer Markdown aman yang selalu melakukan HTML encoding dan memblokir skema URL berbahaya (mis. javascript:)
    private static string RenderSafeMarkdownToHtml(string markdown)
    {
        var normalized = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length + 256);

        var inCodeBlock = false;
        var codeLang = string.Empty;
        var codeBuffer = new StringBuilder();
        var inUnorderedList = false;
        var inOrderedList = false;
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            sb.Append("<p>");
            sb.Append(string.Join("<br />", paragraph.Select(RenderInlineSafe)));
            sb.AppendLine("</p>");
            paragraph.Clear();
        }

        void CloseLists()
        {
            if (inUnorderedList)
            {
                sb.AppendLine("</ul>");
                inUnorderedList = false;
            }
            if (inOrderedList)
            {
                sb.AppendLine("</ol>");
                inOrderedList = false;
            }
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeBlock)
                {
                    FlushParagraph();
                    CloseLists();
                    inCodeBlock = true;
                    codeLang = trimmed[3..].Trim();
                    codeBuffer.Clear();
                }
                else
                {
                    sb.Append("<pre>");
                    if (!string.IsNullOrWhiteSpace(codeLang))
                    {
                        sb.Append($"<div class=\"code-lang\">{Enc(codeLang)}</div>");
                    }
                    sb.Append($"<code>{Enc(codeBuffer.ToString().TrimEnd('\n'))}</code></pre>");
                    sb.AppendLine();
                    inCodeBlock = false;
                    codeLang = string.Empty;
                    codeBuffer.Clear();
                }
                continue;
            }

            if (inCodeBlock)
            {
                codeBuffer.AppendLine(rawLine);
                continue;
            }

            if (string.IsNullOrWhiteSpace(rawLine))
            {
                FlushParagraph();
                CloseLists();
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseLists();
                sb.AppendLine($"<h3>{RenderInlineSafe(trimmed[4..])}</h3>");
                continue;
            }
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseLists();
                sb.AppendLine($"<h2>{RenderInlineSafe(trimmed[3..])}</h2>");
                continue;
            }
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseLists();
                sb.AppendLine($"<h1>{RenderInlineSafe(trimmed[2..])}</h1>");
                continue;
            }
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseLists();
                sb.AppendLine($"<blockquote>{RenderInlineSafe(trimmed[2..])}</blockquote>");
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                if (inOrderedList)
                {
                    sb.AppendLine("</ol>");
                    inOrderedList = false;
                }
                if (!inUnorderedList)
                {
                    sb.AppendLine("<ul>");
                    inUnorderedList = true;
                }
                sb.AppendLine($"<li>{RenderInlineSafe(trimmed[2..])}</li>");
                continue;
            }

            var orderedMatch = OrderedListRegex().Match(trimmed);
            if (orderedMatch.Success)
            {
                FlushParagraph();
                if (inUnorderedList)
                {
                    sb.AppendLine("</ul>");
                    inUnorderedList = false;
                }
                if (!inOrderedList)
                {
                    sb.AppendLine("<ol>");
                    inOrderedList = true;
                }
                sb.AppendLine($"<li>{RenderInlineSafe(orderedMatch.Groups[1].Value)}</li>");
                continue;
            }

            CloseLists();
            paragraph.Add(rawLine);
        }

        if (inCodeBlock)
        {
            sb.Append("<pre>");
            if (!string.IsNullOrWhiteSpace(codeLang))
            {
                sb.Append($"<div class=\"code-lang\">{Enc(codeLang)}</div>");
            }
            sb.Append($"<code>{Enc(codeBuffer.ToString().TrimEnd('\n'))}</code></pre>");
            sb.AppendLine();
        }
        FlushParagraph();
        CloseLists();

        return sb.ToString();
    }

    private static string RenderInlineSafe(string input)
    {
        var placeholders = new List<string>();
        string SavePlaceholder(string html)
        {
            var token = $"\x00PH{placeholders.Count}\x00";
            placeholders.Add(html);
            return token;
        }

        // 1. Amankan inline code lebih dulu agar karakter di dalamnya tidak diproses sebagai link/emphasis
        var working = InlineCodeRegex().Replace(input, m =>
            SavePlaceholder($"<code>{Enc(m.Groups[1].Value)}</code>"));

        // 2. Encode seluruh teks mentah agar tag HTML seperti <script> tidak pernah lolos
        working = Enc(working);

        // 3. Proses Markdown link dengan whitelist skema aman (http, https, mailto)
        working = MarkdownLinkRegex().Replace(working, m =>
        {
            var label = m.Groups[1].Value;
            var rawUrl = WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
            if (IsSafeLinkUrl(rawUrl))
            {
                return $"<a href=\"{Enc(rawUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">{label}</a>";
            }
            return label;
        });

        // 4. Tebal & miring
        working = BoldRegex().Replace(working, "<strong>$1</strong>");
        working = ItalicRegex().Replace(working, "<em>$1</em>");

        // 5. Kembalikan placeholder inline code
        for (var i = 0; i < placeholders.Count; i++)
        {
            working = working.Replace($"\x00PH{i}\x00", placeholders[i], StringComparison.Ordinal);
        }

        return working;
    }

    private static bool IsSafeLinkUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
               || uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
               || uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase);
    }

    private static string Enc(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    [GeneratedRegex(@"^\d+\.\s+(.*)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*\n]+)\*(?!\*)")]
    private static partial Regex ItalicRegex();
}
