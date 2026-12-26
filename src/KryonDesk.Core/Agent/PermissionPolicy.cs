using System.Text;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

public enum ToolRiskLevel
{
    ReadOnly,
    FileWrite,
    ShellSafe,
    ShellSensitive
}

// Evaluasi izin lokal (RequestReview / Auto / Turbo) untuk setiap pemanggilan tool dengan pendekatan fail-closed pada shell
public static class PermissionPolicy
{
    private const int MaxSafeCommandLength = 4096;

    // Daftar perintah inspeksi read-only yang aman dijalankan tanpa argumen berbahaya atau metakarakter shell
    private static readonly HashSet<string> ReadOnlyInspectionCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwd", "whoami", "hostname", "uname", "date",
        "ls", "dir", "tree", "cat", "type", "head", "tail", "wc", "uniq",
        "diff", "fc", "findstr", "where", "which", "echo", "grep",
        "get-location", "gl", "get-childitem", "gci", "get-content", "gc",
        "get-item", "gi", "get-date", "get-host", "select-string", "sls",
        "test-path", "measure-object"
    };

    // Binary yang hanya dianggap ShellSafe bila dipanggil murni untuk cek versi (--version / -v / -V / version)
    private static readonly HashSet<string> VersionOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "python", "python3", "py", "rustc", "gcc", "clang",
        "cmake", "java", "javac", "pwsh", "powershell", "bash", "sh",
        "gh", "docker", "kubectl"
    };

    // Subcommand git yang murni read-only (tanpa mutasi repository atau eksekusi program eksternal)
    private static readonly HashSet<string> SafeGitReadSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "show", "rev-parse", "describe",
        "ls-files", "ls-tree", "blame", "shortlog", "check-ignore",
        "merge-base", "rev-list", "name-rev", "cat-file"
    };

    public static ToolRiskLevel Classify(string toolName, string? commandText = null)
    {
        return toolName.ToLowerInvariant() switch
        {
            "read_file" or "list_directory" or "search_files" or "git_status" or "git_diff" or "update_plan" => ToolRiskLevel.ReadOnly,
            "write_file" or "edit_file" => ToolRiskLevel.FileWrite,
            "run_command" => IsSafeCommand(ExtractCommandText(commandText))
                ? ToolRiskLevel.ShellSafe
                : ToolRiskLevel.ShellSensitive,
            _ => ToolRiskLevel.ShellSensitive
        };
    }

    public static bool RequiresApproval(PermissionMode mode, ToolRiskLevel risk) => mode switch
    {
        PermissionMode.Turbo => false,
        PermissionMode.Auto => risk == ToolRiskLevel.ShellSensitive,
        _ => risk != ToolRiskLevel.ReadOnly
    };

    // Perintah berisiko tinggi (ShellSensitive) tidak boleh dilewati oleh persetujuan tingkat sesi
    public static bool CanUseSessionApproval(ToolRiskLevel risk) => risk != ToolRiskLevel.ShellSensitive;

    // Ekstrak nilai field "command" dari JSON argumen agar Unicode escape (mis. \u0072m) terdekode; fail-closed jika JSON tidak valid/tanpa command
    private static string? ExtractCommandText(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return null;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj)
                {
                    foreach (var kv in obj)
                    {
                        if (kv.Key.Equals("command", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Equals("commandline", StringComparison.OrdinalIgnoreCase) ||
                            kv.Key.Equals("cmd", StringComparison.OrdinalIgnoreCase))
                        {
                            if (kv.Value is JsonValue val && val.TryGetValue<string>(out var parsedCmd))
                            {
                                return parsedCmd;
                            }
                            return null;
                        }
                    }
                }
            }
            catch
            {
                // JSON rusak — fail-closed ke ShellSensitive
            }

            return null;
        }

        return trimmed;
    }

    // Fail-closed: hanya kembalikan true jika perintah terbukti tunggal, bebas metakarakter shell, dan termasuk allowlist aman
    private static bool IsSafeCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxSafeCommandLength)
        {
            return false;
        }

        var trimmed = command.Trim();
        if (ContainsUnsafeShellSyntax(trimmed))
        {
            return false;
        }

        if (!TryTokenize(trimmed, out var tokens) || tokens.Count == 0)
        {
            return false;
        }

        var rawExe = tokens[0];
        if (!TryNormalizeBareExecutable(rawExe, out var exe))
        {
            return false;
        }

        return IsAllowlistedCommand(exe, tokens);
    }

    private static bool ContainsUnsafeShellSyntax(string command)
    {
        if (command.Contains("::", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var ch in command)
        {
            // Tolak seluruh karakter kontrol (newline, CR, NUL, ESC, dll.) selain spasi/tab ASCII
            if (ch < 0x20 && ch != ' ' && ch != '\t')
            {
                return true;
            }

            if (ch == 0x7F)
            {
                return true;
            }

            // Tolak pemisah baris Unicode, zero-width/bidi override, smart quotes & Unicode dash yang diparse PowerShell
            if (ch is '\u0085' or '\u2028' or '\u2029' or '\uFEFF'
                or >= '\u200B' and <= '\u200F'
                or >= '\u202A' and <= '\u202E'
                or >= '\u2066' and <= '\u2069'
                or '\u2018' or '\u2019' or '\u201C' or '\u201D' or '\u201E' or '\u201F'
                or '\u2013' or '\u2014' or '\u2015' or '\u2212')
            {
                return true;
            }

            // Tolak metakarakter chaining, pipe, redirection, subshell, ekspansi variabel/env, escape CMD/PowerShell, dan scriptblock
            if (ch is ';' or '|' or '&' or '>' or '<' or '`' or '$' or '%' or '^' or '(' or ')' or '{' or '}' or '[' or ']')
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryTokenize(string command, out List<string> tokens)
    {
        tokens = [];
        var current = new StringBuilder();
        char? activeQuote = null;
        var currentHasQuote = false;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];

            if (activeQuote is { } quote)
            {
                if (ch == quote)
                {
                    activeQuote = null;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                // Tolak quote pada token pertama (nama executable) agar obfuscation seperti d"o"tnet tidak lolos
                if (tokens.Count == 0)
                {
                    return false;
                }

                activeQuote = ch;
                currentHasQuote = true;
                continue;
            }

            if (ch is ' ' or '\t')
            {
                if (current.Length > 0 || currentHasQuote)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    currentHasQuote = false;
                }
                continue;
            }

            current.Append(ch);
        }

        // Tolak quote yang tidak ditutup
        if (activeQuote is not null)
        {
            return false;
        }

        if (current.Length > 0 || currentHasQuote)
        {
            tokens.Add(current.ToString());
        }

        return tokens.Count > 0;
    }

    private static bool TryNormalizeBareExecutable(string rawToken, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        // Tolak path relatif/absolut/UNC maupun dot-sourcing (mis. ./script.ps1, .\build.bat, C:\bin\tool.exe)
        if (rawToken.Contains('/') || rawToken.Contains('\\') || rawToken.Contains(':'))
        {
            return false;
        }

        var lower = rawToken.ToLowerInvariant();
        if (lower.EndsWith(".exe", StringComparison.Ordinal))
        {
            lower = lower[..^4];
        }

        if (lower.Length == 0 || lower.StartsWith('-') || lower.StartsWith('.'))
        {
            return false;
        }

        // Hanya izinkan nama command sederhana ASCII (huruf, angka, '-', '_') tanpa ekstensi skrip (.ps1/.cmd/.bat/.sh/.py)
        foreach (var ch in lower)
        {
            var isValid = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '-' or '_';
            if (!isValid)
            {
                return false;
            }
        }

        normalized = lower;
        return true;
    }

    private static bool IsAllowlistedCommand(string exe, List<string> tokens)
    {
        if (ReadOnlyInspectionCommands.Contains(exe))
        {
            return true;
        }

        if (VersionOnlyCommands.Contains(exe))
        {
            return IsSingleVersionFlag(tokens);
        }

        return exe switch
        {
            "dotnet" => IsSafeDotnetCommand(tokens),
            "git" => IsSafeGitCommand(tokens),
            "rg" => IsSafeRipgrepCommand(tokens),
            "sort" => IsSafeSortCommand(tokens),
            "cargo" => IsSafeCargoCommand(tokens),
            "go" => IsSafeGoCommand(tokens),
            "npm" or "pnpm" or "yarn" => IsSafePackageManagerReadCommand(tokens),
            "tsc" => IsSafeTscCommand(tokens),
            "pytest" => IsSafePytestCommand(tokens),
            _ => false
        };
    }

    private static bool IsSingleVersionFlag(List<string> tokens) =>
        tokens.Count == 2 &&
        tokens[1] is "--version" or "-v" or "-V" or "version";

    private static bool IsSafeDotnetCommand(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        // Tolak response file (@file.rsp) serta injeksi properti/target/logger MSBuild di seluruh argumen
        for (var i = 1; i < tokens.Count; i++)
        {
            var arg = tokens[i];
            var lower = arg.ToLowerInvariant();

            if (arg.StartsWith('@'))
            {
                return false;
            }

            if (lower is "-p" or "/p" or "--property" or "-property" or "/property"
                or "-t" or "/t" or "--target" or "-target" or "/target"
                or "-dl" or "/dl" or "--distributedlogger" or "-distributedlogger" or "/distributedlogger"
                or "-l" or "/l" or "-logger" or "/logger" or "-fl" or "/fl" or "-flp" or "/flp"
                or "--filelogger" or "--fileloggerparameters" or "--binarylogger" or "-bl" or "/bl")
            {
                return false;
            }

            if (lower.StartsWith("-p:", StringComparison.Ordinal) ||
                lower.StartsWith("/p:", StringComparison.Ordinal) ||
                lower.StartsWith("--property:", StringComparison.Ordinal) ||
                lower.StartsWith("--property=", StringComparison.Ordinal) ||
                lower.StartsWith("-property:", StringComparison.Ordinal) ||
                lower.StartsWith("/property:", StringComparison.Ordinal) ||
                lower.StartsWith("-t:", StringComparison.Ordinal) ||
                lower.StartsWith("/t:", StringComparison.Ordinal) ||
                lower.StartsWith("--target:", StringComparison.Ordinal) ||
                lower.StartsWith("--target=", StringComparison.Ordinal) ||
                lower.StartsWith("-target:", StringComparison.Ordinal) ||
                lower.StartsWith("/target:", StringComparison.Ordinal) ||
                lower.StartsWith("-l:", StringComparison.Ordinal) ||
                lower.StartsWith("/l:", StringComparison.Ordinal) ||
                lower.StartsWith("-dl:", StringComparison.Ordinal) ||
                lower.StartsWith("/dl:", StringComparison.Ordinal) ||
                lower.StartsWith("-fl", StringComparison.Ordinal) ||
                lower.StartsWith("/fl", StringComparison.Ordinal) ||
                lower.StartsWith("-bl", StringComparison.Ordinal) ||
                lower.StartsWith("/bl", StringComparison.Ordinal) ||
                lower.StartsWith("--logger:", StringComparison.Ordinal) ||
                lower.StartsWith("--logger=", StringComparison.Ordinal))
            {
                return false;
            }

            if (lower == "--logger")
            {
                if (i + 1 >= tokens.Count)
                {
                    return false;
                }

                var loggerVal = tokens[i + 1].ToLowerInvariant();
                if (loggerVal is not ("console" or "trx" or "html" or "blame"))
                {
                    return false;
                }
            }
        }

        var sub = tokens[1].ToLowerInvariant();
        if (sub is "--version" or "--info" or "--list-sdks" or "--list-runtimes")
        {
            return tokens.Count == 2;
        }

        if (sub is "build" or "test" or "restore" or "clean" or "list")
        {
            return true;
        }

        if (sub == "sln")
        {
            return tokens.Count >= 3 && tokens.Any(t => t.Equals("list", StringComparison.OrdinalIgnoreCase))
                   && !tokens.Any(t => t.Equals("add", StringComparison.OrdinalIgnoreCase) || t.Equals("remove", StringComparison.OrdinalIgnoreCase));
        }

        if (sub == "format")
        {
            return tokens.Any(t => t.Equals("--verify-no-changes", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool IsSafeGitCommand(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        var idx = 1;
        // Izinkan hanya --no-pager sebelum subcommand; tolak -c/--config-env/--exec-path/--git-dir/-C agar injeksi config/alias tertutup
        if (tokens[idx].Equals("--no-pager", StringComparison.OrdinalIgnoreCase))
        {
            idx++;
            if (idx >= tokens.Count)
            {
                return false;
            }
        }

        var sub = tokens[idx].ToLowerInvariant();
        if (sub == "--version")
        {
            return idx == tokens.Count - 1;
        }

        // Tolak flag eksekusi eksternal / penulisan file di seluruh subcommand git
        for (var i = idx + 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            if (lower is "-o" or "--output" or "--ext-diff" or "--textconv" or "--exec" or "-x" or "--open-files-in-pager"
                || lower.StartsWith("--output=", StringComparison.Ordinal)
                || lower.StartsWith("--exec=", StringComparison.Ordinal)
                || lower.StartsWith("--difftool", StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (SafeGitReadSubcommands.Contains(sub))
        {
            return true;
        }

        if (sub == "branch")
        {
            var allowPositionalPattern = false;
            for (var i = idx + 1; i < tokens.Count; i++)
            {
                var arg = tokens[i];
                var lower = arg.ToLowerInvariant();
                if (lower is "-d" or "-m" or "-c" or "-f" or "-u"
                    or "--delete" or "--move" or "--copy" or "--force"
                    or "--set-upstream-to" or "--unset-upstream" or "--edit-description" or "--create-reflog"
                    || lower.StartsWith("--set-upstream-to=", StringComparison.Ordinal))
                {
                    return false;
                }

                // Cek combined short flags yang mengandung huruf mutasi (mis. -df, -D, -M)
                if (arg.Length > 1 && arg[0] == '-' && arg[1] != '-')
                {
                    for (var j = 1; j < arg.Length; j++)
                    {
                        if (arg[j] is 'd' or 'D' or 'm' or 'M' or 'c' or 'C' or 'f' or 'u')
                        {
                            return false;
                        }
                    }
                    if (arg.Contains('l'))
                    {
                        allowPositionalPattern = true;
                    }
                    continue;
                }

                if (lower is "--list" or "--contains" or "--no-contains" or "--merged" or "--no-merged" or "--points-at" or "--sort" or "--format"
                    || lower.StartsWith("--contains=", StringComparison.Ordinal)
                    || lower.StartsWith("--no-contains=", StringComparison.Ordinal)
                    || lower.StartsWith("--merged=", StringComparison.Ordinal)
                    || lower.StartsWith("--no-merged=", StringComparison.Ordinal)
                    || lower.StartsWith("--points-at=", StringComparison.Ordinal)
                    || lower.StartsWith("--sort=", StringComparison.Ordinal)
                    || lower.StartsWith("--format=", StringComparison.Ordinal))
                {
                    allowPositionalPattern = true;
                    continue;
                }

                // Argumen posisional tanpa --list berarti membuat branch baru -> ShellSensitive
                if (!arg.StartsWith('-') && !allowPositionalPattern)
                {
                    return false;
                }
            }

            return true;
        }

        if (sub == "tag")
        {
            if (idx == tokens.Count - 1)
            {
                return true;
            }

            var hasList = false;
            for (var i = idx + 1; i < tokens.Count; i++)
            {
                var lower = tokens[i].ToLowerInvariant();
                if (lower is "-l" or "--list")
                {
                    hasList = true;
                    continue;
                }

                if (lower is "-d" or "-a" or "-s" or "-u" or "-f" or "-m" or "--delete" or "--annotate" or "--sign" or "--force" or "--message"
                    || lower.StartsWith("-m", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return hasList;
        }

        if (sub == "remote")
        {
            if (idx == tokens.Count - 1)
            {
                return true;
            }

            var next = tokens[idx + 1].ToLowerInvariant();
            if (next is "-v" or "--verbose")
            {
                return idx + 1 == tokens.Count - 1;
            }

            return next == "show" && idx + 2 <= tokens.Count;
        }

        if (sub == "stash")
        {
            return idx + 1 < tokens.Count &&
                   tokens[idx + 1].ToLowerInvariant() is "list" or "show";
        }

        if (sub == "reflog")
        {
            return idx == tokens.Count - 1 ||
                   tokens[idx + 1].Equals("show", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsSafeRipgrepCommand(List<string> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            // Tolak preprocessor eksternal ripgrep (--pre / --pre-glob / --hostname-bin)
            if (lower is "--pre" or "--pre-glob" or "--hostname-bin"
                || lower.StartsWith("--pre=", StringComparison.Ordinal)
                || lower.StartsWith("--pre-glob=", StringComparison.Ordinal)
                || lower.StartsWith("--hostname-bin=", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeSortCommand(List<string> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            // Tolak penulisan output file pada sort (-o / --output / /o)
            if (lower is "-o" or "--output" or "/o"
                || lower.StartsWith("-o=", StringComparison.Ordinal)
                || lower.StartsWith("--output=", StringComparison.Ordinal)
                || lower.StartsWith("/o:", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeCargoCommand(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        for (var i = 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            if (lower is "--config" or "-z"
                || lower.StartsWith("--config=", StringComparison.Ordinal)
                || lower.StartsWith("-z", StringComparison.Ordinal))
            {
                return false;
            }
        }

        var sub = tokens[1].ToLowerInvariant();
        if (sub is "--version" or "-v")
        {
            return tokens.Count == 2;
        }

        if (sub is "check" or "test" or "build" or "clippy" or "metadata" or "tree")
        {
            return true;
        }

        if (sub == "fmt")
        {
            return tokens.Any(t => t.Equals("--check", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool IsSafeGoCommand(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        for (var i = 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            if (lower is "-exec" or "--exec" or "-toolexec" or "--toolexec" or "-overlay" or "--overlay"
                || lower.StartsWith("-exec=", StringComparison.Ordinal)
                || lower.StartsWith("-toolexec=", StringComparison.Ordinal)
                || lower.StartsWith("-overlay=", StringComparison.Ordinal))
            {
                return false;
            }
        }

        var sub = tokens[1].ToLowerInvariant();
        if (sub == "version")
        {
            return tokens.Count == 2;
        }

        return sub is "test" or "vet" or "build" or "list";
    }

    private static bool IsSafePackageManagerReadCommand(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        var sub = tokens[1].ToLowerInvariant();
        if (sub is "--version" or "-v")
        {
            return tokens.Count == 2;
        }

        return sub is "ls" or "list" or "outdated";
    }

    private static bool IsSafeTscCommand(List<string> tokens)
    {
        if (IsSingleVersionFlag(tokens))
        {
            return true;
        }

        return tokens.Any(t => t.Equals("--noemit", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSafePytestCommand(List<string> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            var lower = tokens[i].ToLowerInvariant();
            // Tolak override opsi/plugin eksternal pytest
            if (lower is "-o" or "--override-ini" or "-p" or "-c" or "--confcutdir"
                || lower.StartsWith("-o=", StringComparison.Ordinal)
                || lower.StartsWith("--override-ini=", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
