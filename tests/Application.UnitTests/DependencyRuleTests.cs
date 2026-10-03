using System.Reflection;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests;

/// <summary>Enforces the Clean Architecture dependency rule from the project spec (§3).</summary>
public class DependencyRuleTests
{
    private static IEnumerable<string> ReferencedAssemblies(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name!);

    private static bool IsFrameworkAssembly(string name) =>
        name == "System" || name == "netstandard" || name == "mscorlib" ||
        name.StartsWith("System.", StringComparison.Ordinal);

    [Fact]
    public void Domain_DependsOnNothingButTheFramework()
    {
        var offenders = ReferencedAssemblies(typeof(Product).Assembly).Where(n => !IsFrameworkAssembly(n));

        Assert.Empty(offenders);
    }

    [Fact]
    public void Application_DependsOnlyOnDomainAndTheFramework()
    {
        var offenders = ReferencedAssemblies(typeof(PriceOptimizer).Assembly)
            .Where(n => !IsFrameworkAssembly(n) && n != "PricePred.Domain");

        Assert.Empty(offenders);
    }
}
