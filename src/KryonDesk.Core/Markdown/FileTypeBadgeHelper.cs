namespace KryonDesk.Core.Markdown;

// Metadata lencana ikon teks inline untuk referensi/link file di tampilan chat ala Antigravity
public readonly record struct FileTypeBadge(string Glyph, string ColorHex, string Label);

public static class FileTypeBadgeHelper
{
    public static FileTypeBadge Resolve(string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return new FileTypeBadge("◈", "#9a9aa6", "File");
        }

        // Bersihkan query string dan fragment (#L10-L20) sebelum membaca nama/ekstensi file
        var clean = fileNameOrPath.Trim();
        var hashIdx = clean.IndexOf('#');
        if (hashIdx >= 0) clean = clean[..hashIdx];
        var queryIdx = clean.IndexOf('?');
        if (queryIdx >= 0) clean = clean[..queryIdx];
        clean = clean.TrimEnd('/', '\\');

        // Jika terdapat nomor baris bergaya `file.cs:42`, buang suffix numerik di akhir
        var colonIdx = clean.LastIndexOf(':');
        if (colonIdx > 1)
        {
            var suffix = clean[(colonIdx + 1)..];
            if (suffix.Length > 0 && suffix.All(char.IsDigit))
            {
                clean = clean[..colonIdx];
            }
        }

        var fileName = Path.GetFileName(clean);
        if (string.IsNullOrEmpty(fileName))
        {
            return new FileTypeBadge("◈", "#9a9aa6", "File");
        }

        // Cocokkan nama file khusus tanpa ekstensi standar
        if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Makefile", StringComparison.OrdinalIgnoreCase))
        {
            return new FileTypeBadge("⚙", "#9a9aa6", "Config");
        }

        if (fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return new FileTypeBadge("⚙", "#9a9aa6", "Config");
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".cs" => new FileTypeBadge("C#", "#34d399", "C#"),
            ".yml" or ".yaml" => new FileTypeBadge("Y", "#a78bfa", "YAML"),
            ".ps1" or ".psm1" or ".psd1" or ".sh" or ".bash" or ".zsh" or ".bat" or ".cmd" => new FileTypeBadge(">_", "#2dd4bf", "Shell"),
            ".md" or ".markdown" or ".mdx" => new FileTypeBadge("M↓", "#60a5fa", "Markdown"),
            ".manifest" or ".xml" or ".csproj" or ".slnx" or ".sln" or ".axaml" or ".xaml" or ".props" or ".targets" or ".config" or ".svg" => new FileTypeBadge("<>", "#fb923c", "XML"),
            ".json" or ".jsonc" => new FileTypeBadge("{}", "#fbbf24", "JSON"),
            ".ts" or ".tsx" => new FileTypeBadge("TS", "#38bdf8", "TypeScript"),
            ".js" or ".jsx" or ".mjs" or ".cjs" => new FileTypeBadge("JS", "#facc15", "JavaScript"),
            ".py" => new FileTypeBadge("PY", "#60a5fa", "Python"),
            ".go" => new FileTypeBadge("GO", "#38bdf8", "Go"),
            ".rs" => new FileTypeBadge("RS", "#fb923c", "Rust"),
            ".html" or ".htm" => new FileTypeBadge("<>", "#f97316", "HTML"),
            ".css" or ".scss" or ".less" => new FileTypeBadge("#", "#a78bfa", "CSS"),
            ".sql" => new FileTypeBadge("DB", "#38bdf8", "SQL"),
            ".toml" or ".ini" or ".env" or ".gitignore" or ".editorconfig" => new FileTypeBadge("⚙", "#9a9aa6", "Config"),
            ".txt" or ".log" => new FileTypeBadge("≡", "#9a9aa6", "Text"),
            _ => new FileTypeBadge("◈", "#9a9aa6", "File")
        };
    }
}
