using System.Reflection;

namespace Reelay.Providers.Abstractions;

/// <summary>
/// Version of the provider contract (this assembly's version). Major: breaking change; minor: addition.
/// An extension runs on a host with the same major and an equal or higher minor.
/// </summary>
public static class ProviderAbi
{
    private static readonly AssemblyName ContractAssembly = typeof(ProviderAbi).Assembly.GetName();

    public static Version Current { get; } = ContractAssembly.Version!;

    public static bool IsCompatible(Version builtAgainst) =>
        builtAgainst.Major == Current.Major && builtAgainst.Minor <= Current.Minor;

    /// <summary>The contract version <paramref name="assembly"/> was compiled against; null when it doesn't reference the contract.</summary>
    public static Version? BuiltAgainst(Assembly assembly) =>
        assembly.GetReferencedAssemblies().FirstOrDefault(r => r.Name == ContractAssembly.Name)?.Version;
}
