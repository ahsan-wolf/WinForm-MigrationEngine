using System;
using System.Collections.Generic;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation.Strategies;

/// <summary>
/// What the emitter may know about the method it is translating beyond its body: the typed parameters, the page's own members, and which of the page's methods exist in the component. All optional; with none supplied
/// the emitter behaves exactly as it does for a bare body.
/// </summary>
public sealed class EmitOptions
{
    /// <summary>The method's own parameters. They are bound as typed locals inside the body.</summary>
    public IEnumerable<ParameterIr> Parameters { get; init; } = Array.Empty<ParameterIr>();

    /// <summary>
    /// The page's members. When supplied, a bare reference to a property/field resolves to its component state variable
    /// (<c>CurrentPage</c> → <c>currentPage</c>), assignments to it become setter calls, and a call to a name that is not a
    /// declared method bails instead of emitting an undeclared function.
    /// </summary>
    public IReadOnlyList<MemberIr>? Members { get; init; }

    /// <summary>
    /// Methods that actually exist as functions inside the component (not database-access methods, which live in a service).
    /// When supplied, a call to any other name bails. Null means unrestricted.
    /// </summary>
    public IReadOnlySet<string>? CallableMethods { get; init; }

    /// <summary>
    /// The page's server controls keyed by id and how each one's properties live in the component. When supplied, a control
    /// property read or write resolves through its binding and anything the binding does not cover bails; when null, the
    /// emitter keeps its older name-based setter guess for writes and bails on reads.
    /// </summary>
    public IReadOnlyDictionary<string, ControlBinding>? Controls { get; init; }

    /// <summary>
    /// Turns a redirect target found in the code (<c>~/Edit.aspx</c>) into the component's route, or null when the page is not in
    /// the batch. Supplying it is what allows <c>Response.Redirect</c> / <c>Server.Transfer</c> to be translated (to
    /// <c>navigate("/route")</c>, so the component must have <c>navigate</c> in scope). When null, every redirect bails: the
    /// caller is handling navigation itself (a handler's recorded Navigations).
    /// </summary>
    public Func<string, string?>? ResolveRoute { get; init; }
}
