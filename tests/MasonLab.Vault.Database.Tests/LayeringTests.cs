using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MasonLab.Vault.Database.Tests;

// The core uses layer folders: Domain depends on nothing of ours, Application on Domain, Infrastructure on both, never the
// reverse, and no driver, broker client, Redis client or EF Core anywhere. Each file's namespace follows its folder.
// Provider packages (MasonLab.Vault.Database.*, MasonLab.Vault.RabbitMQ and MasonLab.Vault.Redis) are flat: no subfolders,
// one namespace named after the package.
public sealed class LayeringTests
{
    private const string Root = "MasonLab.Vault.Database";

    private static readonly string[] Drivers = ["Npgsql", "Microsoft.Data.SqlClient", "MySqlConnector", "Oracle", "MongoDB", "RabbitMQ", "StackExchange.Redis", "Microsoft.EntityFrameworkCore"];

    private static readonly Dictionary<string, string[]> Forbidden = new(StringComparer.Ordinal)
    {
        ["Domain"] = [$"{Root}.Application", $"{Root}.Infrastructure", "System.Net.Http", "System.Data", "Microsoft.Extensions", .. Drivers],
        ["Application"] = [$"{Root}.Infrastructure", "System.Net.Http", .. Drivers],
        ["Infrastructure"] = [.. Drivers],
    };

    [Fact]
    public void Layers_reference_only_the_layers_below_and_namespaces_follow_folders()
    {
        var problems = new List<string>();
        var src = Path.Combine(RepoRoot, "src", Root);
        foreach (var (layer, forbidden) in Forbidden)
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(src, layer), "*.cs"))
            {
                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), cancellationToken: TestContext.Current.CancellationToken)
                    .GetCompilationUnitRoot(TestContext.Current.CancellationToken);
                var name = Path.GetFileName(path);
                var ns = root.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
                if (ns != $"{Root}.{layer}")
                {
                    problems.Add($"{layer}/{name} is in namespace {ns}, expected {Root}.{layer}");
                }

                var referenced = root.Usings.Select(u => u.Name?.ToString() ?? string.Empty)
                    .Concat(root.DescendantNodes().OfType<QualifiedNameSyntax>().Select(q => q.ToString()));
                foreach (var reference in referenced)
                {
                    if (forbidden.FirstOrDefault(f => reference == f || reference.StartsWith(f + ".", StringComparison.Ordinal)) is { } hit)
                    {
                        problems.Add($"{layer}/{name} references {reference} ({hit} is not allowed in {layer})");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Every_source_file_sits_in_a_layer_folder()
    {
        var src = Path.Combine(RepoRoot, "src", Root);
        var loose = Directory.EnumerateFiles(src, "*.cs").Select(Path.GetFileName).ToList();

        Assert.Empty(loose);
    }

    [Fact]
    public void Provider_packages_are_flat_with_one_namespace()
    {
        var problems = new List<string>();
        var packages = Directory.EnumerateDirectories(Path.Combine(RepoRoot, "src"))
            .Where(p => Path.GetFileName(p).StartsWith("MasonLab.Vault.", StringComparison.Ordinal) && Path.GetFileName(p) != Root)
            .ToList();
        foreach (var project in packages)
        {
            var name = Path.GetFileName(project);
            var nested = Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
            foreach (var path in nested)
            {
                var file = Path.GetRelativePath(project, path);
                if (Path.GetDirectoryName(file) is { Length: > 0 })
                {
                    problems.Add($"{name}/{file} is in a subfolder");
                }

                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), cancellationToken: TestContext.Current.CancellationToken)
                    .GetCompilationUnitRoot(TestContext.Current.CancellationToken);
                var ns = root.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
                if (ns != name)
                {
                    problems.Add($"{name}/{file} is in namespace {ns}, expected {name}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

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
