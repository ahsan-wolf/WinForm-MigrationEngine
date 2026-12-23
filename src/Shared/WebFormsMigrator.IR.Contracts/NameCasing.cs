using System.Text;

namespace WebFormsMigrator.IR.Contracts;

internal static class NameCasing
{
    /// <summary>"SomePageName" -> "some-page-name".</summary>
    public static string ToKebabCase(string pascalOrCamel)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < pascalOrCamel.Length; i++)
        {
            var c = pascalOrCamel[i];
            if (char.IsUpper(c) && i > 0)
            {
                sb.Append('-');
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>"SomePageName.aspx"/"SomeControl.ascx"/"Site.master" -> "SomePageName"/"SomeControl"/
    /// "Site"; strips any character that isn't a valid identifier character so an IR document's
    /// <c>Name</c> — page, user control, or master page (TASK_master-page-layout.md) — is always
    /// safe to use as a folder and component name, whatever it is.</summary>
    public static string SanitizePageName(string irName)
    {
        var withoutExtension = irName.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase)
            ? irName[..^".aspx".Length]
            : irName.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase)
                ? irName[..^".ascx".Length]
                : irName.EndsWith(".master", StringComparison.OrdinalIgnoreCase)
                    ? irName[..^".master".Length]
                    : irName;

        var sb = new StringBuilder();
        foreach (var c in withoutExtension)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
        }

        if (sb.Length == 0) return "Page";
        var res = sb.ToString();
        return char.ToUpperInvariant(res[0]) + res[1..];
    }

    /// <summary>Converts text separated by spaces, hyphens, or underscores to Title Case.</summary>
    public static string ToTitleCase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var words = text.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (w.Length > 0)
            {
                sb.Append(char.ToUpperInvariant(w[0]));
                if (w.Length > 1) sb.Append(w[1..]);
            }
        }
        return sb.ToString();
    }
}

