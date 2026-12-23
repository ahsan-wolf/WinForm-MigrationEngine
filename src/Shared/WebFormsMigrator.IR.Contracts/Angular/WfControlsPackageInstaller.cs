using System.Security.Cryptography;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Copies the <c>@wf-controls/*</c> tarballs from a webforms-ts-controls <c>deployment</c> folder
/// into a generated project's <c>vendor/</c> folder, after verifying them against
/// <c>SHA256SUMS.txt</c>, so the output installs with a plain <c>npm install</c> and does not depend
/// on the deployment path still existing. <c>data</c> and <c>core</c> are always required
/// (core depends on data, which is not on a registry); the React adapter is never copied here.
/// </summary>
public sealed class WfControlsPackageInstaller
{
    public const string DeploymentPathEnvVar = "WFM_WFCONTROLS_DEPLOYMENT";

    private static readonly string[] AngularPackages = { "data", "core", "styles", "angular" };

    private readonly string _packagesDir;

    public WfControlsPackageInstaller(string? deploymentDir = null)
    {
        var root = deploymentDir;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetEnvironmentVariable(DeploymentPathEnvVar);
        }
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException(
                "No @wf-controls deployment folder configured. Pass the path to the webforms-ts-controls " +
                $"'deployment' folder, or set the {DeploymentPathEnvVar} environment variable.");
        }

        var packages = Path.Combine(root, "packages");
        if (!Directory.Exists(packages))
        {
            packages = root;
        }
        if (!Directory.Exists(packages) || Directory.GetFiles(packages, "wf-controls-*.tgz").Length == 0)
        {
            throw new DirectoryNotFoundException($"No wf-controls-*.tgz tarballs found under '{root}'.");
        }
        _packagesDir = packages;
    }

    /// <summary>Verifies checksums, copies the tarballs to <paramref name="outputDir"/>/vendor and
    /// returns package short name (data/core/styles/angular) → vendored file name.</summary>
    public IReadOnlyDictionary<string, string> Install(string outputDir) => Install(outputDir, AngularPackages, OptionalAngularGroups);

    /// <summary>The React adapter set: data, core, styles and react (+ extras / extras-react when the deployment has them).</summary>
    public IReadOnlyDictionary<string, string> InstallReact(string outputDir) => Install(outputDir, ReactPackages, OptionalReactGroups);

    private static readonly string[] ReactPackages = { "data", "core", "styles", "react" };

    /// <summary>Controls that core doesn't cover (DualList, SqlWhereBuilder...). Older deployments don't ship them, so they are optional.</summary>
    private static readonly string[][] OptionalReactGroups = { new[] { "extras", "extras-react" }, new[] { "lists", "lists-react" }, new[] { "linq" } };
    private static readonly string[][] OptionalAngularGroups = { new[] { "extras", "extras-angular" }, new[] { "lists", "lists-angular" }, new[] { "linq" } };

    private IReadOnlyDictionary<string, string> Install(string outputDir, string[] packages, string[][] optionalGroups)
    {
        VerifyChecksums();

        var vendor = Path.Combine(outputDir, "vendor");
        Directory.CreateDirectory(vendor);

        var installed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in packages)
        {
            var source = FindTarball(name);
            if (source is null)
            {
                throw new FileNotFoundException($"Required tarball for '@wf-controls/{name}' not found in '{_packagesDir}'.");
            }
            var fileName = Path.GetFileName(source);
            File.Copy(source, Path.Combine(vendor, fileName), overwrite: true);
            installed[name] = fileName;
        }
        // Each optional group is all-or-nothing: an adapter is useless without its headless package.
        foreach (var optional in optionalGroups)
        {
            var optionalFound = optional.Select(FindTarball).ToList();
            if (!optionalFound.All(f => f is not null)) continue;
            foreach (var (name, source) in optional.Zip(optionalFound))
            {
                var fileName = Path.GetFileName(source!);
                File.Copy(source!, Path.Combine(vendor, fileName), overwrite: true);
                installed[name] = fileName;
            }
        }
        return installed;
    }

    /// <summary>True when this deployment ships <c>extras</c> and its <paramref name="adapter"/> ("react" or "angular").</summary>
    public bool ProvidesExtras(string adapter) => FindTarball("extras") is not null && FindTarball($"extras-{adapter}") is not null;

    /// <summary>True when this deployment ships <c>lists</c> (DropDownList, ListBox, DetailsView, FormView) and its adapter.</summary>
    public bool ProvidesLists(string adapter) => FindTarball("lists") is not null && FindTarball($"lists-{adapter}") is not null;

    /// <summary>True when this deployment ships the <c>linq</c> package.</summary>
    public bool ProvidesLinq() => FindTarball("linq") is not null;

    /// <summary>The version digit must follow the name, so 'extras' does not also match extras-react / extras-angular.</summary>
    private string? FindTarball(string name)
    {
        var prefix = $"wf-controls-{name}-";
        return Directory.GetFiles(_packagesDir, prefix + "*.tgz")
            .Where(f => Path.GetFileName(f) is { } n && n.Length > prefix.Length && char.IsDigit(n[prefix.Length]))
            .OrderBy(f => f, StringComparer.Ordinal)
            .LastOrDefault();
    }

    private void VerifyChecksums()
    {
        var sums = Path.Combine(_packagesDir, "SHA256SUMS.txt");
        if (!File.Exists(sums))
        {
            return; // optional: older/hand-assembled deployment folders may not ship one
        }
        foreach (var line in File.ReadAllLines(sums).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var parts = line.Split(new[] { ' ', '*', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var file = Path.Combine(_packagesDir, parts[1]);
            if (!File.Exists(file)) continue;
            using var stream = File.OpenRead(file);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actual, parts[0], StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Checksum mismatch for '{parts[1]}' — copy the deployment folder again.");
            }
        }
    }
}
