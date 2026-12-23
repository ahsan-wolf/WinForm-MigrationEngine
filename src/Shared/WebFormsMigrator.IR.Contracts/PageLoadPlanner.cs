using System.Text.RegularExpressions;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>A <c>Page_Load</c> body split into its three lifecycle cases (CLAUDE.md "Page_Load splits into three
/// cases"): <see cref="MountBody"/> runs once on mount, <see cref="PostBackBody"/> is redundant re-binding that
/// is dropped, <see cref="UnconditionalBody"/> ran on every postback and is review-marked.</summary>
internal sealed record PageLoadSplit(string? MountBody, string? PostBackBody, string? UnconditionalBody);

/// <summary>Framework-neutral half of the Page_Load wiring, shared by the React (<c>useEffect</c>) and Angular
/// (<c>ngOnInit</c>) generators so both split the lifecycle identically.</summary>
internal static class PageLoadPlanner
{
    private static readonly Regex NotIsPostBackPattern = new(
        @"if\s*\(\s*!(?:(?:Page|this)\.)?IsPostBack\s*\)\s*\{(?<mountBody>[\s\S]*?)\}(?:\s*else\s*\{(?<postBackBody>[\s\S]*?)\})?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IsPostBackEqualsFalsePattern = new(
        @"if\s*\(\s*(?:(?:Page|this)\.)?IsPostBack\s*==\s*false\s*\)\s*\{(?<mountBody>[\s\S]*?)\}(?:\s*else\s*\{(?<postBackBody>[\s\S]*?)\})?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IsPostBackPattern = new(
        @"if\s*\(\s*(?:(?:Page|this)\.)?IsPostBack\s*(?:==\s*true)?\s*\)\s*\{(?<postBackBody>[\s\S]*?)\}(?:\s*else\s*\{(?<mountBody>[\s\S]*?)\})?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EarlyReturnIsPostBack = new(
        @"if\s*\(\s*(?:(?:Page|this)\.)?IsPostBack\s*\)\s*(?:return\s*;|\{\s*return\s*;\s*\})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static PageLoadSplit Split(string rawBody)
    {
        string? mountBody = null;
        string? postBackBody = null;
        string? unconditionalBody = null;

        var mNot = NotIsPostBackPattern.Match(rawBody);
        var mEqualsFalse = IsPostBackEqualsFalsePattern.Match(rawBody);
        var mIs = IsPostBackPattern.Match(rawBody);
        var mEarly = EarlyReturnIsPostBack.Match(rawBody);

        if (mNot.Success)
        {
            mountBody = mNot.Groups["mountBody"].Value;
            postBackBody = mNot.Groups["postBackBody"].Success ? mNot.Groups["postBackBody"].Value : null;
            var before = rawBody[..mNot.Index].Trim();
            var after = rawBody[(mNot.Index + mNot.Length)..].Trim();
            unconditionalBody = (before + "\n" + after).Trim();
        }
        else if (mEqualsFalse.Success)
        {
            mountBody = mEqualsFalse.Groups["mountBody"].Value;
            postBackBody = mEqualsFalse.Groups["postBackBody"].Success ? mEqualsFalse.Groups["postBackBody"].Value : null;
            var before = rawBody[..mEqualsFalse.Index].Trim();
            var after = rawBody[(mEqualsFalse.Index + mEqualsFalse.Length)..].Trim();
            unconditionalBody = (before + "\n" + after).Trim();
        }
        else if (mIs.Success)
        {
            postBackBody = mIs.Groups["postBackBody"].Value;
            mountBody = mIs.Groups["mountBody"].Success ? mIs.Groups["mountBody"].Value : null;
            var before = rawBody[..mIs.Index].Trim();
            var after = rawBody[(mIs.Index + mIs.Length)..].Trim();
            unconditionalBody = (before + "\n" + after).Trim();
        }
        else if (mEarly.Success)
        {
            var before = rawBody[..mEarly.Index].Trim();
            mountBody = rawBody[(mEarly.Index + mEarly.Length)..].Trim();
            unconditionalBody = before;
        }
        else
        {
            unconditionalBody = rawBody;
        }

        return new PageLoadSplit(mountBody, postBackBody, unconditionalBody);
    }
}
