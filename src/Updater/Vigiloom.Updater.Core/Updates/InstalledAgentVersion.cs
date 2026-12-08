using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NuGet.Versioning;

namespace Vigiloom.Updater.Core.Updates;

/// <summary>Reads the installed Agent's informational version without loading or executing it.</summary>
public static class InstalledAgentVersion
{
    public static string Read(string versionDirectory) => ReadAssembly(versionDirectory, "Vigiloom.Agent");

    /// <summary>Reads a staged Updater version without loading or executing it.</summary>
    public static string ReadUpdater(string versionDirectory) => ReadAssembly(versionDirectory, "Vigiloom.Updater");

    private static string ReadAssembly(string versionDirectory, string assemblyName)
    {
        string path = Path.Combine(versionDirectory, assemblyName + ".dll");
        using FileStream stream = File.OpenRead(path);
        using PEReader image = new(stream);
        if (!image.HasMetadata) throw new InvalidDataException("The installed Agent assembly has no metadata.");
        MetadataReader? metadata = image.GetMetadataReader();
        if (!metadata.IsAssembly) throw new InvalidDataException("The installed Agent is not an assembly.");
        AssemblyDefinition assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != assemblyName)
            throw new InvalidDataException("The installed assembly does not match the expected component.");
        foreach (CustomAttributeHandle handle in assembly.GetCustomAttributes())
        {
            CustomAttribute attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            MemberReference constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            TypeReference type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (metadata.GetString(type.Namespace) != "System.Reflection" ||
                metadata.GetString(type.Name) != "AssemblyInformationalVersionAttribute") continue;
            BlobReader blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) break;
            string? version = Normalize(blob.ReadSerializedString());
            if (version is not null) return version;
            break;
        }
        throw new InvalidDataException("The installed Agent version is missing or invalid.");
    }

    internal static string? Normalize(string? value)
    {
        string? version = value?.Split('+', 2)[0];
        return version is { Length: > 0 and <= 128 } && NuGetVersion.TryParse(version, out NuGetVersion? parsed) &&
            !parsed.HasMetadata && version == parsed.ToNormalizedString() ? version : null;
    }
}
