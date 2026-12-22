using System.Runtime.CompilerServices;

namespace SpecCompiler.Tests;

/// <summary>A temporary copy of one example, without its outputs. Deleted at the end of the test.</summary>
internal sealed class TestProject : IDisposable
{
    public const string En = "leave-request", Ar = "leave-request-ar", Brd = "leave-management-brd";
    public const string Story014 = "stories/STORY-014.yaml";

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("speccompiler-");

    public string Dir => Path.Combine(_temp.FullName, "project");

    public TestProject(string example = En)
    {
        string source = ExampleDir(example);
        foreach (string file in Directory.EnumerateFiles(source, "*.yaml", SearchOption.AllDirectories))
        {
            string target = Path.Combine(Dir, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public static string ExampleDir(string example, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "../../../examples", example));

    public static string FixturePath(string name, [CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "Fixtures", name);

    public static byte[] Expected(string example, string relative) =>
        File.ReadAllBytes(Path.Combine(ExampleDir(example), "expected", relative));

    public BuildResult Build(string? outDir = null, bool force = false) => Builder.Build(Dir, outDir, force);

    public string PathOf(string relative) => Path.Combine(Dir, relative);

    public string Read(string relative) => SourceText.Read(PathOf(relative));

    public byte[] Output(string relative) => File.ReadAllBytes(PathOf("out/" + relative));

    public void Edit(string relative, string old, string replacement)
    {
        string text = Read(relative);
        Assert.Contains(old, text, StringComparison.Ordinal);
        SourceText.Write(PathOf(relative), text.Replace(old, replacement, StringComparison.Ordinal));
    }

    public void EditStory(string old, string replacement) => Edit(Story014, old, replacement);

    public void Dispose() => _temp.Delete(recursive: true);
}

internal static class ResultExtensions
{
    public static List<string> Codes(this BuildResult result) => [.. result.Diagnostics.Select(d => d.Str("code"))];

    public static List<Map> Errors(this BuildResult result) => [.. result.Diagnostics.Where(Validator.IsError)];

    public static Map Diagnostic(this BuildResult result, string code) => result.Diagnostics.First(d => d.Str("code") == code);

    public static void AssertClean(this BuildResult result)
    {
        Assert.Equal("[]", Json.Canonical(result.Diagnostics.ToList<object?>()));
        Assert.Equal(BuildStatus.Built, result.Status);
    }
}
