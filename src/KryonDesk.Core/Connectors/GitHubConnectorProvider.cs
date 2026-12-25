using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KryonDesk.Core.Models;
using KryonDesk.Core.Security;
using KryonDesk.Core.SystemServices;

namespace KryonDesk.Core.Connectors;

// Built-in native Connector untuk GitHub REST API v3 (autentikasi Personal Access Token terenkripsi DPAPI)
public sealed class GitHubConnectorProvider : IConnectorProvider
{
    private const string ApiBase = "https://api.github.com";
    private readonly HttpClient _http;

    public GitHubConnectorProvider(HttpClient http)
    {
        _http = http;
    }

    public ConnectorKind Kind => ConnectorKind.GitHub;
    public string DefaultId => "github";
    public string Name => "GitHub";
    public string Handle => "@GitHub";
    public string Description => "Inspect repositories, read files, track issues & pull requests, and manage branches or releases.";
    public string MarketplaceGroup => "Developer";
    public string IconName => "connector-github";
    public ConnectorAuthKind AuthKind => ConnectorAuthKind.ApiToken;

    public IReadOnlyList<ConnectorActionDefinition> Actions { get; } =
    [
        // Read actions
        new()
        {
            Name = "get_me",
            Title = "Get authenticated user profile",
            Description = "Get details of the authenticated GitHub user account.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{}}"
        },
        new()
        {
            Name = "list_repositories",
            Title = "List repositories",
            Description = "List repositories accessible to the authenticated GitHub account.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"per_page\":{\"type\":\"integer\",\"description\":\"Max repos (default 20, max 100)\"},\"sort\":{\"type\":\"string\",\"description\":\"updated, created, pushed, or full_name\"}}}"
        },
        new()
        {
            Name = "get_file_contents",
            Title = "Get file or directory contents",
            Description = "Read a file or list a directory in a GitHub repository.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"path\":{\"type\":\"string\",\"description\":\"Relative file or directory path\"},\"ref\":{\"type\":\"string\",\"description\":\"Optional branch, tag, or commit SHA\"}},\"required\":[\"owner\",\"repo\",\"path\"]}"
        },
        new()
        {
            Name = "list_issues",
            Title = "List issues",
            Description = "List issues in a GitHub repository.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"state\":{\"type\":\"string\",\"description\":\"open, closed, or all\"},\"per_page\":{\"type\":\"integer\"}},\"required\":[\"owner\",\"repo\"]}"
        },
        new()
        {
            Name = "list_pull_requests",
            Title = "List pull requests",
            Description = "List pull requests in a GitHub repository.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"state\":{\"type\":\"string\",\"description\":\"open, closed, or all\"},\"per_page\":{\"type\":\"integer\"}},\"required\":[\"owner\",\"repo\"]}"
        },
        new()
        {
            Name = "list_releases",
            Title = "List releases",
            Description = "List GitHub releases for a repository.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"per_page\":{\"type\":\"integer\"}},\"required\":[\"owner\",\"repo\"]}"
        },
        new()
        {
            Name = "list_workflow_runs",
            Title = "List Actions workflow runs",
            Description = "List recent GitHub Actions workflow runs for a repository.",
            Category = ConnectorActionCategory.Read,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"per_page\":{\"type\":\"integer\"}},\"required\":[\"owner\",\"repo\"]}"
        },

        // Write / delete actions
        new()
        {
            Name = "create_issue",
            Title = "Create issue",
            Description = "Create a new issue in a GitHub repository.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"title\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"}},\"required\":[\"owner\",\"repo\",\"title\"]}"
        },
        new()
        {
            Name = "add_issue_comment",
            Title = "Add comment to issue or pull request",
            Description = "Post a comment on an existing issue or pull request.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"issue_number\":{\"type\":\"integer\"},\"body\":{\"type\":\"string\"}},\"required\":[\"owner\",\"repo\",\"issue_number\",\"body\"]}"
        },
        new()
        {
            Name = "create_branch",
            Title = "Create branch",
            Description = "Create a new branch from a source branch or commit SHA.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"branch\":{\"type\":\"string\"},\"from_branch\":{\"type\":\"string\"}},\"required\":[\"owner\",\"repo\",\"branch\"]}"
        },
        new()
        {
            Name = "create_or_update_file",
            Title = "Create or update file",
            Description = "Create or update a file directly in a GitHub repository branch.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"},\"branch\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"sha\":{\"type\":\"string\",\"description\":\"Required when updating an existing file\"}},\"required\":[\"owner\",\"repo\",\"path\",\"branch\",\"message\",\"content\"]}"
        },
        new()
        {
            Name = "delete_file",
            Title = "Delete file",
            Description = "Delete a file from a GitHub repository branch.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"},\"branch\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"},\"sha\":{\"type\":\"string\"}},\"required\":[\"owner\",\"repo\",\"path\",\"branch\",\"message\",\"sha\"]}"
        },
        new()
        {
            Name = "create_pull_request",
            Title = "Open new pull request",
            Description = "Create a pull request between two branches in a repository.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"owner\":{\"type\":\"string\"},\"repo\":{\"type\":\"string\"},\"title\":{\"type\":\"string\"},\"head\":{\"type\":\"string\"},\"base\":{\"type\":\"string\"},\"body\":{\"type\":\"string\"}},\"required\":[\"owner\",\"repo\",\"title\",\"head\",\"base\"]}"
        },
        new()
        {
            Name = "create_repository",
            Title = "Create repository",
            Description = "Create a new repository under the authenticated GitHub user.",
            Category = ConnectorActionCategory.WriteDelete,
            InputSchemaJson = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"},\"description\":{\"type\":\"string\"},\"private\":{\"type\":\"boolean\"},\"auto_init\":{\"type\":\"boolean\"}},\"required\":[\"name\"]}"
        }
    ];

    public async Task<ConnectorTestResult> TestConnectionAsync(ConnectorConfig config, CancellationToken cancellationToken = default)
    {
        var token = ResolveToken(config);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ConnectorTestResult(false, string.Empty, "GitHub Personal Access Token is required.");
        }

        var (ok, body, status) = await SendAsync(HttpMethod.Get, "/user", token, null, cancellationToken);
        if (!ok)
        {
            return new ConnectorTestResult(false, string.Empty, $"GitHub auth failed ({status}): {Truncate(body, 220)}");
        }

        try
        {
            var node = JsonNode.Parse(body);
            var login = node?["login"]?.GetValue<string>() ?? "GitHub User";
            var name = node?["name"]?.GetValue<string>();
            var label = string.IsNullOrWhiteSpace(name) ? $"@{login}" : $"{name} (@{login})";
            return new ConnectorTestResult(true, label, $"Connected as {label}");
        }
        catch
        {
            return new ConnectorTestResult(true, "GitHub", "Connected to GitHub API.");
        }
    }

    public async Task<ConnectorExecutionResult> ExecuteActionAsync(
        ConnectorConfig config,
        string actionName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        var token = ResolveToken(config);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new ConnectorExecutionResult(true, "GitHub connector is not configured with a Personal Access Token.");
        }

        try
        {
            return actionName.Trim().ToLowerInvariant() switch
            {
                "get_me" => await RunSimpleGetAsync("/user", token, cancellationToken),
                "list_repositories" => await ListRepositoriesAsync(token, arguments, cancellationToken),
                "get_file_contents" => await GetFileContentsAsync(token, arguments, cancellationToken),
                "list_issues" => await ListIssuesAsync(token, arguments, cancellationToken),
                "list_pull_requests" => await ListPullRequestsAsync(token, arguments, cancellationToken),
                "list_releases" => await ListReleasesAsync(token, arguments, cancellationToken),
                "list_workflow_runs" => await ListWorkflowRunsAsync(token, arguments, cancellationToken),
                "create_issue" => await CreateIssueAsync(token, arguments, cancellationToken),
                "add_issue_comment" => await AddIssueCommentAsync(token, arguments, cancellationToken),
                "create_branch" => await CreateBranchAsync(token, arguments, cancellationToken),
                "create_or_update_file" => await CreateOrUpdateFileAsync(token, arguments, cancellationToken),
                "delete_file" => await DeleteFileAsync(token, arguments, cancellationToken),
                "create_pull_request" => await CreatePullRequestAsync(token, arguments, cancellationToken),
                "create_repository" => await CreateRepositoryAsync(token, arguments, cancellationToken),
                _ => new ConnectorExecutionResult(true, $"Unknown GitHub action: '{actionName}'.")
            };
        }
        catch (Exception ex)
        {
            return new ConnectorExecutionResult(true, $"GitHub action '{actionName}' failed: {ex.Message}");
        }
    }

    private async Task<ConnectorExecutionResult> RunSimpleGetAsync(string path, string token, CancellationToken ct)
    {
        var (ok, body, status) = await SendAsync(HttpMethod.Get, path, token, null, ct);
        return ok
            ? new ConnectorExecutionResult(false, Truncate(body, 16000))
            : new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1500)}");
    }

    private async Task<ConnectorExecutionResult> ListRepositoriesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var perPage = Math.Clamp(GetInt(args, "per_page", 20), 1, 100);
        var sort = Uri.EscapeDataString(GetString(args, "sort", "updated"));
        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/user/repos?per_page={perPage}&sort={sort}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var arr = JsonNode.Parse(body) as JsonArray;
        if (arr is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            var fullName = item?["full_name"]?.GetValue<string>() ?? "";
            var isPrivate = item?["private"]?.GetValue<bool>() == true ? "private" : "public";
            var branch = item?["default_branch"]?.GetValue<string>() ?? "main";
            var desc = item?["description"]?.GetValue<string>() ?? "";
            sb.AppendLine($"- {fullName} [{isPrivate}, default: {branch}] {(string.IsNullOrWhiteSpace(desc) ? "" : "— " + desc)}".TrimEnd());
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No repositories found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> GetFileContentsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var path = GetString(args, "path", "").TrimStart('/');
        var refName = GetString(args, "ref", "");
        var query = string.IsNullOrWhiteSpace(refName) ? "" : $"?ref={Uri.EscapeDataString(refName)}";
        var encodedPath = ConnectorPathValidator.ValidateAndEncodePath(path, "path", allowEmpty: true);

        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/contents/{encodedPath}{query}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var parsed = JsonNode.Parse(body);
        if (parsed is JsonArray dirArr)
        {
            var sb = new StringBuilder();
            foreach (var entry in dirArr)
            {
                var type = entry?["type"]?.GetValue<string>() ?? "file";
                var name = entry?["name"]?.GetValue<string>() ?? "";
                var sha = entry?["sha"]?.GetValue<string>() ?? "";
                sb.AppendLine($"[{type}] {name} (sha: {sha})");
            }
            return new ConnectorExecutionResult(false, sb.ToString().TrimEnd());
        }

        var contentB64 = parsed?["content"]?.GetValue<string>();
        var fileSha = parsed?["sha"]?.GetValue<string>() ?? "";
        if (!string.IsNullOrWhiteSpace(contentB64))
        {
            var clean = contentB64.Replace("\n", "").Replace("\r", "");
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(clean));
            return new ConnectorExecutionResult(false, $"SHA: {fileSha}\n---\n{Truncate(decoded, 24000)}");
        }

        return new ConnectorExecutionResult(false, Truncate(body, 16000));
    }

    private async Task<ConnectorExecutionResult> ListIssuesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var state = Uri.EscapeDataString(GetString(args, "state", "open"));
        var perPage = Math.Clamp(GetInt(args, "per_page", 20), 1, 100);
        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/issues?state={state}&per_page={perPage}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var arr = JsonNode.Parse(body) as JsonArray;
        if (arr is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            if (item?["pull_request"] is not null) continue;
            var num = item?["number"]?.GetValue<int>() ?? 0;
            var title = item?["title"]?.GetValue<string>() ?? "";
            var st = item?["state"]?.GetValue<string>() ?? "";
            sb.AppendLine($"#{num} [{st}] {title}");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No issues found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ListPullRequestsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var state = Uri.EscapeDataString(GetString(args, "state", "open"));
        var perPage = Math.Clamp(GetInt(args, "per_page", 20), 1, 100);
        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/pulls?state={state}&per_page={perPage}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var arr = JsonNode.Parse(body) as JsonArray;
        if (arr is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            var num = item?["number"]?.GetValue<int>() ?? 0;
            var title = item?["title"]?.GetValue<string>() ?? "";
            var st = item?["state"]?.GetValue<string>() ?? "";
            var head = item?["head"]?["ref"]?.GetValue<string>() ?? "";
            var baseRef = item?["base"]?["ref"]?.GetValue<string>() ?? "";
            sb.AppendLine($"PR #{num} [{st}] {title} ({head} -> {baseRef})");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No pull requests found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ListReleasesAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var perPage = Math.Clamp(GetInt(args, "per_page", 10), 1, 50);
        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/releases?per_page={perPage}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var arr = JsonNode.Parse(body) as JsonArray;
        if (arr is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var item in arr)
        {
            var tag = item?["tag_name"]?.GetValue<string>() ?? "";
            var name = item?["name"]?.GetValue<string>() ?? "";
            var published = item?["published_at"]?.GetValue<string>() ?? "";
            sb.AppendLine($"- {tag} | {name} ({published})");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No releases found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> ListWorkflowRunsAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var perPage = Math.Clamp(GetInt(args, "per_page", 10), 1, 50);
        var (ok, body, status) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/actions/runs?per_page={perPage}", token, null, ct);
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1200)}");

        var runs = JsonNode.Parse(body)?["workflow_runs"] as JsonArray;
        if (runs is null) return new ConnectorExecutionResult(false, Truncate(body, 12000));

        var sb = new StringBuilder();
        foreach (var run in runs)
        {
            var id = run?["id"]?.GetValue<long>() ?? 0;
            var name = run?["name"]?.GetValue<string>() ?? "";
            var statusText = run?["status"]?.GetValue<string>() ?? "";
            var conclusion = run?["conclusion"]?.GetValue<string>() ?? "pending";
            var branch = run?["head_branch"]?.GetValue<string>() ?? "";
            sb.AppendLine($"- Run #{id} [{statusText}/{conclusion}] {name} ({branch})");
        }
        return new ConnectorExecutionResult(false, sb.Length == 0 ? "No workflow runs found." : sb.ToString().TrimEnd());
    }

    private async Task<ConnectorExecutionResult> CreateIssueAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var payload = new JsonObject
        {
            ["title"] = RequireString(args, "title"),
            ["body"] = GetString(args, "body", "")
        };
        var (ok, body, status) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/issues", token, payload, ct);
        return FormatMutationResult(ok, status, body, "Issue created");
    }

    private async Task<ConnectorExecutionResult> AddIssueCommentAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var number = GetInt(args, "issue_number", 0);
        if (number <= 0) return new ConnectorExecutionResult(true, "issue_number must be > 0.");
        var payload = new JsonObject { ["body"] = RequireString(args, "body") };
        var (ok, body, status) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/issues/{number}/comments", token, payload, ct);
        return FormatMutationResult(ok, status, body, "Comment added");
    }

    private async Task<ConnectorExecutionResult> CreateBranchAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var branch = RequireString(args, "branch");
        var fromBranch = GetString(args, "from_branch", "");

        if (string.IsNullOrWhiteSpace(fromBranch))
        {
            var (repoOk, repoBody, repoStatus) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}", token, null, ct);
            if (!repoOk) return new ConnectorExecutionResult(true, $"Failed to read repo default branch (HTTP {repoStatus}): {Truncate(repoBody, 800)}");
            fromBranch = JsonNode.Parse(repoBody)?["default_branch"]?.GetValue<string>() ?? "main";
        }

        var encodedFromBranch = ConnectorPathValidator.ValidateAndEncodePath(fromBranch, "from_branch", allowEmpty: false);
        var (refOk, refBody, refStatus) = await SendAsync(HttpMethod.Get, $"/repos/{owner}/{repo}/git/ref/heads/{encodedFromBranch}", token, null, ct);
        if (!refOk) return new ConnectorExecutionResult(true, $"Source branch '{fromBranch}' not found (HTTP {refStatus}).");
        var sha = JsonNode.Parse(refBody)?["object"]?["sha"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(sha)) return new ConnectorExecutionResult(true, "Could not resolve source branch SHA.");

        var payload = new JsonObject
        {
            ["ref"] = $"refs/heads/{branch}",
            ["sha"] = sha
        };
        var (ok, body, status) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/git/refs", token, payload, ct);
        return FormatMutationResult(ok, status, body, $"Branch '{branch}' created from '{fromBranch}'");
    }

    private async Task<ConnectorExecutionResult> CreateOrUpdateFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var path = RequireString(args, "path").TrimStart('/');
        var encodedPath = ConnectorPathValidator.ValidateAndEncodePath(path, "path", allowEmpty: false);

        var payload = new JsonObject
        {
            ["message"] = RequireString(args, "message"),
            ["branch"] = RequireString(args, "branch"),
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(GetString(args, "content", "")))
        };
        var sha = GetString(args, "sha", "");
        if (!string.IsNullOrWhiteSpace(sha)) payload["sha"] = sha;

        var (ok, body, status) = await SendAsync(HttpMethod.Put, $"/repos/{owner}/{repo}/contents/{encodedPath}", token, payload, ct);
        return FormatMutationResult(ok, status, body, $"File '{path}' committed");
    }

    private async Task<ConnectorExecutionResult> DeleteFileAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var path = RequireString(args, "path").TrimStart('/');
        var encodedPath = ConnectorPathValidator.ValidateAndEncodePath(path, "path", allowEmpty: false);

        var payload = new JsonObject
        {
            ["message"] = RequireString(args, "message"),
            ["branch"] = RequireString(args, "branch"),
            ["sha"] = RequireString(args, "sha")
        };

        var (ok, body, status) = await SendAsync(HttpMethod.Delete, $"/repos/{owner}/{repo}/contents/{encodedPath}", token, payload, ct);
        return FormatMutationResult(ok, status, body, $"File '{path}' deleted");
    }

    private async Task<ConnectorExecutionResult> CreatePullRequestAsync(string token, JsonObject args, CancellationToken ct)
    {
        var owner = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "owner"), "owner");
        var repo = ConnectorPathValidator.ValidateAndEncodeSegment(RequireString(args, "repo"), "repo");
        var payload = new JsonObject
        {
            ["title"] = RequireString(args, "title"),
            ["head"] = RequireString(args, "head"),
            ["base"] = RequireString(args, "base"),
            ["body"] = GetString(args, "body", "")
        };
        var (ok, body, status) = await SendAsync(HttpMethod.Post, $"/repos/{owner}/{repo}/pulls", token, payload, ct);
        return FormatMutationResult(ok, status, body, "Pull request created");
    }

    private async Task<ConnectorExecutionResult> CreateRepositoryAsync(string token, JsonObject args, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["name"] = RequireString(args, "name"),
            ["description"] = GetString(args, "description", ""),
            ["private"] = GetBool(args, "private", true),
            ["auto_init"] = GetBool(args, "auto_init", false)
        };
        var (ok, body, status) = await SendAsync(HttpMethod.Post, "/user/repos", token, payload, ct);
        return FormatMutationResult(ok, status, body, "Repository created");
    }

    private async Task<(bool Ok, string Body, int StatusCode)> SendAsync(
        HttpMethod method,
        string relativePath,
        string token,
        JsonObject? payload,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, ApiBase + relativePath);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.ParseAdd($"KryonDesk/{GitHubUpdateService.CurrentVersion}");

        if (payload is not null)
        {
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return (resp.IsSuccessStatusCode, text, (int)resp.StatusCode);
    }

    private static ConnectorExecutionResult FormatMutationResult(bool ok, int status, string body, string successPrefix)
    {
        if (!ok) return new ConnectorExecutionResult(true, $"HTTP {status}: {Truncate(body, 1500)}");
        try
        {
            var node = JsonNode.Parse(body);
            var url = node?["html_url"]?.GetValue<string>() ?? node?["commit"]?["html_url"]?.GetValue<string>();
            return new ConnectorExecutionResult(false, string.IsNullOrWhiteSpace(url) ? $"{successPrefix}." : $"{successPrefix}: {url}");
        }
        catch
        {
            return new ConnectorExecutionResult(false, $"{successPrefix}.");
        }
    }

    private static string ResolveToken(ConnectorConfig config)
        => config.EncryptedSecrets.TryGetValue("token", out var enc) ? DpapiSecretStore.Decrypt(enc) : string.Empty;

    private static string RequireString(JsonObject args, string key)
    {
        var value = GetString(args, key, "");
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"Missing required parameter '{key}'.");
        return value;
    }

    private static string GetString(JsonObject args, string key, string fallback)
        => args[key]?.GetValue<string>()?.Trim() is { Length: > 0 } val ? val : fallback;

    private static int GetInt(JsonObject args, string key, int fallback)
    {
        try
        {
            var node = args[key];
            if (node is null) return fallback;
            if (node.GetValueKind() == JsonValueKind.Number) return node.GetValue<int>();
            return int.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
        }
        catch { return fallback; }
    }

    private static bool GetBool(JsonObject args, string key, bool fallback)
    {
        try
        {
            var node = args[key];
            if (node is null) return fallback;
            if (node.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return node.GetValue<bool>();
            return bool.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
        }
        catch { return fallback; }
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "\n...[truncated]";
}
