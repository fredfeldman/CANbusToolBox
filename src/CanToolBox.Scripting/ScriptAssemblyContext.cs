using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Scripting;

namespace CanToolBox.Scripting;

/// <summary>
/// A compiled script loaded into its own collectible load context, so its code can be unloaded when the
/// script is done. Roslyn's own loader keeps every script it ran until the process ends.
/// </summary>
internal sealed class ScriptAssemblyContext : AssemblyLoadContext
{
    private readonly Func<object[], Task<object>> _entry;

    private ScriptAssemblyContext(string name, Stream assembly, Stream symbols, string typeName, string methodName)
        : base($"Script {name}", isCollectible: true)
    {
        Assembly loaded = LoadFromStream(assembly, symbols);
        MethodInfo factory = loaded.GetType(typeName, throwOnError: true)!
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeName, methodName);
        _entry = factory.CreateDelegate<Func<object[], Task<object>>>();
    }

    /// <summary>
    /// Emits the script and loads it, or returns null when it cannot be done this way (it uses #r or #load,
    /// or Roslyn laid it out differently); the caller then runs it with Roslyn's own loader.
    /// </summary>
    public static ScriptAssemblyContext? TryLoad(Script<object> script, string name, CancellationToken cancellationToken)
    {
        ScriptAssemblyContext? context = null;
        try
        {
            Compilation compilation = script.GetCompilation();
            if (compilation.SyntaxTrees.Any(t => t.GetRoot(cancellationToken) is CompilationUnitSyntax unit
                && (unit.GetReferenceDirectives().Count > 0 || unit.GetLoadDirectives().Count > 0)))
            {
                return null;
            }

            IMethodSymbol? entryPoint = compilation.GetEntryPoint(cancellationToken);
            if (entryPoint is null) return null;
            using var assembly = new MemoryStream();
            using var symbols = new MemoryStream();
            EmitResult result = compilation.Emit(assembly, symbols, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb), cancellationToken: cancellationToken);
            if (!result.Success) return null;
            assembly.Position = 0;
            symbols.Position = 0;
            string typeName = entryPoint.ContainingType.MetadataName;
            if (entryPoint.ContainingNamespace is { IsGlobalNamespace: false } ns) typeName = ns.ToDisplayString() + "." + typeName;
            context = new ScriptAssemblyContext(name, assembly, symbols, typeName, entryPoint.MetadataName);
            return context;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Script {name} runs with Roslyn's loader: {ex.Message}");
            context?.Unload();
            return null;
        }
    }

    /// <summary>Runs the script's top-level code with <paramref name="globals"/> as its globals.</summary>
    public Task<object> Run(object globals)
    {
        // Slot 0 holds the globals, slot 1 the script's own submission object.
        var submissions = new object[2];
        submissions[0] = globals;
        return _entry(submissions);
    }

    // Everything else (the framework, CanToolBox.*) comes from the default context.
    protected override Assembly? Load(AssemblyName assemblyName) => null;
}
