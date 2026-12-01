using System;
using System.IO;
using System.Linq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SourceTextEncodingTests {
    [Fact]
    public void No_source_file_carries_text_destroyed_by_a_wrong_encoding() {
        string sourceRoot = Path.Combine(CheckoutSqlFixture.FindRepositoryRoot(), "src");

        string[] damaged = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains('�'))
            .Select(path => Path.GetRelativePath(sourceRoot, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(damaged);
    }
}
