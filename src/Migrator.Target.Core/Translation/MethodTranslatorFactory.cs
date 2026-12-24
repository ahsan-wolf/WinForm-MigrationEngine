using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

/// <summary>Picks the translator for a method: the built-in one (default) or the transpiler-backed one (`--translate transpiler`). Same input either way: the scope and the method's IR text.</summary>
internal static class MethodTranslatorFactory
{
    public static IMethodTranslator Create(PageScope scope, MemberIr? method, bool constantContext = false) =>
        scope.UseTranspiler ? new TranspilerMethodTranslator(scope, method, constantContext) : new MethodTranslator(scope, method, constantContext);
}
