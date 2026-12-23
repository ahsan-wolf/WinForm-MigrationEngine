using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WebFormsMigrator.Translation.Strategies;

public class MechanicalAstTranslationStrategy : ITranslationStrategy
{
    public int Priority => 10;

    private static readonly Regex NullOrEmptyGuardThenReturn = new(
        @"^if\s*\(\s*(?<neg>!\s*)?string\.(?:IsNullOrEmpty|IsNullOrWhiteSpace)\s*\(\s*(?<arg>[A-Za-z_][A-Za-z0-9_.]*)\s*\)\s*\)\s*\{\s*return\s+(?<ret1>[^;]+);\s*\}\s*return\s+(?<ret2>[^;]+);\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex IfElseReturn = new(
        @"^if\s*\(\s*(?<cond>[^{}]+?)\s*\)\s*\{\s*return\s+(?<t>[^;]+);\s*\}\s*else\s*\{\s*return\s+(?<f>[^;]+);\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex SimpleReturn = new(
        @"^return\s+(?<expr>[^;]+);\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex GetterOnly = new(
        @"^get\s*\{\s*return\s+(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex SetterOnly = new(
        @"^set\s*\{\s*(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*value\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex GetterAndSetter = new(
        @"^get\s*\{\s*return\s+(?<gfield>[A-Za-z_][A-Za-z0-9_]*)\s*;\s*\}\s*set\s*\{\s*(?<sfield>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*value\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex DisallowedCallSites = new(
        @"(?<!string\.IsNullOrEmpty)(?<!string\.IsNullOrWhiteSpace)\b[A-Za-z_][A-Za-z0-9_.]*\s*\(",
        RegexOptions.Compiled);

    public bool CanHandle(TranslationContext context)
    {
        if (string.IsNullOrWhiteSpace(context.MethodBody))
        {
            return false;
        }

        // Check if Roslyn AST or Regex rules can handle this method body
        return TryTranspileWithAst(context.MethodBody, OptionsFor(context), out _) || TryTranslateRegex(context.MethodBody, out _);
    }

    public Task<MethodTranslationResult> TranslateAsync(TranslationContext context, CancellationToken cancellationToken = default)
    {
        if (TryTranspileWithAst(context.MethodBody, OptionsFor(context), out var astResult))
        {
            return Task.FromResult(new MethodTranslationResult
            {
                Code = astResult,
                Source = MethodTranslationSource.RuleMatched
            });
        }

        if (TryTranslateRegex(context.MethodBody, out var regexResult))
        {
            return Task.FromResult(new MethodTranslationResult
            {
                Code = regexResult,
                Source = MethodTranslationSource.RuleMatched
            });
        }

        throw new InvalidOperationException($"MechanicalAstTranslationStrategy called on unhandled body: {context.MethodName}");
    }

    /// <summary>Roslyn-based translation (see <see cref="CSharpToTsEmitter"/>): emits from the syntax tree and returns
    /// false for anything it cannot translate faithfully, so the caller falls through to the next tier.</summary>
    public static bool TryTranspileWithAst(string methodBody, out string translated) =>
        CSharpToTsEmitter.TryEmitBody(methodBody, out translated);

    /// <summary>Same, with the method's typed parameters and the page's members bound (see <see cref="EmitOptions"/>).</summary>
    public static bool TryTranspileWithAst(string methodBody, EmitOptions options, out string translated) =>
        CSharpToTsEmitter.TryEmitBody(methodBody, options, out translated);

    private static EmitOptions OptionsFor(TranslationContext context) => new()
    {
        Parameters = context.Parameters,
        Members = context.Members,
        CallableMethods = context.CallableMethods,
        Controls = context.Controls,
        ResolveRoute = context.ResolveRoute
    };

    public static bool TryTranslateRegex(string? methodBody, out string translated)
    {
        translated = string.Empty;
        if (string.IsNullOrWhiteSpace(methodBody))
        {
            return false;
        }

        var normalized = Regex.Replace(methodBody.Trim(), @"\s+", " ");

        var guardMatch = NullOrEmptyGuardThenReturn.Match(normalized);
        if (guardMatch.Success)
        {
            var arg = guardMatch.Groups["arg"].Value;
            var negated = guardMatch.Groups["neg"].Success;
            var check = negated ? arg : $"!{arg}";
            translated =
                $"if ({check}) {{\n" +
                $"  return {TranslateRegexExpression(guardMatch.Groups["ret1"].Value)};\n" +
                "}\n" +
                $"return {TranslateRegexExpression(guardMatch.Groups["ret2"].Value)};";
            return true;
        }

        var getSetMatch = GetterAndSetter.Match(normalized);
        if (getSetMatch.Success)
        {
            translated =
                $"get {{\n  return this.{ToCamelField(getSetMatch.Groups["gfield"].Value)};\n}}\n" +
                $"set(value) {{\n  this.{ToCamelField(getSetMatch.Groups["sfield"].Value)} = value;\n}}";
            return true;
        }

        var getterMatch = GetterOnly.Match(normalized);
        if (getterMatch.Success)
        {
            translated = $"return this.{ToCamelField(getterMatch.Groups["field"].Value)};";
            return true;
        }

        var setterMatch = SetterOnly.Match(normalized);
        if (setterMatch.Success)
        {
            translated = $"this.{ToCamelField(setterMatch.Groups["field"].Value)} = value;";
            return true;
        }

        var ifElseMatch = IfElseReturn.Match(normalized);
        if (ifElseMatch.Success && IsSimpleExpression(ifElseMatch.Groups["cond"].Value))
        {
            translated =
                $"if ({TranslateRegexExpression(ifElseMatch.Groups["cond"].Value)}) {{\n" +
                $"  return {TranslateRegexExpression(ifElseMatch.Groups["t"].Value)};\n" +
                "} else {\n" +
                $"  return {TranslateRegexExpression(ifElseMatch.Groups["f"].Value)};\n" +
                "}";
            return true;
        }

        var simpleReturnMatch = SimpleReturn.Match(normalized);
        if (simpleReturnMatch.Success && IsSimpleExpression(simpleReturnMatch.Groups["expr"].Value))
        {
            translated = $"return {TranslateRegexExpression(simpleReturnMatch.Groups["expr"].Value)};";
            return true;
        }

        return false;
    }

    private static bool IsSimpleExpression(string expr) => !DisallowedCallSites.IsMatch(expr);

    private static string TranslateRegexExpression(string expr)
    {
        var result = expr.Trim();
        result = Regex.Replace(result, @"string\.IsNullOrEmpty\s*\(\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\)", "!$1");
        result = Regex.Replace(result, @"string\.IsNullOrWhiteSpace\s*\(\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\)", "!$1?.trim()");
        result = Regex.Replace(result, @"(?<![=!<>])==(?!=)", "===");
        result = Regex.Replace(result, @"(?<!=)!=(?!=)", "!==");
        return result;
    }

    private static string ToCamelField(string field)
    {
        var trimmed = field.TrimStart('_');
        return trimmed.Length == 0 ? trimmed : char.ToLowerInvariant(trimmed[0]) + trimmed[1..];
    }
}
