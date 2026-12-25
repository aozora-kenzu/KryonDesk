using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using KryonDesk.Core.Providers;
using KryonDesk.Core.Security;
using Microsoft.Win32.SafeHandles;

namespace KryonDesk.Core.Agent;

public sealed class ToolExecutionOutcome
{
    public string Output { get; set; } = string.Empty;
    public bool IsError { get; set; }
    public FileDiffRecord? Diff { get; set; }
    public AgentStepKind StepKind { get; set; } = AgentStepKind.Read;
    public string Summary { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string LineRange { get; set; } = string.Empty;
}

// Kumpulan built-in agent tools lokal maupun remote via SSH.NET (SFTP + pool persisten) / fallback ssh.exe
public sealed class WorkspaceTools : IDisposable
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", "dist", ".vs", "__pycache__"
    };

    private readonly SecretRedactor _redactor;
    private readonly ISshSessionClient _sshPool;
    private readonly bool _ownsPool;

    public WorkspaceTools(SecretRedactor redactor, SshSessionPool? sshPool = null)
        : this(redactor, (ISshSessionClient?)sshPool)
    {
    }

    internal WorkspaceTools(SecretRedactor redactor, ISshSessionClient? sshPool)
    {
        _redactor = redactor;
        if (sshPool is null)
        {
            _sshPool = new SshSessionPool();
            _ownsPool = true;
        }
        else
        {
            _sshPool = sshPool;
            _ownsPool = false;
        }
    }

    public void Dispose()
    {
        if (_ownsPool)
        {
            _sshPool.Dispose();
        }
    }

    public static List<AiToolSpec> GetToolSpecs() =>
    [
        new()
        {
            Name = "read_file",
            Description = "Read contents of a text file inside the workspace with optional line range.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Relative or absolute file path"},"start_line":{"type":"integer","description":"1-based start line"},"end_line":{"type":"integer","description":"1-based inclusive end line"}},"required":["path"]}"""
        },
        new()
        {
            Name = "write_file",
            Description = "Create a new file or overwrite an existing file with full content.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Relative or absolute file path"},"content":{"type":"string","description":"Full file content"}},"required":["path","content"]}"""
        },
        new()
        {
            Name = "edit_file",
            Description = "Replace exact target text in an existing file with replacement text. Fails if target matches multiple occurrences unless replace_all is true.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Relative or absolute file path"},"target":{"type":"string","description":"Exact text to find"},"replacement":{"type":"string","description":"Replacement text"},"replace_all":{"type":"boolean","description":"Replace all occurrences when target appears more than once (default false)"}},"required":["path","target","replacement"]}"""
        },
        new()
        {
            Name = "list_directory",
            Description = "List files and folders inside a directory.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Directory path relative to project root (empty for root)"}}}"""
        },
        new()
        {
            Name = "search_files",
            Description = "Search text or regex across files in the project directory.",
            InputSchemaJson = """{"type":"object","properties":{"query":{"type":"string","description":"Search query (text or regex)"},"path":{"type":"string","description":"Optional subdirectory"},"is_regex":{"type":"boolean","description":"Interpret query as regex"}},"required":["query"]}"""
        },
        new()
        {
            Name = "run_command",
            Description = "Execute a shell command in the workspace (PowerShell locally or SSH remotely).",
            InputSchemaJson = """{"type":"object","properties":{"command":{"type":"string","description":"Command line to run"}},"required":["command"]}"""
        },
        new()
        {
            Name = "git_status",
            Description = "Show short git status for the active workspace directory.",
            InputSchemaJson = """{"type":"object","properties":{}}"""
        },
        new()
        {
            Name = "git_diff",
            Description = "Show unstaged git diff for the workspace or a specific path.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"Optional relative path"}}}"""
        },
        new()
        {
            Name = "update_plan",
            Description = "Update the live task checklist displayed to the user for multi-step work.",
            InputSchemaJson = """{"type":"object","properties":{"steps":{"type":"array","description":"Ordered list of checklist items (max 20)","items":{"type":"object","properties":{"title":{"type":"string","description":"Short imperative step title"},"status":{"type":"string","enum":["pending","in_progress","done","skipped","failed"],"description":"Current step status"}},"required":["title","status"]}}},"required":["steps"]}"""
        }
    ];

    public async Task<ToolExecutionOutcome> ExecuteAsync(
        string toolName,
        string argumentsJson,
        string workspaceRoot,
        HostMode hostMode,
        SshHostConfig? sshHost,
        CancellationToken cancellationToken)
    {
        JsonObject args;
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            args = new JsonObject();
        }
        else
        {
            try
            {
                var parsed = JsonNode.Parse(argumentsJson);
                if (parsed is not JsonObject obj)
                {
                    return new ToolExecutionOutcome
                    {
                        IsError = true,
                        StepKind = InferStepKind(toolName),
                        Summary = $"Invalid arguments for {toolName}",
                        Output = $"Error: Invalid JSON arguments for '{toolName}': expected a JSON object."
                    };
                }
                args = obj;
            }
            catch (Exception ex)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = InferStepKind(toolName),
                    Summary = $"Invalid arguments for {toolName}",
                    Output = $"Error: Invalid JSON arguments for '{toolName}': {ex.Message}"
                };
            }
        }

        if (hostMode == HostMode.Ssh)
        {
            if (sshHost is null || string.IsNullOrWhiteSpace(sshHost.Host))
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    Summary = "No SSH host configured",
                    Output = "SSH host mode is active, but no SSH host is configured."
                };
            }

            var hostLabel = string.IsNullOrWhiteSpace(sshHost.Name) ? sshHost.Host : sshHost.Name;
            switch (toolName.ToLowerInvariant())
            {
                case "read_file":
                    return await ExecuteRemoteReadFileAsync(args, sshHost, cancellationToken)
                           ?? RemoteSftpUnavailableOutcome(AgentStepKind.Read, hostLabel);
                case "write_file":
                    return await ExecuteRemoteWriteFileAsync(args, sshHost, cancellationToken)
                           ?? RemoteSftpUnavailableOutcome(AgentStepKind.Edit, hostLabel);
                case "edit_file":
                    return await ExecuteRemoteEditFileAsync(args, sshHost, cancellationToken)
                           ?? RemoteSftpUnavailableOutcome(AgentStepKind.Edit, hostLabel);
                case "list_directory":
                    return await ExecuteRemoteListDirectoryAsync(args, sshHost, cancellationToken)
                           ?? RemoteSftpUnavailableOutcome(AgentStepKind.Search, hostLabel);
                case "search_files":
                    return new ToolExecutionOutcome
                    {
                        IsError = true,
                        StepKind = AgentStepKind.Search,
                        Summary = "search_files unavailable on SSH",
                        Output = "Built-in search_files is only available on local workspaces. Use run_command (e.g. grep/rg) on SSH hosts."
                    };
                case "git_status":
                    return await ExecuteRemoteGitCommandAsync(sshHost, "git status --short --branch", "Checked remote git status", cancellationToken);
                case "git_diff":
                    var rawDiffPath = GetString(args, "path");
                    var diffCmd = string.IsNullOrWhiteSpace(rawDiffPath)
                        ? "git diff --stat"
                        : $"git diff -- {QuotePosixSingle(rawDiffPath.Trim())}";
                    return await ExecuteRemoteGitCommandAsync(sshHost, diffCmd, "Inspected remote git diff", cancellationToken);
                case "run_command":
                    return await ExecuteCommandAsync(args, workspaceRoot, hostMode, sshHost, cancellationToken);
                default:
                    return new ToolExecutionOutcome
                    {
                        IsError = true,
                        Output = $"Unknown built-in tool: {toolName}",
                        Summary = $"Unknown tool {toolName}"
                    };
            }
        }

        return toolName.ToLowerInvariant() switch
        {
            "read_file" => ExecuteReadFile(args, workspaceRoot),
            "write_file" => ExecuteWriteFile(args, workspaceRoot),
            "edit_file" => ExecuteEditFile(args, workspaceRoot),
            "list_directory" => ExecuteListDirectory(args, workspaceRoot),
            "search_files" => ExecuteSearchFiles(args, workspaceRoot),
            "run_command" => await ExecuteCommandAsync(args, workspaceRoot, hostMode, sshHost, cancellationToken),
            "git_status" => await ExecuteGitAsync(["status", "--short", "--branch"], workspaceRoot, AgentStepKind.Git, "Checked git status", cancellationToken),
            "git_diff" => await ExecuteGitDiffAsync(args, workspaceRoot, cancellationToken),
            _ => new ToolExecutionOutcome
            {
                IsError = true,
                Output = $"Unknown built-in tool: {toolName}",
                Summary = $"Unknown tool {toolName}"
            }
        };
    }

    private static AgentStepKind InferStepKind(string toolName) => toolName.ToLowerInvariant() switch
    {
        "read_file" => AgentStepKind.Read,
        "write_file" or "edit_file" => AgentStepKind.Edit,
        "list_directory" or "search_files" => AgentStepKind.Search,
        "run_command" => AgentStepKind.Command,
        "git_status" or "git_diff" => AgentStepKind.Git,
        _ => AgentStepKind.Read
    };

    private const int MaxReadFileOutputChars = 32_000;
    private const long MaxReadFileScanBytes = 8L * 1024 * 1024;
    private const long MaxEditableFileBytes = 10L * 1024 * 1024;

    private ToolExecutionOutcome ExecuteReadFile(JsonObject args, string root)
    {
        var rawPath = GetString(args, "path");
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, Summary = "Missing file path", Output = "Error: 'path' argument is required for read_file." };
        }
        if (!TryResolveWithinWorkspace(root, rawPath, out var full, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, Summary = "Access denied", Output = err };
        }
        var rel = MakeRelative(root, full);
        if (!File.Exists(full))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, TargetPath = rel, Summary = $"Missing {rel}", Output = $"File not found: {full}" };
        }

        try
        {
            var start = Math.Max(1, GetInt(args, "start_line", 1));
            var requestedEnd = GetInt(args, "end_line", 0);
            if (requestedEnd > 0 && requestedEnd < start)
            {
                requestedEnd = start;
            }

            var sb = new StringBuilder();
            var currentLine = 1;
            var lastIncludedLine = 0;
            var hasContentInCurrentLine = false;
            var linePrefixWritten = false;
            var truncated = false;
            var scanLimitHit = false;
            var sawAnyChar = false;
            var pendingCr = false;

            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 8192))
            using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192))
            {
                var buffer = new char[4096];
                int readCount;
                while ((readCount = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sawAnyChar = true;
                    for (var i = 0; i < readCount; i++)
                    {
                        var ch = buffer[i];

                        if (pendingCr)
                        {
                            pendingCr = false;
                            if (ch == '\n')
                            {
                                continue;
                            }
                        }

                        var isLineBreak = ch == '\n' || ch == '\r';
                        if (ch == '\r')
                        {
                            pendingCr = true;
                        }

                        var inRange = currentLine >= start && (requestedEnd <= 0 || currentLine <= requestedEnd);
                        if (inRange && !linePrefixWritten)
                        {
                            var prefix = $"{currentLine}: ";
                            if (sb.Length + prefix.Length > MaxReadFileOutputChars)
                            {
                                truncated = true;
                                break;
                            }
                            sb.Append(prefix);
                            linePrefixWritten = true;
                            lastIncludedLine = currentLine;
                        }

                        if (isLineBreak)
                        {
                            if (inRange)
                            {
                                if (sb.Length + Environment.NewLine.Length > MaxReadFileOutputChars)
                                {
                                    truncated = true;
                                    break;
                                }
                                sb.AppendLine();
                            }

                            currentLine++;
                            hasContentInCurrentLine = false;
                            linePrefixWritten = false;

                            if (requestedEnd > 0 && currentLine > requestedEnd)
                            {
                                break;
                            }
                        }
                        else
                        {
                            hasContentInCurrentLine = true;
                            if (inRange)
                            {
                                if (sb.Length >= MaxReadFileOutputChars)
                                {
                                    truncated = true;
                                    break;
                                }
                                sb.Append(ch);
                            }
                        }
                    }

                    if (truncated || (requestedEnd > 0 && currentLine > requestedEnd))
                    {
                        break;
                    }

                    if (fs.Position > MaxReadFileScanBytes && currentLine < start)
                    {
                        scanLimitHit = true;
                        break;
                    }
                }
            }

            if (scanLimitHit)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Read,
                    TargetPath = rel,
                    Summary = $"Skipped large scan {Path.GetFileName(full)}",
                    Output = $"Stopped scanning '{rel}' after {MaxReadFileScanBytes / (1024 * 1024)} MB before reaching line {start}."
                };
            }

            // Pastikan baris terakhir tanpa trailing newline tetap dihitung/ditutup rapi
            if (!truncated && sawAnyChar && hasContentInCurrentLine && linePrefixWritten)
            {
                sb.AppendLine();
            }

            var output = truncated
                ? (sb.Length > MaxReadFileOutputChars ? sb.ToString(0, MaxReadFileOutputChars) : sb.ToString()) + "\n...[truncated]"
                : sb.ToString();

            var effectiveEnd = lastIncludedLine > 0 ? lastIncludedLine : Math.Max(0, currentLine - 1);
            var effectiveStart = lastIncludedLine > 0 ? start : (effectiveEnd > 0 ? Math.Min(start, effectiveEnd) : 1);

            return new ToolExecutionOutcome
            {
                StepKind = AgentStepKind.Read,
                TargetPath = rel,
                LineRange = $"#L{effectiveStart}-{effectiveEnd}",
                Summary = $"Analyzed {Path.GetFileName(full)}",
                Output = output
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Read,
                TargetPath = rel,
                Summary = $"Failed to read {Path.GetFileName(full)}",
                Output = $"Error reading '{rel}': {_redactor.Redact(ex.Message)}"
            };
        }
    }

    private ToolExecutionOutcome ExecuteWriteFile(JsonObject args, string root)
    {
        var rawPath = GetString(args, "path");
        var content = GetString(args, "content");
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, Summary = "Missing file path", Output = "Error: 'path' argument is required for write_file." };
        }
        if (!TryResolveWithinWorkspace(root, rawPath, out var full, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, Summary = "Access denied", Output = err };
        }
        var rel = MakeRelative(root, full);

        try
        {
            var isNew = !File.Exists(full);
            var before = string.Empty;
            if (!isNew)
            {
                var existingLen = new FileInfo(full).Length;
                if (existingLen <= MaxEditableFileBytes)
                {
                    before = File.ReadAllText(full, Encoding.UTF8);
                }
            }

            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(full, content, new UTF8Encoding(false));

            var diff = UnifiedDiffBuilder.Build(rel, full, before, content, isNew);
            return new ToolExecutionOutcome
            {
                StepKind = AgentStepKind.Edit,
                TargetPath = rel,
                Diff = diff,
                Summary = $"{(isNew ? "Created" : "Wrote")} {Path.GetFileName(full)}",
                Output = $"Saved {rel} (+{diff.AddedLines} -{diff.RemovedLines})"
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Edit,
                TargetPath = rel,
                Summary = $"Failed to write {Path.GetFileName(full)}",
                Output = $"Error writing '{rel}': {_redactor.Redact(ex.Message)}"
            };
        }
    }

    private ToolExecutionOutcome ExecuteEditFile(JsonObject args, string root)
    {
        var rawPath = GetString(args, "path");
        var target = GetString(args, "target");
        var replacement = GetString(args, "replacement");
        var replaceAll = GetBool(args, "replace_all", fallback: false);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, Summary = "Missing file path", Output = "Error: 'path' argument is required for edit_file." };
        }
        if (string.IsNullOrEmpty(target))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, Summary = "Invalid edit target", Output = "Error: 'target' argument must be a non-empty string for edit_file." };
        }
        if (!TryResolveWithinWorkspace(root, rawPath, out var full, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, Summary = "Access denied", Output = err };
        }
        var rel = MakeRelative(root, full);

        if (!File.Exists(full))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rel, Summary = $"Missing {rel}", Output = $"File not found: {full}" };
        }

        try
        {
            if (new FileInfo(full).Length > MaxEditableFileBytes)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Edit,
                    TargetPath = rel,
                    Summary = $"File too large to edit {Path.GetFileName(full)}",
                    Output = $"File '{rel}' exceeds the {MaxEditableFileBytes / (1024 * 1024)} MB edit limit."
                };
            }

            var before = File.ReadAllText(full, Encoding.UTF8);
            var matchCount = CountOccurrences(before, target);
            if (matchCount == 0)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Edit,
                    TargetPath = rel,
                    Summary = $"Edit target not found in {Path.GetFileName(full)}",
                    Output = "Exact target string was not found in the file."
                };
            }

            if (matchCount > 1 && !replaceAll)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Edit,
                    TargetPath = rel,
                    Summary = $"Ambiguous edit target ({matchCount} matches) in {Path.GetFileName(full)}",
                    Output = $"Error: Target string appears {matchCount} times in '{rel}'. Provide more surrounding context to make the match unique, or pass \"replace_all\": true to replace all occurrences."
                };
            }

            var after = before.Replace(target, replacement, StringComparison.Ordinal);
            File.WriteAllText(full, after, new UTF8Encoding(false));
            var diff = UnifiedDiffBuilder.Build(rel, full, before, after, isNewFile: false);

            return new ToolExecutionOutcome
            {
                StepKind = AgentStepKind.Edit,
                TargetPath = rel,
                Diff = diff,
                Summary = $"Edited {Path.GetFileName(full)}",
                Output = $"Updated {rel} (+{diff.AddedLines} -{diff.RemovedLines})"
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Edit,
                TargetPath = rel,
                Summary = $"Failed to edit {Path.GetFileName(full)}",
                Output = $"Error editing '{rel}': {_redactor.Redact(ex.Message)}"
            };
        }
    }

    private ToolExecutionOutcome ExecuteListDirectory(JsonObject args, string root)
    {
        var rawPath = GetString(args, "path");
        if (!TryResolveWithinWorkspace(root, rawPath, out var full, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, Summary = "Access denied", Output = err };
        }
        var rel = MakeRelative(root, full);

        if (!Directory.Exists(full))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, TargetPath = rel, Summary = "Directory not found", Output = $"Directory not found: {full}" };
        }

        try
        {
            var sb = new StringBuilder();
            foreach (var dir in Directory.EnumerateDirectories(full).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Take(150))
            {
                var name = Path.GetFileName(dir);
                if (IgnoredDirs.Contains(name)) continue;
                sb.AppendLine($"[dir]  {name}/");
            }
            foreach (var file in Directory.EnumerateFiles(full).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(200))
            {
                var info = new FileInfo(file);
                sb.AppendLine($"[file] {info.Name} ({info.Length} bytes)");
            }

            return new ToolExecutionOutcome
            {
                StepKind = AgentStepKind.Search,
                TargetPath = string.IsNullOrEmpty(rel) ? "." : rel,
                Summary = $"Listed {(string.IsNullOrEmpty(rel) ? "workspace root" : rel)}",
                Output = sb.Length == 0 ? "(empty directory)" : sb.ToString().TrimEnd()
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Search,
                TargetPath = string.IsNullOrEmpty(rel) ? "." : rel,
                Summary = "Failed to list directory",
                Output = $"Error listing '{(string.IsNullOrEmpty(rel) ? "." : rel)}': {_redactor.Redact(ex.Message)}"
            };
        }
    }

    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(1);

    private ToolExecutionOutcome ExecuteSearchFiles(JsonObject args, string root)
    {
        var query = GetString(args, "query");
        var subPath = GetString(args, "path");
        var isRegex = GetBool(args, "is_regex", fallback: false);
        if (!TryResolveWithinWorkspace(root, subPath, out var baseDir, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, Summary = "Access denied", Output = err };
        }

        if (string.IsNullOrWhiteSpace(query) || !Directory.Exists(baseDir))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, Summary = "Invalid search query", Output = "Query or directory is invalid." };
        }

        Regex? regex = null;
        if (isRegex)
        {
            try { regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexMatchTimeout); }
            catch (Exception ex) { return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, Summary = "Invalid regex", Output = ex.Message }; }
        }

        try
        {
            var hits = new List<string>();
            foreach (var file in EnumerateWorkspaceFiles(baseDir))
            {
                if (hits.Count >= 100) break;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 1_048_576) continue;
                    var lines = File.ReadAllLines(file);
                    for (var i = 0; i < lines.Length; i++)
                    {
                        bool match;
                        if (regex is not null)
                        {
                            try { match = regex.IsMatch(lines[i]); }
                            catch (RegexMatchTimeoutException) { continue; }
                        }
                        else
                        {
                            match = lines[i].Contains(query, StringComparison.OrdinalIgnoreCase);
                        }
                        if (match)
                        {
                            var rel = MakeRelative(root, file);
                            var preview = lines[i].Trim();
                            if (preview.Length > 140) preview = preview[..140] + "...";
                            hits.Add($"{rel}:{i + 1}: {preview}");
                            if (hits.Count >= 100) break;
                        }
                    }
                }
                catch { /* abaikan file tidak terbaca/terkunci */ }
            }

            return new ToolExecutionOutcome
            {
                StepKind = AgentStepKind.Search,
                TargetPath = MakeRelative(root, baseDir),
                Summary = $"Searched \"{query}\" ({hits.Count} hits)",
                Output = hits.Count == 0 ? "No matches found." : string.Join(Environment.NewLine, hits)
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Search,
                TargetPath = MakeRelative(root, baseDir),
                Summary = "Search failed",
                Output = $"Error searching files: {_redactor.Redact(ex.Message)}"
            };
        }
    }

    private async Task<ToolExecutionOutcome> ExecuteGitDiffAsync(JsonObject args, string root, CancellationToken cancellationToken)
    {
        var rawPath = GetString(args, "path");
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return await ExecuteGitAsync(["diff", "--stat"], root, AgentStepKind.Git, "Inspected git diff", cancellationToken);
        }

        if (!TryResolveWithinWorkspace(root, rawPath, out var full, out var err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Git, Summary = "Access denied", Output = err };
        }

        var rel = MakeRelative(root, full);
        return await ExecuteGitAsync(["diff", "--", rel], root, AgentStepKind.Git, "Inspected git diff", cancellationToken);
    }

    private static ToolExecutionOutcome RemoteSftpUnavailableOutcome(AgentStepKind kind, string hostLabel)
        => new()
        {
            IsError = true,
            StepKind = kind,
            Summary = "SFTP unavailable",
            Output = $"SFTP connection to SSH host '{hostLabel}' failed (unable to authenticate or connect). Check SSH key settings or use run_command."
        };

    private async Task<ToolExecutionOutcome> ExecuteRemoteGitCommandAsync(
        SshHostConfig host,
        string command,
        string summary,
        CancellationToken ct)
    {
        var gitArgs = new JsonObject { ["command"] = command };
        var res = await ExecuteCommandAsync(gitArgs, string.Empty, HostMode.Ssh, host, ct);
        res.StepKind = AgentStepKind.Git;
        if (!res.IsError)
        {
            res.Summary = summary;
        }
        return res;
    }

    private async Task<ToolExecutionOutcome?> ExecuteRemoteReadFileAsync(JsonObject args, SshHostConfig host, CancellationToken ct)
    {
        var rawPath = GetString(args, "path");
        if (!SshSessionPool.TryResolveRemotePathWithinBase(host.DefaultRemotePath, rawPath, allowBaseRoot: false, out _, out var pathErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, TargetPath = rawPath, Summary = $"Blocked remote path {rawPath}", Output = pathErr };
        }
        var (handled, exists, content, err) = await _sshPool.TryReadFileAsync(host, rawPath, ct);
        if (!handled) return null;
        if (!string.IsNullOrEmpty(err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, TargetPath = rawPath, Summary = $"Read failed {rawPath}", Output = _redactor.Redact(err) };
        }
        if (!exists)
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Read, TargetPath = rawPath, Summary = $"Missing {rawPath}", Output = $"Remote file not found: {rawPath}" };
        }

        var lines = content.Replace("\r\n", "\n").Split('\n');
        var start = Math.Max(1, GetInt(args, "start_line", 1));
        var end = GetInt(args, "end_line", lines.Length);
        if (end <= 0 || end > lines.Length) end = lines.Length;
        start = Math.Min(start, Math.Max(1, end));

        var sb = new StringBuilder();
        for (var i = start; i <= end; i++) sb.AppendLine($"{i}: {lines[i - 1]}");
        var output = sb.Length > 32_000 ? sb.ToString(0, 32_000) + "\n...[truncated]" : sb.ToString();
        return new ToolExecutionOutcome
        {
            StepKind = AgentStepKind.Read,
            TargetPath = rawPath,
            LineRange = $"#L{start}-{end}",
            Summary = $"Analyzed {Path.GetFileName(rawPath)} (SFTP)",
            Output = output
        };
    }

    private async Task<ToolExecutionOutcome?> ExecuteRemoteWriteFileAsync(JsonObject args, SshHostConfig host, CancellationToken ct)
    {
        var rawPath = GetString(args, "path");
        var content = GetString(args, "content");
        if (!SshSessionPool.TryResolveRemotePathWithinBase(host.DefaultRemotePath, rawPath, allowBaseRoot: false, out _, out var pathErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Blocked remote path {rawPath}", Output = pathErr };
        }
        var (readHandled, exists, before, readErr) = await _sshPool.TryReadFileAsync(host, rawPath, ct);
        if (!readHandled) return null;
        if (!string.IsNullOrEmpty(readErr))
        {
            // Batalkan write bila gagal membaca file remote agar tidak menimpa file yang sudah ada
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Edit,
                TargetPath = rawPath,
                Summary = $"Read failed before write {Path.GetFileName(rawPath)}",
                Output = $"Aborted write to avoid overwriting remote file after read error: {_redactor.Redact(readErr)}"
            };
        }

        var isNew = !exists;
        var (writeHandled, writeErr) = await _sshPool.TryWriteFileAsync(host, rawPath, content, ct);
        if (!writeHandled) return null;
        if (!string.IsNullOrEmpty(writeErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Write failed {rawPath}", Output = _redactor.Redact(writeErr) };
        }
        var diff = UnifiedDiffBuilder.Build(rawPath, rawPath, isNew ? string.Empty : before, content, isNew);
        return new ToolExecutionOutcome
        {
            StepKind = AgentStepKind.Edit,
            TargetPath = rawPath,
            Summary = $"{(isNew ? "Created" : "Edited")} {Path.GetFileName(rawPath)} (SFTP)",
            Output = $"Wrote {content.Length} chars to remote {rawPath} (+{diff.AddedLines} -{diff.RemovedLines}).",
            Diff = diff
        };
    }

    private async Task<ToolExecutionOutcome?> ExecuteRemoteEditFileAsync(JsonObject args, SshHostConfig host, CancellationToken ct)
    {
        var rawPath = GetString(args, "path");
        var target = GetString(args, "target");
        var replacement = GetString(args, "replacement");
        var replaceAll = GetBool(args, "replace_all", fallback: false);
        if (!SshSessionPool.TryResolveRemotePathWithinBase(host.DefaultRemotePath, rawPath, allowBaseRoot: false, out _, out var pathErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Blocked remote path {rawPath}", Output = pathErr };
        }
        var (readHandled, exists, before, readErr) = await _sshPool.TryReadFileAsync(host, rawPath, ct);
        if (!readHandled) return null;
        if (!string.IsNullOrEmpty(readErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Read failed {rawPath}", Output = _redactor.Redact(readErr) };
        }
        if (!exists)
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Missing {rawPath}", Output = $"Remote file not found: {rawPath}" };
        }
        if (string.IsNullOrEmpty(target))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = "Invalid edit target", Output = "Error: 'target' argument must be a non-empty string for edit_file." };
        }
        var matchCount = CountOccurrences(before, target);
        if (matchCount == 0)
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = "Edit target not found", Output = $"Target text not found in remote {rawPath}." };
        }
        if (matchCount > 1 && !replaceAll)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Edit,
                TargetPath = rawPath,
                Summary = $"Ambiguous edit target ({matchCount} matches) in {Path.GetFileName(rawPath)}",
                Output = $"Error: Target string appears {matchCount} times in remote '{rawPath}'. Provide more surrounding context to make the match unique, or pass \"replace_all\": true to replace all occurrences."
            };
        }
        var after = before.Replace(target, replacement, StringComparison.Ordinal);
        var (writeHandled, writeErr) = await _sshPool.TryWriteFileAsync(host, rawPath, after, ct);
        if (!writeHandled) return null;
        if (!string.IsNullOrEmpty(writeErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Edit, TargetPath = rawPath, Summary = $"Edit failed {rawPath}", Output = _redactor.Redact(writeErr) };
        }
        var diff = UnifiedDiffBuilder.Build(rawPath, rawPath, before, after, isNewFile: false);
        return new ToolExecutionOutcome
        {
            StepKind = AgentStepKind.Edit,
            TargetPath = rawPath,
            Summary = $"Edited {Path.GetFileName(rawPath)} (SFTP)",
            Output = $"Updated remote {rawPath} (+{diff.AddedLines} -{diff.RemovedLines}).",
            Diff = diff
        };
    }

    private async Task<ToolExecutionOutcome?> ExecuteRemoteListDirectoryAsync(JsonObject args, SshHostConfig host, CancellationToken ct)
    {
        var rawPath = GetString(args, "path");
        if (!SshSessionPool.TryResolveRemotePathWithinBase(host.DefaultRemotePath, rawPath, allowBaseRoot: true, out _, out var pathErr))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, TargetPath = rawPath, Summary = $"Blocked remote path {rawPath}", Output = pathErr };
        }
        var (handled, items, err) = await _sshPool.TryListDirectoryAsync(host, rawPath, ct);
        if (!handled) return null;
        if (!string.IsNullOrEmpty(err))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Search, TargetPath = rawPath, Summary = "List failed", Output = _redactor.Redact(err) };
        }
        return new ToolExecutionOutcome
        {
            StepKind = AgentStepKind.Search,
            TargetPath = rawPath,
            Summary = $"Listed {items.Count} remote items (SFTP)",
            Output = items.Count == 0 ? "(empty directory)" : string.Join(Environment.NewLine, items)
        };
    }

    private async Task<ToolExecutionOutcome> ExecuteCommandAsync(
        JsonObject args,
        string root,
        HostMode hostMode,
        SshHostConfig? sshHost,
        CancellationToken cancellationToken)
    {
        var command = GetString(args, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Command, Summary = "Empty command", Output = "No command provided." };
        }

        var shortCmd = command.Length > 48 ? command[..48] + "..." : command;

        ProcessStartInfo psi;
        if (hostMode == HostMode.Ssh && sshHost is not null && !string.IsNullOrWhiteSpace(sshHost.Host))
        {
            // Prioritaskan pool SSH.NET persisten; fallback ke ssh.exe bila key tidak didukung atau gagal
            var (handled, exitCode, sshOut, sshErr) = await _sshPool.TryRunCommandAsync(sshHost, command, cancellationToken);
            if (handled)
            {
                var combinedSsh = _redactor.Redact(string.IsNullOrWhiteSpace(sshErr) ? sshOut : $"{sshOut}\n[stderr]\n{sshErr}".Trim());
                if (combinedSsh.Length > 24_000) combinedSsh = combinedSsh[..24_000] + "\n...[truncated]";
                return new ToolExecutionOutcome
                {
                    IsError = exitCode != 0,
                    StepKind = AgentStepKind.Command,
                    Summary = $"Ran {shortCmd} (SSH)",
                    Output = $"Exit code: {exitCode}\n{combinedSsh}".Trim()
                };
            }

            try
            {
                psi = BuildSshStartInfo(sshHost, command);
            }
            catch (ArgumentException ex)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Command,
                    Summary = "Invalid SSH host configuration",
                    Output = _redactor.Redact(ex.Message)
                };
            }
        }
        else
        {
            psi = new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = Directory.Exists(root) ? root : AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = AgentStepKind.Command,
                Summary = $"Cancelled {shortCmd}",
                Output = "Command cancelled or timed out."
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                return new ToolExecutionOutcome
                {
                    IsError = true,
                    StepKind = AgentStepKind.Command,
                    Summary = $"Failed {shortCmd}",
                    Output = "Failed to start command process."
                };
            }

            // Gunakan timeoutCts.Token pada ReadToEndAsync dan WaitForExitAsync agar child yang mewarisi pipe tidak menggantung selamanya
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(timeoutCts.Token));

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = _redactor.Redact(string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n[stderr]\n{stderr}".Trim());
            if (combined.Length > 24_000) combined = combined[..24_000] + "\n...[truncated]";

            return new ToolExecutionOutcome
            {
                IsError = proc.ExitCode != 0,
                StepKind = AgentStepKind.Command,
                Summary = $"Ran {shortCmd}",
                Output = $"Exit code: {proc.ExitCode}\n{combined}".Trim()
            };
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Command, Summary = $"Cancelled {shortCmd}", Output = "Command cancelled or timed out." };
        }
        catch (Exception ex)
        {
            TryKillProcessTree(proc);
            return new ToolExecutionOutcome { IsError = true, StepKind = AgentStepKind.Command, Summary = $"Failed {shortCmd}", Output = _redactor.Redact(ex.Message) };
        }
        finally
        {
            if (proc is not null)
            {
                TryKillProcessTree(proc);
                proc.Dispose();
            }
        }
    }

    private static void TryKillProcessTree(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
    }

    private async Task<ToolExecutionOutcome> ExecuteGitAsync(
        IEnumerable<string> gitArgs,
        string root,
        AgentStepKind kind,
        string summary,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = Directory.Exists(root) ? root : AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in gitArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = kind,
                Summary = $"Cancelled {summary}",
                Output = "Git operation cancelled or timed out."
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                return new ToolExecutionOutcome { IsError = true, StepKind = kind, Summary = summary, Output = "Failed to start git." };
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = _redactor.Redact(string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : $"{stdout}\n{stderr}".Trim());
            return new ToolExecutionOutcome
            {
                IsError = proc.ExitCode != 0,
                StepKind = kind,
                Summary = summary,
                Output = combined
            };
        }
        catch (OperationCanceledException)
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
            }
            return new ToolExecutionOutcome
            {
                IsError = true,
                StepKind = kind,
                Summary = $"Cancelled {summary}",
                Output = "Git operation cancelled or timed out."
            };
        }
        catch (Exception ex)
        {
            return new ToolExecutionOutcome { IsError = true, StepKind = kind, Summary = summary, Output = _redactor.Redact(ex.Message) };
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(1500);
                    }
                }
                catch { }
                proc.Dispose();
            }
        }
    }

    public static IEnumerable<string> EnumerateWorkspaceFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        var canonicalRoot = ResolveCanonicalPath(Path.GetFullPath(root));
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(root));
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string[] dirs;
            try { dirs = Directory.GetDirectories(current); }
            catch { continue; }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                if (IgnoredDirs.Contains(name)) continue;
                if (IsSymbolicLinkOrJunction(dir)) continue;

                var resolvedDir = ResolveCanonicalPath(dir);
                if (!IsPathWithinRoot(canonicalRoot, resolvedDir)) continue;

                stack.Push(dir);
            }

            string[] files;
            try { files = Directory.GetFiles(current); }
            catch { continue; }

            foreach (var f in files)
            {
                if (IsSymbolicLinkOrJunction(f)) continue;
                if (HasHardLinkOutsideWorkspace(f, canonicalRoot)) continue;
                yield return f;
            }
        }
    }

    internal static ProcessStartInfo BuildSshStartInfo(SshHostConfig sshHost, string command)
    {
        var host = (sshHost.Host ?? string.Empty).Trim();
        var user = (sshHost.Username ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(host) || host.StartsWith('-'))
        {
            throw new ArgumentException("SSH host cannot be empty or start with '-'.", nameof(sshHost));
        }
        if (user.StartsWith('-'))
        {
            throw new ArgumentException("SSH username cannot start with '-'.", nameof(sshHost));
        }

        var psi = new ProcessStartInfo("ssh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var port = Math.Clamp(sshHost.Port, 1, 65535);
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(port.ToString());
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=10");

        if (!string.IsNullOrWhiteSpace(sshHost.IdentityFile))
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(sshHost.IdentityFile.Trim());
        }

        var target = string.IsNullOrWhiteSpace(user)
            ? host
            : $"{user}@{host}";
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(target);

        var quotedDir = QuotePosixRemotePath(sshHost.DefaultRemotePath);
        psi.ArgumentList.Add($"cd {quotedDir} && {command}");
        return psi;
    }

    internal static string QuotePosixRemotePath(string? remotePath)
    {
        var trimmed = (remotePath ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "~")
        {
            return "~";
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
        {
            return "~/" + QuotePosixSingle(trimmed[2..]);
        }

        return QuotePosixSingle(trimmed);
    }

    private static string QuotePosixSingle(string value)
        => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool HasAlternateDataStream(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        // Izinkan ':' hanya sebagai prefix huruf drive Windows (mis. C:\)
        var startIdx = (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') ? 2 : 0;
        return path.IndexOf(':', startIdx) >= 0;
    }

    private static bool HasReservedWindowsDeviceName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg.Length == 2 && char.IsAsciiLetter(seg[0]) && seg[1] == ':')
            {
                continue;
            }

            // Buang spasi/titik di akhir dan ekstensi (mis. "CON.txt" -> "CON")
            var trimmed = seg.TrimEnd(' ', '.');
            if (trimmed.Length == 0) continue;

            var dotIdx = trimmed.IndexOf('.');
            var baseName = dotIdx >= 0 ? trimmed[..dotIdx] : trimmed;
            if (ReservedWindowsDeviceNames.Contains(baseName))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountOccurrences(string source, string value)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(value)) return 0;
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    internal static bool TryResolveWithinWorkspace(string root, string rawPath, out string fullPath, out string errorMessage)
    {
        fullPath = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(root))
        {
            errorMessage = "Access denied: no active workspace root is selected.";
            return false;
        }

        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var canonicalRoot = ResolveCanonicalPath(fullRoot);

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            fullPath = fullRoot;
            return true;
        }

        if (HasAlternateDataStream(rawPath))
        {
            errorMessage = $"Access denied: path '{rawPath}' contains an alternate data stream specifier (':').";
            return false;
        }

        if (HasReservedWindowsDeviceName(rawPath))
        {
            errorMessage = $"Access denied: path '{rawPath}' uses a reserved Windows device name.";
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(fullRoot, rawPath));
        }
        catch (Exception ex)
        {
            errorMessage = $"Access denied: invalid path '{rawPath}': {ex.Message}";
            return false;
        }

        if (HasAlternateDataStream(candidate))
        {
            errorMessage = $"Access denied: path '{rawPath}' contains an alternate data stream specifier (':').";
            return false;
        }

        var matchedRoot = IsPathWithinRoot(fullRoot, candidate)
            ? fullRoot
            : (IsPathWithinRoot(canonicalRoot, candidate) ? canonicalRoot : null);

        if (matchedRoot is null)
        {
            errorMessage = $"Access denied: path '{rawPath}' is outside the active workspace.";
            return false;
        }

        // Validasi setiap komponen path mulai dari canonicalRoot agar workspace root berupa symlink/junction tidak false-deny
        var relative = Path.GetRelativePath(matchedRoot, candidate);
        if (!string.IsNullOrEmpty(relative) && relative != ".")
        {
            if (HasReservedWindowsDeviceName(relative))
            {
                errorMessage = $"Access denied: path '{rawPath}' resolves to a reserved Windows device name.";
                return false;
            }

            var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var probe = canonicalRoot;
            foreach (var part in parts)
            {
                probe = Path.Combine(probe, part);
                if (!File.Exists(probe) && !Directory.Exists(probe) && !IsSymbolicLinkOrJunction(probe))
                {
                    break;
                }

                if (IsSymbolicLinkOrJunction(probe))
                {
                    errorMessage = $"Access denied: path '{rawPath}' traverses a symbolic link or directory junction inside the workspace.";
                    return false;
                }

                var canonicalProbe = ResolveCanonicalPath(probe);
                if (!IsPathWithinRoot(canonicalRoot, canonicalProbe))
                {
                    errorMessage = $"Access denied: path '{rawPath}' resolves outside the active workspace.";
                    return false;
                }

                if (File.Exists(probe) && HasHardLinkOutsideWorkspace(probe, canonicalRoot))
                {
                    errorMessage = $"Access denied: path '{rawPath}' is hard-linked to a file outside the active workspace.";
                    return false;
                }
            }
        }

        fullPath = candidate;
        return true;
    }

    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorMoreData = 234;
    private const int ErrorHandleEof = 38;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileNameW(
        string lpFileName,
        uint dwFlags,
        ref uint stringLength,
        [Out] char[] linkName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileNameW(
        IntPtr hFindStream,
        ref uint stringLength,
        [Out] char[] linkName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    private static string StripExtendedPathPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }
        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }
        return path;
    }

    // Mendeteksi NTFS hard link yang memiliki tautan di luar workspace (hard link internal dalam workspace tetap diizinkan)
    internal static bool HasHardLinkOutsideWorkspace(string fullFilePath, string canonicalRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var handle = CreateFileW(
                fullFilePath,
                0,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var info))
            {
                return false;
            }

            if (info.NumberOfLinks <= 1)
            {
                return false;
            }

            var pathRoot = Path.GetPathRoot(fullFilePath);
            if (string.IsNullOrWhiteSpace(pathRoot))
            {
                return true;
            }
            var drivePrefix = pathRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var buffer = new char[1024];
            var len = (uint)buffer.Length;
            var findHandle = FindFirstFileNameW(fullFilePath, 0, ref len, buffer);

            if (findHandle == InvalidHandleValue && Marshal.GetLastWin32Error() == ErrorMoreData && len > 0)
            {
                buffer = new char[Math.Max((int)len + 16, 2048)];
                len = (uint)buffer.Length;
                findHandle = FindFirstFileNameW(fullFilePath, 0, ref len, buffer);
            }

            if (findHandle == InvalidHandleValue)
            {
                // Fail-closed: file memiliki >1 hard link tetapi daftar tautannya tidak dapat diverifikasi
                return true;
            }

            try
            {
                uint verifiedLinks = 0;
                while (true)
                {
                    var nullIdx = Array.IndexOf(buffer, '\0');
                    var strLen = nullIdx >= 0 ? nullIdx : (int)Math.Min(len, (uint)buffer.Length);
                    var relativeToVolume = new string(buffer, 0, strLen);
                    if (string.IsNullOrWhiteSpace(relativeToVolume))
                    {
                        return true;
                    }

                    var combined = relativeToVolume.StartsWith('\\')
                        ? drivePrefix + relativeToVolume
                        : Path.Combine(pathRoot, relativeToVolume);

                    var linkFullPath = ResolveCanonicalPath(Path.GetFullPath(combined));
                    if (!IsPathWithinRoot(canonicalRoot, linkFullPath))
                    {
                        return true;
                    }

                    verifiedLinks++;

                    len = (uint)buffer.Length;
                    if (!FindNextFileNameW(findHandle, ref len, buffer))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err == ErrorMoreData && len > 0)
                        {
                            buffer = new char[Math.Max((int)len + 16, buffer.Length * 2)];
                            len = (uint)buffer.Length;
                            if (!FindNextFileNameW(findHandle, ref len, buffer))
                            {
                                var retryErr = Marshal.GetLastWin32Error();
                                if (retryErr == ErrorHandleEof) break;
                                return true;
                            }
                            continue;
                        }

                        if (err == ErrorHandleEof)
                        {
                            break;
                        }

                        return true;
                    }
                }

                // Pastikan seluruh hard link yang dilaporkan NTFS telah terverifikasi berada di dalam workspace
                return verifiedLinks < info.NumberOfLinks;
            }
            finally
            {
                FindClose(findHandle);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPathWithinRoot(string normalizedRoot, string normalizedCandidate)
    {
        var cleanRoot = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cleanCandidate = normalizedCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cleanCandidate.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rootPrefix = cleanRoot + Path.DirectorySeparatorChar;
        return cleanCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSymbolicLinkOrJunction(string path)
    {
        try
        {
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }

            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            // Fallback bila atribut ReparsePoint menunjuk target tautan (tidak mengganggu placeholder cloud OneDrive yang tidak punya LinkTarget)
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                try
                {
                    var target = Directory.Exists(path)
                        ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                        : File.ResolveLinkTarget(path, returnFinalTarget: true);
                    if (target is not null)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Reparse point rusak/dangling — tolak demi keamanan
                    return true;
                }
            }
        }
        catch
        {
            // Path belum ada di disk
        }

        return false;
    }

    private static string ResolveCanonicalPath(string fullPath)
    {
        if (OperatingSystem.IsWindows() && (Directory.Exists(fullPath) || File.Exists(fullPath)))
        {
            try
            {
                using var handle = CreateFileW(
                    fullPath,
                    0,
                    FileShareAll,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics,
                    IntPtr.Zero);

                if (!handle.IsInvalid)
                {
                    var buffer = new char[512];
                    var len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
                    if (len > buffer.Length)
                    {
                        buffer = new char[len + 1];
                        len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
                    }

                    if (len > 0 && len < buffer.Length)
                    {
                        var resolved = StripExtendedPathPrefix(new string(buffer, 0, (int)len));
                        return Path.GetFullPath(resolved).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                }
            }
            catch
            {
                // Fallback ke ResolveLinkTarget di bawah
            }
        }

        try
        {
            if (Directory.Exists(fullPath))
            {
                var target = Directory.ResolveLinkTarget(fullPath, returnFinalTarget: true);
                if (target is not null)
                {
                    return Path.GetFullPath(target.FullName).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
            }
            else if (File.Exists(fullPath))
            {
                var target = File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
                if (target is not null)
                {
                    return Path.GetFullPath(target.FullName).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
            }
        }
        catch
        {
            // Fallback ke fullPath
        }

        return Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string MakeRelative(string root, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(root)) return fullPath;
        try { return Path.GetRelativePath(root, fullPath).Replace('\\', '/'); }
        catch { return fullPath; }
    }

    private static string GetString(JsonObject obj, string key)
        => obj[key]?.ToString() ?? string.Empty;

    private static bool GetBool(JsonObject obj, string key, bool fallback = false)
    {
        var node = obj[key];
        if (node is null) return fallback;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out var b)) return b;
            if (val.TryGetValue<int>(out var i)) return i != 0;
            if (val.TryGetValue<string>(out var s))
            {
                var trimmed = s.Trim();
                if (bool.TryParse(trimmed, out var parsed)) return parsed;
                if (trimmed == "1") return true;
                if (trimmed == "0") return false;
            }
        }
        return fallback;
    }

    private static int GetInt(JsonObject obj, string key, int fallback)
    {
        var node = obj[key];
        if (node is null) return fallback;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            if (val.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
            }
            if (val.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var parsed)) return parsed;
        }
        return fallback;
    }
}
