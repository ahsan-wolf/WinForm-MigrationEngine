namespace Migrator.Target.Core.Generation;

/// <summary>
/// Makes the generated output self-contained: copies the ui-library packages the app links to into `&lt;out&gt;/ui-library`, next to the app folder,
/// so the app's `file:` / tsconfig paths are short, relative and stay valid when the output folder is moved or zipped. The library is data to the
/// engine (copied as is, never edited); `node_modules` is never copied.
/// </summary>
public static class UiLibraryBundle
{
    public const string FolderName = "ui-library";

    /// <summary>Packages shipped next to the framework package: the shared core, the data layer and the spec (design tokens).</summary>
    private static readonly string[] Companions = { "ui-core", "data", "ui-spec" };

    /// <summary>Copies the framework package at <paramref name="libraryDir"/> and its companions (siblings in the source library) into the bundle folder next to <paramref name="appDir"/>.</summary>
    /// <returns>The bundled path of the framework package, to use in place of <paramref name="libraryDir"/>.</returns>
    public static string Deploy(string libraryDir, string appDir)
    {
        libraryDir = Path.GetFullPath(libraryDir).TrimEnd('\\', '/');
        var sourceRoot = Path.GetDirectoryName(libraryDir)!;
        var bundleRoot = Path.GetFullPath(Path.Combine(appDir, "..", FolderName));
        if (string.Equals(sourceRoot, bundleRoot, StringComparison.OrdinalIgnoreCase)) return libraryDir;   // already generated into the library's own parent

        foreach (var name in new[] { Path.GetFileName(libraryDir) }.Concat(Companions))
        {
            var from = Path.Combine(sourceRoot, name);
            if (Directory.Exists(from)) Copy(from, Path.Combine(bundleRoot, name));
        }
        return Path.Combine(bundleRoot, Path.GetFileName(libraryDir));
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(from))
        {
            var name = Path.GetFileName(dir);
            if (name is "node_modules" or ".angular" or ".vite") continue;
            Copy(dir, Path.Combine(to, name));
        }
    }
}
