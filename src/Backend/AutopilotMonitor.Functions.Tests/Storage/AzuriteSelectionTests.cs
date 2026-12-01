using System.Reflection;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// An Azurite row only proves something where an emulator runs: in the CI job <c>storage-semantics</c>, which selects
/// test classes by their category. Without these guards a new Azurite test in an unmarked class, or a renamed category,
/// would be skipped everywhere and pass for years with nothing tested.
/// </summary>
public class AzuriteSelectionTests
{
    [Fact]
    public void Every_test_with_an_azurite_row_sits_in_a_class_of_the_azurite_category()
    {
        var unmarked = typeof(AzuriteSelectionTests).Assembly.GetTypes()
            .Where(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Any(method => method.IsDefined(typeof(AzuriteStoreAttribute), inherit: false)))
            .Where(type => !type.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType == typeof(TraitAttribute)
                && attribute.ConstructorArguments.Count == 2
                && (string?)attribute.ConstructorArguments[0].Value == "Category"
                && (string?)attribute.ConstructorArguments[1].Value == Azurite.Category))
            .Select(type => type.FullName)
            .ToList();

        Assert.Empty(unmarked);
    }

    [Fact]
    public void The_ci_job_with_the_emulator_selects_that_category_and_requires_the_emulator()
    {
        var workflow = File.ReadAllText(TestRepository.Path(".github", "workflows", "ci.yml"));

        Assert.Contains($"--filter \"Category={Azurite.Category}\"", workflow);
        Assert.Contains($"{Azurite.RequireVariable}: '1'", workflow);
    }
}
