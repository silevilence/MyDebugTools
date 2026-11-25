using MyDebugTools.DllDebugger;
using MyDebugTools.DllDependencies;
using Xunit;

namespace DllDebugger.Tests;

public class DependencyTests
{
    private static string Fixture(string path) => Path.Combine(AppContext.BaseDirectory, "dependencies", path);

    [Fact]
    public void StaticImportsPreserveEdgesAndTerminateCycles()
    {
        var analysis = DependencyAnalysis.Read(Fixture("Root.dll"));
        Assert.Equal(4, analysis.Modules.Count);
        var root = analysis.Root;
        var left = Assert.Single(root.Imports, e => e.Name == "LeftBranch.dll");
        var later = Assert.Single(root.Imports, e => e.Delayed);
        Assert.False(left.Delayed);
        Assert.Equal("Later.dll", later.Name);
        var first = Assert.Single(left.Target!.Imports);
        var shared = Assert.Single(later.Target!.Imports);
        Assert.Equal(DependencyReference.Shared, shared.Reference);
        Assert.Same(first.Target, shared.Target);
        var cycle = Assert.Single(first.Target!.Imports);
        Assert.Equal(DependencyReference.Cycle, cycle.Reference);
        Assert.Same(root, cycle.Target);
        Assert.Contains("缺失", Assert.Single(root.Imports, e => e.Name == "Choice.dll").Problem);
    }

    [Theory]
    [InlineData("A", "B")]
    [InlineData("B", "A")]
    public void FirstCompatibleDirectoryReplacesTheWholeBranch(string first, string second)
    {
        var analysis = DependencyAnalysis.Read(Fixture("Root.dll"), [Fixture(first), Fixture(second)]);
        var choice = Assert.Single(analysis.Root.Imports, e => e.Name == "Choice.dll").Target!;
        Assert.Equal(Fixture($@"{first}\Choice.dll"), choice.Path);
        Assert.Equal("x64", choice.Architecture);
        Assert.Equal(Fixture($@"{first}\Leaf{first}.dll"), Assert.Single(choice.Imports).Target!.Path);
        Assert.DoesNotContain(analysis.Modules, m => Path.GetDirectoryName(m.Path) == Fixture(second));
    }

    [Fact]
    public void IncompatibleCandidateExplainsFailureAndAllowsALaterMatch()
    {
        var wrong = Directory.CreateTempSubdirectory();
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "x86", "fixture.dll"), Path.Combine(wrong.FullName, "Choice.dll"));
            DependencyEdge Choice(params string[] dirs) =>
                Assert.Single(DependencyAnalysis.Read(Fixture("Root.dll"), dirs).Root.Imports, e => e.Name == "Choice.dll");
            var failed = Choice(wrong.FullName);
            Assert.Null(failed.Target);
            Assert.Contains("x86", failed.Problem);
            Assert.Contains("x64", failed.Problem);
            Assert.Equal(Fixture(@"A\Choice.dll"), Choice(wrong.FullName, Fixture("A")).Target!.Path);
        }
        finally { wrong.Delete(true); }
    }

    [Fact]
    public void ContractIsDistinctFromItsLocalHostAndMissingMapping()
    {
        var analysis = DependencyAnalysis.Read(Fixture("Contracts.dll"));
        var contract = Assert.Single(analysis.Root.Imports, e => e.Name.StartsWith("api-ms-win-"));
        Assert.True(contract.IsApiSet);
        Assert.Equal("kernelbase.dll", contract.ApiSetHost, ignoreCase: true);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, contract.ApiSetHost!), contract.Target!.Path, ignoreCase: true);
        var missing = Assert.Single(analysis.Root.Imports, e => e.Target == null);
        Assert.True(missing.IsApiSet);
        Assert.Contains("没有可用宿主", missing.Problem);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("A")]
    [InlineData("B")]
    public void DiagramUsesTheTreeEdgesAndOneNodePerHit(string? first)
    {
        var analysis = DependencyAnalysis.Read(Fixture("Root.dll"), first == null ? [] : [Fixture(first)]);
        var (nodes, links) = Graph.project(new DependencyView(analysis, true));
        Assert.Equal(analysis.Modules.Count + (first == null ? 1 : 0), nodes.Length);
        Assert.Equal(analysis.Modules.Sum(m => m.Imports.Count), links.Length);
        foreach (var module in analysis.Modules)
        {
            int source = Array.FindIndex(nodes, n => n.Detail == Labels.moduleLabel(module));
            Assert.True(source >= 0);
            foreach (var import in module.Imports)
            {
                var link = Assert.Single(links, l => l.Source == source && ReferenceEquals(l.Import, import));
                Assert.Equal(import.Target == null ? import.Problem : Labels.moduleLabel(import.Target),
                    nodes[link.Destination].Detail);
            }
        }
    }

    [Theory]
    [InlineData(Environment.SpecialFolder.System)]
    [InlineData(Environment.SpecialFolder.SystemX86)]
    public void HideSystemKeepsOpenedRootInBothArchitectures(Environment.SpecialFolder folder)
    {
        var analysis = DependencyAnalysis.Read(Path.Combine(Environment.GetFolderPath(folder), "kernel32.dll"));
        var filtered = new DependencyView(analysis, false);
        Assert.Same(analysis.Root, filtered.Root);
        var ordinary = Assert.Single(analysis.Root.Imports, e =>
            !e.IsApiSet && string.Equals(e.Name, "ntdll.dll", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ordinary.Target);
        Assert.DoesNotContain(ordinary, filtered.Imports(filtered.Root));
        var (nodes, links) = Graph.project(filtered);
        Assert.Equal(Labels.moduleLabel(analysis.Root), nodes[0].Detail);
        Assert.DoesNotContain(links, link => ReferenceEquals(link.Import, ordinary));
    }

    [Fact]
    public void FilterUsesResolvedHostPathAndRetainsUnresolvedImports()
    {
        var file = Fixture("Contracts.dll");
        var analysis = DependencyAnalysis.Read(file);
        var filtered = new DependencyView(analysis, false);
        Assert.Null(Assert.Single(filtered.Imports(filtered.Root)).Target);
        var (_, links) = Graph.project(filtered);
        Assert.Same(Assert.Single(filtered.Imports(filtered.Root)), Assert.Single(links).Import);
        Assert.Equal(analysis.Root.Imports, new DependencyView(analysis, true).Imports(analysis.Root));

        var local = Directory.CreateTempSubdirectory();
        try
        {
            var sameName = Path.Combine(local.FullName, "kernelbase.dll");
            File.Copy(Fixture(@"A\LeafA.dll"), sameName);
            var localResult = DependencyAnalysis.Read(file, [local.FullName]);
            var localView = new DependencyView(localResult, false);
            Assert.Contains(localView.Imports(localResult.Root), edge => edge.Target?.Path == sameName);
        }
        finally { local.Delete(true); }
    }
}
