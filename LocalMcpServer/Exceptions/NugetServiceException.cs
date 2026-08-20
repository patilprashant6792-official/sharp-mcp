namespace MCP.Core.Exceptions;

public class NuGetServiceException : Exception
{
    public string? PackageId { get; }
    public string? Version { get; }

    public NuGetServiceException(string message, string? packageId = null, string? version = null)
        : base(message)
    {
        PackageId = packageId;
        Version = version;
    }

    public NuGetServiceException(string message, Exception innerException, string? packageId = null, string? version = null)
        : base(message, innerException)
    {
        PackageId = packageId;
        Version = version;
    }
}

public class PackageTooLargeException : NuGetServiceException
{
    public long ActualSize { get; }
    public long MaxSize { get; }

    public PackageTooLargeException(string packageId, long actualSize, long maxSize)
        : base($"Package '{packageId}' size ({actualSize / (1024 * 1024)}MB) exceeds maximum allowed ({maxSize / (1024 * 1024)}MB)", packageId)
    {
        ActualSize = actualSize;
        MaxSize = maxSize;
    }
}

public class ServiceCapacityException : NuGetServiceException
{
    public ServiceCapacityException(string message)
        : base(message)
    {
    }
}

public class InvalidPackageException : NuGetServiceException
{
    public InvalidPackageException(string message, string packageId)
        : base(message, packageId)
    {
    }
}

/// <summary>
/// Push test
/// </summary>
public class PackageDownloadException : NuGetServiceException
{
    public PackageDownloadException(string message, string packageId, string? version, Exception? innerException = null)
        : base(message, innerException, packageId, version)
    {
    }
}

/// <summary>
/// Thrown when reflection-only assembly loading (MetadataLoadContext) cannot resolve one or more
/// referenced assemblies because they live in a transitive ("second-hop") NuGet dependency that the
/// loader's single-level DownloadDependencies pass did not fetch. Deliberately NOT auto-recursive:
/// surfacing the exact missing assembly names lets the caller fetch precisely what's needed via
/// additionalPackageIds, instead of the loader blindly walking an unbounded, version-conflict-prone
/// dependency tree for every package (most packages never need this at all).
/// </summary>
public class MissingSiblingAssembliesException : NuGetServiceException
{
    public IReadOnlyList<string> MissingAssemblyNames { get; }

    public MissingSiblingAssembliesException(string packageId, string? version, IReadOnlyList<string> missingAssemblyNames)
        : base(BuildMessage(packageId, missingAssemblyNames), packageId, version)
    {
        MissingAssemblyNames = missingAssemblyNames;
    }

    private static string BuildMessage(string packageId, IReadOnlyList<string> missingAssemblyNames) =>
        $"Could not fully resolve '{packageId}' — {missingAssemblyNames.Count} referenced assembl" +
        (missingAssemblyNames.Count == 1 ? "y is" : "ies are") +
        $" defined in a transitive dependency this package doesn't list directly: {string.Join(", ", missingAssemblyNames)}. " +
        "Retry with additionalPackageIds set to these package id(s) (e.g. the NuGet package that ships " +
        $"'{missingAssemblyNames[0]}.dll') to pull them in as resolver assemblies.";
}

