using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MasonLab.Vault.Database.Tests;

// One top-level type per file in src/, the file named after it. Arity variants (Result, Result<T>) share a file, a
// partial may split as Type.Part.cs, and generated files are exempt.
public sealed class FileShapeTests
{
    [Fact]
    public void Every_source_file_holds_one_type_named_like_the_file()
    {
        var problems = new List<string>();
        foreach (var path in SourceFiles())
        {
            var cancellation = TestContext.Current.CancellationToken;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path, cancellationToken: cancellation)
                .GetCompilationUnitRoot(cancellation);
            var names = TopLevelTypes(root).Select(NameOf).Distinct(StringComparer.Ordinal).ToList();
            var file = Path.GetFileNameWithoutExtension(path);
            var relative = Path.GetRelativePath(RepoRoot, path);
            if (names.Count > 1)
            {
                problems.Add($"{relative} declares {names.Count} types: {string.Join(", ", names)}");
            }
            else if (names.Count == 1 && file != names[0] && !file.StartsWith(names[0] + ".", StringComparison.Ordinal))
            {
                problems.Add($"{relative} declares {names[0]}; name the file {names[0]}.cs");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static IEnumerable<MemberDeclarationSyntax> TopLevelTypes(CompilationUnitSyntax root) =>
        root.Members.SelectMany(member => member is BaseNamespaceDeclarationSyntax ns ? ns.Members : [member])
            .Where(member => member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);

    private static string NameOf(MemberDeclarationSyntax member) => member switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier.Text,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier.Text,
        _ => throw new ArgumentOutOfRangeException(nameof(member)),
    };

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.EndsWith(".g.cs", StringComparison.Ordinal));

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !directory.EnumerateFiles("*.slnx").Any())
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("No .slnx found above the test output.");
    }
}
