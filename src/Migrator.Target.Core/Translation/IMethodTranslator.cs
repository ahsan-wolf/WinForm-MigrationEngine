namespace Migrator.Target.Core.Translation;

/// <summary>What <see cref="PageTranslator"/> and <see cref="SupportTranslator"/> need from a method translator. The built-in <see cref="MethodTranslator"/> and the transpiler-backed one both offer it.</summary>
internal interface IMethodTranslator
{
    /// <summary>Statement lines of the method body (no braces, no signature). top = top-level statements; fallbacks = how many fell back entirely.</summary>
    List<string> TranslateBody(out int top, out int fallbacks);

    /// <summary>One stand-alone constant expression (field initializer, parameter default, enum value). Throws <see cref="Untranslatable"/> when it is not constant-like.</summary>
    string TranslateConstant(string expression);

    List<string> Reasons { get; }
    List<string> Bypasses { get; }
    int Todos { get; }
}
