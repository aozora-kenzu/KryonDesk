using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace KryonDesk.App.Controls;

public sealed record HighlightToken(string Text, string? ColorHex, bool IsBold, bool IsItalic);

// Pewarna sintaks kode berbasis TextMateSharp + TextMateSharp.Grammars (tema gelap selaras Antigravity Dark OLED)
public static class CodeSyntaxHighlighter
{
    private const int MaxHighlightChars = 60_000;
    private const int MaxCacheEntries = 128;
    private const int MaxTokenizedLineLength = 4_000;
    private static readonly TimeSpan LineTokenizeTimeout = TimeSpan.FromMilliseconds(35);

    private readonly record struct HighlightCacheKey(string Extension, string Code);

    private static readonly object SyncLock = new();
    private static readonly object CacheLock = new();
    private static readonly ConcurrentDictionary<string, IBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, IGrammar?> GrammarCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<HighlightCacheKey, LinkedListNode<(HighlightCacheKey Key, List<List<HighlightToken>> Value)>> HighlightCache = new();
    private static readonly LinkedList<(HighlightCacheKey Key, List<List<HighlightToken>> Value)> HighlightLru = new();

    private static RegistryOptions? _options;
    private static Registry? _registry;
    private static Theme? _theme;
    private static bool _initFailed;

