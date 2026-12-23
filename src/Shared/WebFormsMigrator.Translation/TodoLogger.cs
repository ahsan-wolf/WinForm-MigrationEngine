using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WebFormsMigrator.Translation;

public record TodoEntry(
    DateTime Timestamp,
    string Category,
    string Target,
    string Reason,
    string? Snippet = null
);

public interface ITodoLogger
{
    void LogTodo(string category, string target, string reason, string? snippet = null);
    IReadOnlyList<TodoEntry> Entries { get; }
    void SaveLog(string outputPath);
}

public class TodoLogger : ITodoLogger
{
    private static readonly Lazy<TodoLogger> _instance = new(() => new TodoLogger());
    public static TodoLogger Instance => _instance.Value;

    private readonly ConcurrentBag<TodoEntry> _entries = new();

    public IReadOnlyList<TodoEntry> Entries => _entries.ToArray();

    public void LogTodo(string category, string target, string reason, string? snippet = null)
    {
        var entry = new TodoEntry(DateTime.UtcNow, category, target, reason, snippet);
        _entries.Add(entry);
        Console.WriteLine($"      📝 [TODO-LOG] {category} -> {target}: {reason}");
    }

    public void SaveLog(string outputPath)
    {
        try
        {
            var logPath = Path.Combine(outputPath, "TODO_MIGRATION.md");
            var sb = new StringBuilder();
            sb.AppendLine("# Migration TODO & Fallback Review Log");
            sb.AppendLine();
            sb.AppendLine($"> Generated on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC. Total unmapped/fallback items: {_entries.Count}");
            sb.AppendLine();
            sb.AppendLine("| Timestamp (UTC) | Category | Target | Reason |");
            sb.AppendLine("|---|---|---|---|");

            foreach (var item in _entries)
            {
                var safeReason = item.Reason.Replace("|", "\\|").Replace("\n", " ");
                var safeTarget = item.Target.Replace("|", "\\|");
                sb.AppendLine($"| {item.Timestamp:HH:mm:ss} | {item.Category} | `{safeTarget}` | {safeReason} |");
            }

            sb.AppendLine();
            sb.AppendLine("## Details & Snippets");
            sb.AppendLine();

            foreach (var item in _entries)
            {
                if (!string.IsNullOrWhiteSpace(item.Snippet))
                {
                    sb.AppendLine($"### `{item.Target}` ({item.Category})");
                    sb.AppendLine($"- **Reason**: {item.Reason}");
                    sb.AppendLine("```csharp");
                    sb.AppendLine(item.Snippet.Trim());
                    sb.AppendLine("```");
                    sb.AppendLine();
                }
            }

            Directory.CreateDirectory(outputPath);
            File.WriteAllText(logPath, sb.ToString());

            // Also output to temporary test directory if accessible
            const string tempDir = @"d:\test\temporary";
            if (Directory.Exists(@"d:\"))
            {
                try
                {
                    Directory.CreateDirectory(tempDir);
                    File.WriteAllText(Path.Combine(tempDir, "todo-migration.log"), sb.ToString());
                }
                catch
                {
                    // Ignore transient temp dir errors
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"      ⚠️ Failed to write TODO log: {ex.Message}");
        }
    }
}
