using TextMateSharp.Grammars;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace KryonDesk.App.Controls;

public sealed record HighlightToken(string Text, string? ColorHex, bool IsBold, bool IsItalic);

// Pewarna sintaks kode berbasis TextMateSharp + TextMateSharp.Grammars (tema gelap selaras Antigravity Dark OLED)
public static class CodeSyntaxHighlighter
{
    private const int MaxHighlightChars = 60_000;
    private static readonly object SyncLock = new();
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

                var grammar = _registry!.LoadGrammar(scope);
                if (grammar is null)
                {
                    return null;
                }

                var lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                var result = new List<List<HighlightToken>>(lines.Length);
                IStateStack? ruleStack = null;

                foreach (var line in lines)
                {
                    var tokenized = grammar.TokenizeLine(line, ruleStack, TimeSpan.FromMilliseconds(200));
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
                            if ((rule.fontStyle & FontStyle.Bold) != 0) isBold = true;
                            if ((rule.fontStyle & FontStyle.Italic) != 0) isItalic = true;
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

                return result;
            }
            catch
            {
                return null;
            }
        }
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
                    ".axaml" or ".xaml" or ".csproj" or ".slnx" => ".xml",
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
