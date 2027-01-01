using System.IO.Compression;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebModArchiveTests
{
    static string MakeZip(TempDirectory folder, string name, params (string Name, string Text)[] files)
    {
        string zip = Path.Combine(folder.Path, name);
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var (entryName, text) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
            writer.Write(text);
        }
        return zip;
    }

    [Fact]
    public void Extract_preserves_single_top_folder_name_and_strips_it_from_paths()
    {
        using var source = new TempDirectory();
        using var destination = new TempDirectory();
        string zip = MakeZip(source, "sample.zip",
            ("samplemod/mod.json", """{"id":"samplemod","version":"1.0.0"}"""),
            ("samplemod/samplemod.dll", "binary"));
        string root = WebModArchive.ExtractToFolder(zip, destination.Path);
        Assert.Equal(Path.Combine(destination.Path, "samplemod"), root);
        Assert.True(File.Exists(Path.Combine(root, "mod.json")));
        Assert.True(File.Exists(Path.Combine(root, "samplemod.dll")));
    }

    [Fact]
    public void Extract_uses_zip_name_for_root_script_mod_and_rejects_unsafe_or_empty_archives()
    {
        using var source = new TempDirectory();
        using var destination = new TempDirectory();
        string zip = MakeZip(source, "myscript.zip", ("main.cs", "// script"));
        string root = WebModArchive.ExtractToFolder(zip, destination.Path);
        Assert.Equal(Path.Combine(destination.Path, "myscript"), root);
        Assert.True(File.Exists(Path.Combine(root, "main.cs")));

        string unsafeZip = MakeZip(source, "unsafe.zip", ("../escape.txt", "no"));
        Assert.Throws<InvalidDataException>(() => WebModArchive.ExtractToFolder(unsafeZip, Path.Combine(destination.Path, "unsafe")));
        Assert.False(File.Exists(Path.Combine(destination.Path, "escape.txt")));

        string emptyZip = Path.Combine(source.Path, "empty.zip");
        using (ZipFile.Open(emptyZip, ZipArchiveMode.Create)) { }
        Assert.Throws<InvalidDataException>(() => WebModArchive.ExtractToFolder(emptyZip, Path.Combine(destination.Path, "empty")));
    }
}