    private static readonly Dictionary<string, string> LanguageToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cs"] = ".cs",
        ["csharp"] = ".cs",
        ["c#"] = ".cs",
        ["dotnet"] = ".cs",
        ["ts"] = ".ts",
        ["typescript"] = ".ts",
        ["tsx"] = ".tsx",
        ["js"] = ".js",
        ["javascript"] = ".js",
        ["mjs"] = ".js",
        ["cjs"] = ".js",
        ["jsx"] = ".jsx",
        ["py"] = ".py",
        ["python"] = ".py",
        ["go"] = ".go",
        ["golang"] = ".go",
        ["rs"] = ".rs",
        ["rust"] = ".rs",
        ["php"] = ".php",
        ["json"] = ".json",
        ["jsonc"] = ".json",
        ["md"] = ".md",
        ["markdown"] = ".md",
        ["xml"] = ".xml",
        ["axaml"] = ".xml",
        ["xaml"] = ".xml",
        ["csproj"] = ".xml",
        ["svg"] = ".xml",
        ["html"] = ".html",
        ["htm"] = ".html",
        ["css"] = ".css",
        ["scss"] = ".scss",
        ["sass"] = ".scss",
        ["sql"] = ".sql",
        ["sh"] = ".sh",
        ["bash"] = ".sh",
        ["zsh"] = ".sh",
        ["shell"] = ".sh",
        ["ps1"] = ".ps1",
        ["pwsh"] = ".ps1",
        ["powershell"] = ".ps1",
        ["bat"] = ".bat",
        ["cmd"] = ".bat",
        ["yaml"] = ".yaml",
        ["yml"] = ".yaml",
        ["toml"] = ".toml",
        ["ini"] = ".ini",
        ["c"] = ".c",
        ["h"] = ".c",
        ["cpp"] = ".cpp",
        ["cc"] = ".cpp",
        ["cxx"] = ".cpp",
        ["hpp"] = ".cpp",
        ["java"] = ".java",
        ["kt"] = ".kt",
        ["kotlin"] = ".kt",
        ["rb"] = ".rb",
        ["ruby"] = ".rb",
        ["dockerfile"] = ".dockerfile",
        ["docker"] = ".dockerfile",
        ["diff"] = ".diff",
        ["patch"] = ".diff"
    };

    public static IBrush GetCachedBrush(string? hex, IBrush fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        if (BrushCache.TryGetValue(hex, out var cached))
        {
            return cached;
        }

        try
        {
            var brush = new ImmutableSolidColorBrush(Color.Parse(hex));
            BrushCache.TryAdd(hex, brush);
            return brush;
        }
        catch
        {
            return fallback;
        }
    }

    public static bool TryGetCachedHighlight(
        string? code,
        string? languageOrPath,
        out List<List<HighlightToken>>? result)
    {
        result = null;
        if (string.IsNullOrEmpty(code) || code.Length > MaxHighlightChars || string.IsNullOrWhiteSpace(languageOrPath))
        {
            return false;
        }

        var ext = NormalizeExtension(languageOrPath);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        var key = new HighlightCacheKey(ext, code);
        lock (CacheLock)
        {
            if (HighlightCache.TryGetValue(key, out var node))
            {
                HighlightLru.Remove(node);
                HighlightLru.AddFirst(node);
                result = node.Value.Value;
                return true;
            }
        }

        return false;
    }

    private static void StoreCachedHighlight(HighlightCacheKey key, List<List<HighlightToken>> value)
    {
        lock (CacheLock)
        {
            if (HighlightCache.TryGetValue(key, out var existing))
            {
                HighlightLru.Remove(existing);
                existing.Value = (key, value);
                HighlightLru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(HighlightCacheKey Key, List<List<HighlightToken>> Value)>((key, value));
            HighlightLru.AddFirst(node);
            HighlightCache[key] = node;

            while (HighlightCache.Count > MaxCacheEntries && HighlightLru.Last is { } oldest)
            {
                HighlightLru.RemoveLast();
                HighlightCache.Remove(oldest.Value.Key);
            }
        }
    }

    public static List<List<HighlightToken>>? HighlightCode(string? code, string? languageOrPath)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxHighlightChars || string.IsNullOrWhiteSpace(languageOrPath))
        {
            return null;
        }

        var ext = NormalizeExtension(languageOrPath);
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }

        // Cek cache LRU tanpa mengunci SyncLock agar UI thread tidak pernah tertahan oleh tokenisasi background
        var cacheKey = new HighlightCacheKey(ext, code);
        lock (CacheLock)
        {
            if (HighlightCache.TryGetValue(cacheKey, out var cachedNode))
            {
                HighlightLru.Remove(cachedNode);
                HighlightLru.AddFirst(cachedNode);
                return cachedNode.Value.Value;
            }
        }

        List<List<HighlightToken>>? result;
        lock (SyncLock)
        {
            if (!EnsureInitialized())
            {
                return null;
            }

            try
            {
                var scope = _options!.GetScopeByExtension(ext);
                if (string.IsNullOrWhiteSpace(scope))
                {
                    return null;
                }

                if (!GrammarCache.TryGetValue(scope, out var grammar))
                {
                    grammar = _registry!.LoadGrammar(scope);
                    GrammarCache[scope] = grammar;
                }

                if (grammar is null)
                {
                    return null;
                }

                var lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                result = new List<List<HighlightToken>>(lines.Length);
                IStateStack? ruleStack = null;

                foreach (var line in lines)
                {
                    // Guard baris minified yang sangat panjang agar regex TextMate tidak memicu timeout/stutter
                    if (line.Length > MaxTokenizedLineLength)
                    {
                        result.Add([new HighlightToken(line, null, false, false)]);
                        continue;
                    }

                    var tokenized = grammar.TokenizeLine(line, ruleStack, LineTokenizeTimeout);
                    ruleStack = tokenized.RuleStack;
                    var row = new List<HighlightToken>(tokenized.Tokens.Length);

                    foreach (var token in tokenized.Tokens)
                    {
                        var start = Math.Clamp(token.StartIndex, 0, line.Length);
                        var end = Math.Clamp(token.EndIndex, start, line.Length);
                        if (end <= start) continue;

                        var text = line[start..end];
                        string? hex = null;
                        var isBold = false;
                        var isItalic = false;

                        foreach (var rule in _theme!.Match(token.Scopes))
                        {
                            if (rule.foreground > 0 && hex is null)
                            {
                                hex = _theme.GetColor(rule.foreground);
                            }
                            if ((rule.fontStyle & TextMateSharp.Themes.FontStyle.Bold) != 0) isBold = true;
                            if ((rule.fontStyle & TextMateSharp.Themes.FontStyle.Italic) != 0) isItalic = true;
                        }

                        if (row.Count > 0 &&
                            row[^1].ColorHex == hex &&
                            row[^1].IsBold == isBold &&
                            row[^1].IsItalic == isItalic)
                        {
                            row[^1] = row[^1] with { Text = row[^1].Text + text };
                        }
                        else
                        {
                            row.Add(new HighlightToken(text, hex, isBold, isItalic));
                        }
                    }

                    result.Add(row);
                }
            }
            catch
            {
                return null;
            }
        }

        if (result.Count > 0)
        {
            StoreCachedHighlight(cacheKey, result);
        }

        return result;
    }

    public static List<HighlightToken>? HighlightSingleLine(string? line, string? languageOrPath)
    {
        if (string.IsNullOrEmpty(line)) return null;
        var rows = HighlightCode(line, languageOrPath);
        return rows is { Count: > 0 } ? rows[0] : null;
    }

    private static string? NormalizeExtension(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains('.'))
        {
            var ext = Path.GetExtension(trimmed);
            if (!string.IsNullOrEmpty(ext))
            {
                return ext.ToLowerInvariant() switch
                {
                    ".axaml" or ".xaml" or ".csproj" or ".slnx" or ".manifest" or ".props" or ".targets" or ".config" => ".xml",
                    _ => ext.ToLowerInvariant()
                };
            }
        }

        if (LanguageToExtension.TryGetValue(trimmed, out var mapped))
        {
            return mapped;
        }

        return null;
    }

    private static bool EnsureInitialized()
    {
        if (_initFailed) return false;
        if (_registry is not null && _options is not null && _theme is not null) return true;

        try
        {
            _options = new RegistryOptions(ThemeName.DarkPlus);
            _registry = new Registry(_options);
            var rawTheme = _options.LoadTheme(ThemeName.DarkPlus);
            _theme = Theme.CreateFromRawTheme(rawTheme, _options);
            return true;
        }
        catch
        {
            _initFailed = true;
            return false;
        }
    }
}
