namespace WebFormsMigrator.IR.Contracts;

/// <summary>The four top-level output areas under the output root.</summary>
public enum OutputTarget { React, Angular, Sandbox, Temp }

/// <summary>Folder names for the kinds of output a run produces, one folder per kind under
/// <c>&lt;root&gt;/&lt;target&gt;/&lt;ProjectName&gt;/</c>.</summary>
public static class OutputTypes
{
    /// <summary>Shared multi-page React app (the hosted "shell" project).</summary>
    public const string ReactShell = "react-shell";
    /// <summary>Standalone per-page / per-control generated code.</summary>
    public const string MigrationCode = "migration-code";
    /// <summary>Generated Angular application (single page).</summary>
    public const string AngularApp = "angular-app";
    /// <summary>Generated Angular app shell: every page/control routable, shared layouts.</summary>
    public const string AngularShell = "angular-shell";
    /// <summary>Generated .NET Web API.</summary>
    public const string BackendApi = "backend-api";
    /// <summary>Extracted IR documents.</summary>
    public const string Ir = "ir";
    /// <summary>Browser-verification images (Playwright screenshots).</summary>
    public const string Screenshots = "screenshots";
}

/// <summary>
/// Resolves where generated output goes: <c>&lt;root&gt;\&lt;React|Angular|sandbox|temp&gt;\&lt;ProjectName&gt;\&lt;output type&gt;\</c>.
/// If the configured root (or its drive) is unavailable or not writable, the same relative path is
/// used on the root of an available drive (system drive first, then other fixed drives), so a run
/// never fails just because the output drive is missing. Folder names come from configuration, so the
/// layout adapts to however the folders were created on disk.
/// </summary>
public sealed class OutputLayout
{
    public const string DefaultRoot = @"D:\test\2026\Testing-Nov-2026";

    private readonly Dictionary<OutputTarget, string> _folders;

    public string ConfiguredRoot { get; }
    /// <summary>The root actually in use (the configured one, or the fallback).</summary>
    public string Root { get; }
    public bool UsedFallback { get; }
    /// <summary>Human-readable explanation when <see cref="UsedFallback"/> is true.</summary>
    public string? FallbackNote { get; }

    public OutputLayout(string? configuredRoot = null, string? reactFolder = null, string? angularFolder = null,
        string? sandboxFolder = null, string? tempFolder = null)
    {
        ConfiguredRoot = string.IsNullOrWhiteSpace(configuredRoot) ? DefaultRoot : configuredRoot.Trim();
        _folders = new Dictionary<OutputTarget, string>
        {
            [OutputTarget.React] = Pick(reactFolder, "React Ouput"), // spelled as the folder exists on disk
            [OutputTarget.Angular] = Pick(angularFolder, "Angular Output"),
            [OutputTarget.Sandbox] = Pick(sandboxFolder, "sandbox"),
            [OutputTarget.Temp] = Pick(tempFolder, "temp"),
        };

        foreach (var candidate in Candidates(ConfiguredRoot))
        {
            if (!IsWritable(candidate)) continue;
            Root = candidate;
            UsedFallback = !SamePath(candidate, ConfiguredRoot);
            if (UsedFallback)
            {
                FallbackNote = $"Output root '{ConfiguredRoot}' is unavailable — using '{candidate}' instead.";
            }
            return;
        }
        throw new IOException($"No writable output location found (tried '{ConfiguredRoot}' and its fallbacks).");
    }

    private static string Pick(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    /// <summary><c>&lt;root&gt;/&lt;target folder&gt;/&lt;ProjectName&gt;</c>, created if missing.</summary>
    public string ProjectDir(OutputTarget target, string projectName) =>
        Ensure(Path.Combine(Root, _folders[target], SafeName(projectName)));

    /// <summary><c>&lt;root&gt;/&lt;target folder&gt;/&lt;ProjectName&gt;/&lt;output type&gt;</c>, created if missing.</summary>
    public string TypeDir(OutputTarget target, string projectName, string outputType) =>
        Ensure(Path.Combine(ProjectDir(target, projectName), SafeName(outputType)));

    /// <summary>Where browser-verification images for a project go (temp folder), optionally grouped by domain.</summary>
    public string ScreenshotsDir(string projectName, string? domain = null)
    {
        var dir = Path.Combine(ProjectDir(OutputTarget.Temp, projectName), OutputTypes.Screenshots);
        return Ensure(string.IsNullOrWhiteSpace(domain) ? dir : Path.Combine(dir, SafeName(domain)));
    }

    /// <summary>Project name for a source path: the folder name (or, for a file, its parent folder).</summary>
    public static string ProjectNameFromPath(string sourcePath)
    {
        var trimmed = sourcePath.Trim().Trim('"').TrimEnd('\\', '/');
        // A file (e.g. App.csproj, Default.aspx) uses its parent folder; a path with no extension that doesn't
        // exist yet is still treated as a folder rather than guessed to be a file.
        var isFile = File.Exists(trimmed) || (!Directory.Exists(trimmed) && Path.HasExtension(trimmed));
        var dir = isFile ? Path.GetDirectoryName(trimmed) ?? trimmed : trimmed;
        var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? "Project" : name;
    }

    /// <summary>Makes a name safe as a single folder name.</summary>
    public static string SafeName(string name)
    {
        var cleaned = new string((name ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Project" : cleaned;
    }

    private static IEnumerable<string> Candidates(string configured)
    {
        yield return configured;

        // Same relative path on the root of an available drive, e.g. D:\test\2026\X -> C:\test\2026\X.
        var root = Path.GetPathRoot(configured) ?? "";
        var relative = configured[root.Length..].TrimStart('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        if (relative.Length == 0) relative = "wfm-output";

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrEmpty(systemRoot)) yield return Path.Combine(systemRoot, relative);

        IEnumerable<DriveInfo> drives;
        try { drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList(); }
        catch { drives = Array.Empty<DriveInfo>(); }
        foreach (var drive in drives)
        {
            yield return Path.Combine(drive.RootDirectory.FullName, relative);
        }
        yield return Path.Combine(Path.GetTempPath(), relative); // last resort, still the same relative path
    }

    private static bool IsWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".wfm-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}
