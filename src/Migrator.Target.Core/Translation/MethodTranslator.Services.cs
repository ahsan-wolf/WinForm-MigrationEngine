using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Target.Core.Translation;

// `--api`: a call on a server-bound class goes through the page's client service (`svc.Class.Method(...)`, typed, fetch) instead of the support-class stub.
// A class with instance data passes its object first (`svc.Class.Method(obj, ...)`): the data travels with the call and the changed data comes back into it.
internal sealed partial class MethodTranslator
{
    private string? TryServiceCall(SupportClassInfo type, string method, InvocationExpressionSyntax inv, bool top, ExpressionSyntax? receiver = null)
    {
        if (_scope.Service is not { } service || _constantContext || _scope.IsModule) return null;
        if (service.Resolve(type.Name, method, inv.ArgumentList.Arguments.Count) is not { } resolved) return null;
        var args = Args(inv).ToList();
        if (resolved.NeedsSelf)
        {
            if (receiver is null) return null;
            args.Insert(0, Ex(receiver));
        }
        return Await($"svc.{resolved.Member}({string.Join(", ", args)})", top);
    }
}
