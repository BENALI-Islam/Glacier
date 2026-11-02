using Glacier.Core.Models;

namespace Glacier.Core.Tests;

public sealed class FsPathTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("C:\\file\0name")]
    public void RejectsInvalidInput(string value) => Assert.ThrowsAny<ArgumentException>(() => new FsPath(value));

    [Fact]
    public void RejectsNull() => Assert.Throws<ArgumentNullException>(() => new FsPath(null!));

    [Theory]
    [InlineData("C:\\資料\\snow.txt")]
    [InlineData("\\\\server\\share\\snow.txt")]
    [InlineData("shell:ThisPCFolder")]
    public void PreservesProviderPathWithoutPerformingResolution(string value) =>
        Assert.Equal(value, new FsPath(value).Value);
}
