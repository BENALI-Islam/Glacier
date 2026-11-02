using System.Xml.Linq;

namespace Glacier.Core.Tests;

public sealed class ArchitectureTests
{
    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Glacier.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    [Fact]
    public void CoreHasNoProjectOrPackageDependencies()
    {
        var project = XDocument.Load(Path.Combine(FindRoot(), "src", "Glacier.Core", "Glacier.Core.csproj"));
        Assert.DoesNotContain(project.Descendants(), e => e.Name.LocalName is "PackageReference" or "ProjectReference");
    }

    [Theory]
    [InlineData("Glacier.Shell")]
    [InlineData("Glacier.Indexing")]
    [InlineData("Glacier.Ipc")]
    public void InfrastructureDependsOnlyOnCore(string name)
    {
        var project = XDocument.Load(Path.Combine(FindRoot(), "src", name, name + ".csproj"));
        Assert.All(project.Descendants("ProjectReference"), element =>
            Assert.EndsWith("Glacier.Core.csproj", element.Attribute("Include")!.Value));
    }

    [Fact]
    public void UiDoesNotDeclareNativeInterop()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(FindRoot(), "src", "Glacier.App"), "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("[DllImport", source);
            Assert.DoesNotContain("[LibraryImport", source);
            Assert.DoesNotContain("Microsoft.Win32.Registry", source);
        }
    }
}
