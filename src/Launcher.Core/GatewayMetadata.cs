using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Launcher.Core;

/// <summary>Reads the Gateway assembly's metadata without loading or running it, so desktop Waypoint and Waypoint Web
/// decide the same way whether a built Gateway supports a listing mode before starting it.</summary>
public static class GatewayMetadata
{
    /// <summary>The managed assembly beside an apphost: <c>GameServer.Gateway</c> or <c>GameServer.Gateway.exe</c>
    /// is beside <c>GameServer.Gateway.dll</c>; a checkout build is the DLL itself.</summary>
    public static string AssemblyPath(string gateway) =>
        gateway.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? gateway
        : gateway.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? gateway[..^4] + ".dll"
        : gateway + ".dll";

    public static bool HasType(string gateway, string typeName)
    {
        try
        {
            string path = AssemblyPath(gateway);
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return false;
            var metadata = pe.GetMetadataReader();
            return metadata.TypeDefinitions.Any(t => metadata.StringComparer.Equals(metadata.GetTypeDefinition(t).Name, typeName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool HasTypeMethod(string gateway, string typeName, string methodName)
    {
        try
        {
            string path = AssemblyPath(gateway);
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return false;
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if (!metadata.StringComparer.Equals(type.Name, typeName)) continue;
                return type.GetMethods().Any(m => metadata.StringComparer.Equals(metadata.GetMethodDefinition(m).Name, methodName));
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool HasMethod(string gateway, string methodName)
    {
        try
        {
            string path = AssemblyPath(gateway);
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return false;
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if (type.GetMethods().Any(m => metadata.StringComparer.Equals(metadata.GetMethodDefinition(m).Name, methodName)))
                    return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }
}
